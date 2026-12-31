using System.Globalization;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Чистый (без вызовов Revit API) построитель плана жёсткой сборки труб и фитингов.
/// Единственный путь — <c>Pipe + Elbow + UTurn</c> по слотам ядра (без <c>FlexPipe</c>, хорд и семейства S-утки).
/// </summary>
public static partial class FloorHeatingRevitPlanBuilder
{
    /// <summary>Жёсткий минимум длины прямой трубы (<c>MEPCurve</c>) в Revit API: 1/10 дюйма = 2.54 мм.</summary>
    public const double RevitMinPipeLengthMm = 2.54;

    /// <summary>Коэффициент перевода миллиметров во внутренние единицы Revit (футы, I-02).</summary>
    public const double MillimetersPerFoot = 304.8;

    /// <summary>Переводит миллиметры во внутренние футы Revit.</summary>
    public static double MmToFeet(double mm) => mm / MillimetersPerFoot;

    /// <summary>Переводит внутренние футы Revit в миллиметры.</summary>
    public static double FeetToMm(double feet) => feet * MillimetersPerFoot;

    /// <summary>Строит планы для всех контуров из результата раскладки помещения.</summary>
    public static IReadOnlyList<FhCircuitBuildPlan> BuildPlans(
        FhRoomLayoutResult layout,
        FhBuildOptions? options = null)
    {
        if (layout is null)
            throw new ArgumentNullException(nameof(layout));

        var opts = options ?? new FhBuildOptions();
        var plans = new List<FhCircuitBuildPlan>(layout.Circuits.Count);
        for (var i = 0; i < layout.Circuits.Count; i++)
            plans.Add(BuildCircuitPlan(layout.Circuits[i], opts));
        return plans;
    }

    /// <summary>
    /// Преобразует вертикальный переход <see cref="FhRevitFloorTransition"/> из локальных координат
    /// профиля <c>(пробег, отметка)</c> в план 3D-перехода <c>DualElbow</c> в мировых XY и отметке Z.
    /// </summary>
    public static FhSBendInstancePlan BuildFloorTransitionPlan(
        FhRevitFloorTransition transition,
        FhBuildOptions options)
    {
        if (transition is null) throw new ArgumentNullException(nameof(transition));
        if (options is null) throw new ArgumentNullException(nameof(options));

        var slot = transition.Slot;
        var origin = OffsetPoint(transition.OriginXY, options);
        var forwardLen = System.Math.Sqrt(transition.ForwardXY.X * transition.ForwardXY.X + transition.ForwardXY.Y * transition.ForwardXY.Y);
        var forward = forwardLen > 1e-6
            ? new FhPoint(transition.ForwardXY.X / forwardLen, transition.ForwardXY.Y / forwardLen)
            : new FhPoint(1.0, 0.0);
        var portInXY = new FhPoint(origin.X + slot.PortIn.X * forward.X, origin.Y + slot.PortIn.X * forward.Y);
        var portOutXY = new FhPoint(origin.X + slot.PortOut.X * forward.X, origin.Y + slot.PortOut.X * forward.Y);
        var insertXY = new FhPoint(origin.X + slot.InsertPoint.X * forward.X, origin.Y + slot.InsertPoint.X * forward.Y);
        var rotationRad = System.Math.Atan2(forward.Y, forward.X);

        return new FhSBendInstancePlan(
            SlotIndex: slot.SlotIndex,
            InSegmentIndex: null,
            OutSegmentIndex: null,
            PortInMm: portInXY,
            PortOutMm: portOutXY,
            InsertPointMm: insertXY,
            ForwardDir: forward,
            RotationRad: rotationRad,
            AxialLengthMm: slot.AxialLengthMm,
            LateralOffsetMm: slot.LateralOffsetMm,
            NominalOffsetMm: slot.NominalOffsetMm,
            OffsetSign: slot.OffsetSign,
            BendRadiusMm: slot.BendRadiusMm,
            ArcSweepDeg: slot.ArcSweepDeg,
            AnalyticalLengthMm: slot.AnalyticalLengthMm,
            IsVerticalTransition: true,
            BaseElevationMm: slot.InsertPoint.Y,
            PortInElevationMm: slot.PortIn.Y,
            PortOutElevationMm: slot.PortOut.Y,
            DualElbow3d: transition.DualElbow3d);
    }

    /// <summary>Строит план построения одного контура (или горизонтальной части <c>Run</c> этажа).</summary>
    public static FhCircuitBuildPlan BuildCircuitPlan(
        FhCircuitLayout circuit,
        FhBuildOptions options,
        double elevationMm = 0.0)
    {
        if (circuit is null) throw new ArgumentNullException(nameof(circuit));
        if (options is null) throw new ArgumentNullException(nameof(options));

        var issues = new List<FhBuildIssue>();
        var rawSegments = new List<WorkingSegment>();
        var elbowHints = new List<FhElbowHint>();
        var uTurns = new List<FhUTurnInstancePlan>();
        var specialBends = new List<FhSpecialBendPlan>();
        var analyticalLengthMm = 0.0;
        int? pendingBreakGroup = null;
        int? pendingSlotLinkGroup = null;
        PendingTangentCorner? pendingCorner = null;

        var uTurnByStart = BuildUTurnMap(circuit.UTurnSlots, options);
        var sBendByStart = BuildSBendMap(circuit.SBendSlots, options);

        var primitives = circuit.Primitives;
        var minPipeMm = System.Math.Max(options.MinPipeSegmentLengthMm, RevitMinPipeLengthMm);
        var maxElbowRad = options.MaxSingleElbowAngleDeg * (System.Math.PI / 180.0);

        for (var i = 0; i < primitives.Count; i++)
        {
            // Приоритет 1: жёсткие посадочные слоты UTurn (калач) и SBend (утка).
            if (options.SpecialBendMode == FhSpecialBendMode.UTurnFamily)
            {
                if (uTurnByStart.TryGetValue(i, out var uSlot))
                {
                    FlushPendingCorner(ref pendingCorner, rawSegments, elbowHints, ref pendingBreakGroup, minPipeMm, circuit.CircuitIndex, issues);
                    var inIdx = rawSegments.Count > 0 ? rawSegments.Count - 1 : (int?)null;
                    uTurns.Add(new FhUTurnInstancePlan(
                        uSlot.SlotIndex,
                        uSlot.Kind,
                        inIdx,
                        OutSegmentIndex: null,
                        OffsetPoint(uSlot.PortIn, options),
                        OffsetPoint(uSlot.PortOut, options),
                        OffsetPoint(uSlot.InsertPoint, options),
                        uSlot.ForwardDir,
                        uSlot.RotationRad,
                        uSlot.SpanMm,
                        uSlot.NominalPitchMm,
                        uSlot.DepthMm,
                        uSlot.BendRadiusMm,
                        uSlot.AnalyticalLengthMm,
                        uSlot.IsCoplanarPorts));
                    analyticalLengthMm += SumSlotLength(primitives, uSlot.StartPrimitiveIndex, uSlot.EndPrimitiveIndex);
                    pendingBreakGroup = uSlot.SlotIndex;
                    pendingSlotLinkGroup = uSlot.SlotIndex;
                    i = uSlot.EndPrimitiveIndex;
                    continue;
                }

                if (sBendByStart.TryGetValue(i, out var sSlot))
                {
                    FlushPendingCorner(ref pendingCorner, rawSegments, elbowHints, ref pendingBreakGroup, minPipeMm, circuit.CircuitIndex, issues);
                    if (options.CreateElbows &&
                        TryAppendHorizontalDualElbow(
                            sSlot, primitives, options, rawSegments, elbowHints, uTurns,
                            ref pendingBreakGroup, ref pendingSlotLinkGroup, ref pendingCorner,
                            minPipeMm, circuit.CircuitIndex, issues))
                    {
                        analyticalLengthMm += SumSlotLength(primitives, sSlot.StartPrimitiveIndex, sSlot.EndPrimitiveIndex);
                        i = sSlot.EndPrimitiveIndex;
                        continue;
                    }

                    // Если отводы выключены или слот геометрически вырожден — оставляем честный зазор с диагностикой без S-утки.
                    analyticalLengthMm += SumSlotLength(primitives, sSlot.StartPrimitiveIndex, sSlot.EndPrimitiveIndex);
                    pendingBreakGroup = 10_000 + sSlot.SlotIndex;
                    pendingSlotLinkGroup = null;
                    if (options.CreateElbows)
                    {
                        issues.Add(new FhBuildIssue(
                            FhBuildIssueKind.ElbowCreationFailed,
                            circuit.CircuitIndex,
                            "Горизонтальное S-смещение #" + sSlot.SlotIndex + " (L=" +
                            sSlot.AxialLengthMm.ToString("F1", CultureInfo.InvariantCulture) + ", B=" +
                            sSlot.LateralOffsetMm.ToString("F1", CultureInfo.InvariantCulture) +
                            " мм) не раскладывается в два штатных отвода — оставлен зазор.",
                            OffsetPoint(sSlot.InsertPoint, options),
                            sSlot.LateralOffsetMm));
                    }
                    i = sSlot.EndPrimitiveIndex;
                    continue;
                }
            }

            var prim = primitives[i];
            analyticalLengthMm += prim.LengthMm;

            if (prim is FhLineSegment line)
            {
                var start = OffsetPoint(line.StartPoint, options);
                var end = OffsetPoint(line.EndPoint, options);
                var cornerToLink = pendingCorner;
                var slotLinkToApply = pendingSlotLinkGroup;
                pendingSlotLinkGroup = null;
                if (cornerToLink is not null)
                {
                    start = cornerToLink.ApexMm;
                    pendingCorner = null;
                }

                var addedIdx = TryAddWorkingSegment(
                    rawSegments, start, end, line.Role, ref pendingBreakGroup, minPipeMm, circuit.CircuitIndex, issues);

                if (addedIdx.HasValue && slotLinkToApply.HasValue)
                    LinkOutgoingUTurnSlot(slotLinkToApply.Value, addedIdx.Value, uTurns);

                if (cornerToLink is not null && addedIdx.HasValue &&
                    cornerToLink.FirstSegmentIndex >= 0 &&
                    addedIdx.Value != cornerToLink.FirstSegmentIndex &&
                    rawSegments[addedIdx.Value].BreakGroup is null)
                {
                    elbowHints.Add(new FhElbowHint(
                        cornerToLink.FirstSegmentIndex,
                        addedIdx.Value,
                        cornerToLink.ApexMm,
                        cornerToLink.RadiusMm,
                        cornerToLink.TurnAngleDeg,
                        IsFromTangentCorner: true));
                }
                continue;
            }

            if (prim is FhCircularArc arc)
            {
                var absSweep = System.Math.Abs(arc.SweepAngleRad);
                var isSpecial = arc.IsOmegaOrS || absSweep > maxElbowRad + 1e-6;
                if (isSpecial)
                {
                    FlushPendingCorner(ref pendingCorner, rawSegments, elbowHints, ref pendingBreakGroup, minPipeMm, circuit.CircuitIndex, issues);
                    var groupArcs = new List<FhCircularArc> { OffsetArc(arc, options) };
                    var groupAnalyticalMm = arc.LengthMm;
                    var totalSweepRad = arc.SweepAngleRad;

                    while (i + 1 < primitives.Count && primitives[i + 1] is FhCircularArc nextArc &&
                           IsSameSpecialGroup(arc, nextArc, maxElbowRad))
                    {
                        i++;
                        groupArcs.Add(OffsetArc(nextArc, options));
                        groupAnalyticalMm += nextArc.LengthMm;
                        analyticalLengthMm += nextArc.LengthMm;
                        totalSweepRad += nextArc.SweepAngleRad;
                    }

                    var firstArc = groupArcs[0];
                    var lastArc = groupArcs[groupArcs.Count - 1];
                    var groupIndex = specialBends.Count;
                    var special = new FhSpecialBendPlan(
                        groupIndex, groupArcs, firstArc.Start, lastArc.End,
                        firstArc.StartTangent, lastArc.EndTangent,
                        System.Math.Abs(totalSweepRad) * (180.0 / System.Math.PI),
                        groupAnalyticalMm, groupArcs.Any(a => a.IsOmegaOrS));
                    specialBends.Add(special);

                    if (options.SpecialBendMode == FhSpecialBendMode.ChordSegments)
                    {
                        foreach (var subArc in groupArcs)
                            AppendArcAsChords(rawSegments, subArc, options, minPipeMm, circuit.CircuitIndex, ref pendingBreakGroup, issues);
                    }
                    else
                    {
                        // В UTurnFamily (если ядро не выдало валидный слот) и LeaveGapForFamily не подменяем на FlexPipe/хорды.
                        pendingBreakGroup = 20_000 + groupIndex;
                    }
                    pendingSlotLinkGroup = null;

                    issues.Add(new FhBuildIssue(
                        FhBuildIssueKind.SpecialBendFallback,
                        circuit.CircuitIndex,
                        "Спецэлемент #" + groupIndex.ToString(CultureInfo.InvariantCulture) +
                        " (ω=" + special.TotalAngleDeg.ToString("0.0", CultureInfo.InvariantCulture) +
                        "°, дуг=" + groupArcs.Count.ToString(CultureInfo.InvariantCulture) + ") без жёсткого слота.",
                        special.StartMm,
                        special.TotalAngleDeg));
                    continue;
                }

                // Обычная дуга тоже отделяет слот от последующего прямого участка — сбрасываем привязку OutSegmentIndex.
                pendingSlotLinkGroup = null;
                var shiftedArc = OffsetArc(arc, options);
                if (options.ArcStrategy == FhArcStrategy.TangentCornerElbow &&
                    TryComputeTangentApex(shiftedArc, options, out var apexMm))
                {
                    var turnDeg = absSweep * (180.0 / System.Math.PI);
                    var firstSegIdx = HandleTangentCornerArc(
                        shiftedArc, apexMm, ref pendingCorner, rawSegments, elbowHints,
                        ref pendingBreakGroup, minPipeMm, circuit.CircuitIndex, issues);
                    pendingCorner = new PendingTangentCorner(firstSegIdx, apexMm, shiftedArc.End, shiftedArc.RadiusMm, turnDeg, shiftedArc.Role);
                }
                else
                {
                    FlushPendingCorner(ref pendingCorner, rawSegments, elbowHints, ref pendingBreakGroup, minPipeMm, circuit.CircuitIndex, issues);
                    AppendArcAsChords(rawSegments, shiftedArc, options, minPipeMm, circuit.CircuitIndex, ref pendingBreakGroup, issues);
                }
            }
        }

        FlushPendingCorner(ref pendingCorner, rawSegments, elbowHints, ref pendingBreakGroup, minPipeMm, circuit.CircuitIndex, issues);

        var finalSegments = new List<FhPipeSegmentPlan>(rawSegments.Count);
        var plannedLengthMm = 0.0;
        for (var i = 0; i < rawSegments.Count; i++)
        {
            var seg = rawSegments[i];
            var planSeg = new FhPipeSegmentPlan(i, seg.Start, seg.End, seg.Role, seg.BreakGroup);
            finalSegments.Add(planSeg);
            plannedLengthMm += planSeg.LengthMm;
        }

        plannedLengthMm += uTurns.Sum(u => u.AnalyticalLengthMm);
        if (options.SpecialBendMode != FhSpecialBendMode.ChordSegments)
            plannedLengthMm += specialBends.Sum(s => s.AnalyticalLengthMm);

        return new FhCircuitBuildPlan
        {
            CircuitIndex = circuit.CircuitIndex,
            ZoneId = circuit.ZoneId,
            ElevationMm = elevationMm,
            AnalyticalLengthMm = analyticalLengthMm,
            PlannedLengthMm = plannedLengthMm,
            Segments = finalSegments,
            ElbowHints = elbowHints,
            UTurns = uTurns,
            SpecialBends = specialBends,
            Issues = issues
        };
    }

    private static Dictionary<int, FhUTurnSlot> BuildUTurnMap(IReadOnlyList<FhUTurnSlot>? slots, FhBuildOptions options)
    {
        var map = new Dictionary<int, FhUTurnSlot>();
        if (slots is null || options.SpecialBendMode != FhSpecialBendMode.UTurnFamily)
            return map;

        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (!slot.IsCoplanarPorts)
                continue;
            if (!options.UseUTurnFamilyForTwin90 && slot.Kind == FhUTurnSlotKind.Twin90Bridge)
                continue;
            map[slot.StartPrimitiveIndex] = slot;
        }
        return map;
    }

    private static Dictionary<int, FhSBendSlot> BuildSBendMap(IReadOnlyList<FhSBendSlot>? slots, FhBuildOptions options)
    {
        var map = new Dictionary<int, FhSBendSlot>();
        if (slots is null || options.SpecialBendMode != FhSpecialBendMode.UTurnFamily)
            return map;

        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (!slot.HasStraightPipes)
                continue;
            map[slot.StartPrimitiveIndex] = slot;
        }
        return map;
    }

    private static bool IsSameSpecialGroup(FhCircularArc first, FhCircularArc next, double maxElbowRad)
    {
        var nextIsSpecial = next.IsOmegaOrS || System.Math.Abs(next.SweepAngleRad) > maxElbowRad + 1e-6;
        if (!nextIsSpecial) return false;
        if (first.SpecialGroupId.HasValue || next.SpecialGroupId.HasValue)
            return first.SpecialGroupId == next.SpecialGroupId;
        return true;
    }

    private static void LinkOutgoingUTurnSlot(
        int breakGroup,
        int outSegmentIndex,
        List<FhUTurnInstancePlan> uTurns)
    {
        if (breakGroup >= 10_000)
            return;

        for (var i = 0; i < uTurns.Count; i++)
        {
            if (uTurns[i].SlotIndex == breakGroup)
            {
                uTurns[i] = uTurns[i] with { OutSegmentIndex = outSegmentIndex };
                return;
            }
        }
    }

    private static double SumSlotLength(IReadOnlyList<FhPathPrimitive> primitives, int start, int end)
    {
        var sum = 0.0;
        var last = System.Math.Min(end, primitives.Count - 1);
        for (var i = System.Math.Max(0, start); i <= last; i++)
            sum += primitives[i].LengthMm;
        return sum;
    }

    private static int HandleTangentCornerArc(
        FhCircularArc shiftedArc,
        FhPoint apexMm,
        ref PendingTangentCorner? pendingCorner,
        List<WorkingSegment> rawSegments,
        List<FhElbowHint> elbowHints,
        ref int? pendingBreakGroup,
        double minPipeMm,
        int circuitIndex,
        List<FhBuildIssue> issues)
    {
        if (pendingCorner is not null)
        {
            var prevCorner = pendingCorner;
            var bridgeIdx = TryAddWorkingSegment(
                rawSegments, prevCorner.ApexMm, apexMm, shiftedArc.Role, ref pendingBreakGroup, minPipeMm, circuitIndex, issues);

            if (bridgeIdx.HasValue && prevCorner.FirstSegmentIndex >= 0 &&
                bridgeIdx.Value != prevCorner.FirstSegmentIndex &&
                rawSegments[bridgeIdx.Value].BreakGroup is null)
            {
                elbowHints.Add(new FhElbowHint(
                    prevCorner.FirstSegmentIndex, bridgeIdx.Value,
                    prevCorner.ApexMm, prevCorner.RadiusMm, prevCorner.TurnAngleDeg,
                    IsFromTangentCorner: true));
            }
            return bridgeIdx ?? -1;
        }

        if (rawSegments.Count > 0 && pendingBreakGroup is null)
        {
            var last = rawSegments[rawSegments.Count - 1];
            if (last.End.DistanceTo(shiftedArc.Start) < 1.0 &&
                IsCollinearDirection(last.Start, last.End, apexMm))
            {
                rawSegments[rawSegments.Count - 1] = last with { End = apexMm };
                return rawSegments.Count - 1;
            }
        }

        var addedIdx = TryAddWorkingSegment(
            rawSegments, shiftedArc.Start, apexMm, shiftedArc.Role, ref pendingBreakGroup, minPipeMm, circuitIndex, issues);
        return addedIdx ?? -1;
    }

    private static void FlushPendingCorner(
        ref PendingTangentCorner? pendingCorner,
        List<WorkingSegment> rawSegments,
        List<FhElbowHint> elbowHints,
        ref int? pendingBreakGroup,
        double minPipeMm,
        int circuitIndex,
        List<FhBuildIssue> issues)
    {
        if (pendingCorner is null) return;
        var corner = pendingCorner;
        pendingCorner = null;

        var tailIdx = TryAddWorkingSegment(
            rawSegments, corner.ApexMm, corner.ArcEndMm, corner.Role, ref pendingBreakGroup, minPipeMm, circuitIndex, issues);

        if (tailIdx.HasValue && corner.FirstSegmentIndex >= 0 &&
            tailIdx.Value != corner.FirstSegmentIndex &&
            rawSegments[tailIdx.Value].BreakGroup is null)
        {
            elbowHints.Add(new FhElbowHint(
                corner.FirstSegmentIndex, tailIdx.Value,
                corner.ApexMm, corner.RadiusMm, corner.TurnAngleDeg,
                IsFromTangentCorner: true));
        }
    }

    private static bool TryComputeTangentApex(FhCircularArc shiftedArc, FhBuildOptions options, out FhPoint apexMm)
    {
        apexMm = default;
        var p1 = shiftedArc.Start;
        var p2 = shiftedArc.End;
        var t1 = shiftedArc.StartTangent;
        var t2 = shiftedArc.EndTangent;
        var denom = t1.X * t2.Y - t1.Y * t2.X;
        if (System.Math.Abs(denom) < 1e-6) return false;

        var s = ((p2.X - p1.X) * t2.Y - (p2.Y - p1.Y) * t2.X) / denom;
        if (s <= 0.0) return false;

        var candidate = new FhPoint(p1.X + s * t1.X, p1.Y + s * t1.Y);
        var mid = shiftedArc.PointAtAngle(shiftedArc.StartAngleRad + shiftedArc.SweepAngleRad * 0.5);
        var maxOffset = System.Math.Max(shiftedArc.RadiusMm * options.MaxTangentApexOffsetRatio, 10.0);
        if (candidate.DistanceTo(mid) > maxOffset) return false;

        apexMm = candidate;
        return true;
    }

    private static void AppendArcAsChords(
        List<WorkingSegment> segments,
        FhCircularArc shiftedArc,
        FhBuildOptions options,
        double minPipeMm,
        int circuitIndex,
        ref int? pendingBreakGroup,
        List<FhBuildIssue> issues)
    {
        var absSweep = System.Math.Abs(shiftedArc.SweepAngleRad);
        if (absSweep < 1e-6 || shiftedArc.RadiusMm < 1e-3) return;

        var maxStepRad = System.Math.Max(options.ChordMaxStepAngleDeg, 5.0) * (System.Math.PI / 180.0);
        var byAngle = (int)System.Math.Ceiling(absSweep / maxStepRad);
        var sinHalf = System.Math.Min(0.99, (minPipeMm * 1.05) / (2.0 * shiftedArc.RadiusMm));
        var minStepRad = 2.0 * System.Math.Asin(sinHalf);
        var maxByLength = minStepRad > 1e-6 ? System.Math.Max(1, (int)System.Math.Floor(absSweep / minStepRad)) : 1;
        var count = System.Math.Max(1, System.Math.Min(byAngle, maxByLength));
        var dAngle = shiftedArc.SweepAngleRad / count;

        var prev = shiftedArc.Start;
        for (var k = 1; k <= count; k++)
        {
            var angle = k == count ? shiftedArc.EndAngleRad : shiftedArc.StartAngleRad + k * dAngle;
            var next = shiftedArc.PointAtAngle(angle);
            TryAddWorkingSegment(segments, prev, next, shiftedArc.Role, ref pendingBreakGroup, minPipeMm, circuitIndex, issues);
            prev = next;
        }
    }

    private static int? TryAddWorkingSegment(
        List<WorkingSegment> segments,
        FhPoint start,
        FhPoint end,
        FhBranchRole role,
        ref int? pendingBreakGroup,
        double minPipeMm,
        int circuitIndex,
        List<FhBuildIssue> issues)
    {
        var len = start.DistanceTo(end);
        if (len < minPipeMm)
        {
            if (len > 0.05)
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.SegmentTooShort,
                    circuitIndex,
                    "Участок длиной " + len.ToString("0.00", CultureInfo.InvariantCulture) +
                    " мм короче минимума Revit (" + minPipeMm.ToString("0.00", CultureInfo.InvariantCulture) + " мм) и пропущен.",
                    start,
                    len));
            }
            return null;
        }

        if (pendingBreakGroup is null && segments.Count > 0)
        {
            var last = segments[segments.Count - 1];
            if (last.End.DistanceTo(start) < 0.5 && IsCollinearDirection(last.Start, last.End, end))
            {
                segments[segments.Count - 1] = last with { End = end };
                return segments.Count - 1;
            }
        }

        segments.Add(new WorkingSegment(start, end, role, pendingBreakGroup));
        pendingBreakGroup = null;
        return segments.Count - 1;
    }

    private static bool IsCollinearDirection(FhPoint a, FhPoint b, FhPoint c)
    {
        var dx1 = b.X - a.X;
        var dy1 = b.Y - a.Y;
        var dx2 = c.X - b.X;
        var dy2 = c.Y - b.Y;
        var len1 = System.Math.Sqrt(dx1 * dx1 + dy1 * dy1);
        var len2 = System.Math.Sqrt(dx2 * dx2 + dy2 * dy2);
        if (len1 < 1e-6 || len2 < 1e-6) return false;
        return (dx1 * dx2 + dy1 * dy2) / (len1 * len2) > 0.9998;
    }

    private static FhPoint OffsetPoint(FhPoint pt, FhBuildOptions options) =>
        new(pt.X + options.OriginOffsetXMm, pt.Y + options.OriginOffsetYMm);

    private static FhCircularArc OffsetArc(FhCircularArc arc, FhBuildOptions options) =>
        arc with { Center = OffsetPoint(arc.Center, options) };

    private sealed record WorkingSegment(FhPoint Start, FhPoint End, FhBranchRole Role, int? BreakGroup);

    private sealed record PendingTangentCorner(
        int FirstSegmentIndex,
        FhPoint ApexMm,
        FhPoint ArcEndMm,
        double RadiusMm,
        double TurnAngleDeg,
        FhBranchRole Role);
}
