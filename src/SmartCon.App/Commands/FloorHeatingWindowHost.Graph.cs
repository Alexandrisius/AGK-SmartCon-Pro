using System.Globalization;
using System.IO;
using System.Text;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.UI.FloorHeating;

namespace SmartCon.App.Commands;

/// <summary>
/// Часть <see cref="FloorHeatingWindowHost"/>: нормализация привязки коллекторов,
/// сборка графа этажа (<see cref="FhFloorGraph"/>), тепловой карты, SVG-примитивов и дампов сбоев.
/// </summary>
internal sealed partial class FloorHeatingWindowHost
{
    private static readonly object FailureDumpLock = new();

    /// <summary>
    /// Автоматически сохраняет последний неудачный вход ядра в <c>FloorHeatingDumps\last_failure.json</c>
    /// и текстовую сводку причин в <c>last_failure_meta.txt</c>, чтобы разработчику ядра было достаточно
    /// передать одну ссылку без ручного поиска координат. Перезаписывается только при новом сбое.
    /// </summary>
    private static string? TrySaveFailureDump(
        FhFloorGraph graph,
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        IReadOnlyList<FhDiagnostic> diagnostics)
    {
        if (settings.Collectors.Count == 0) return null;
        try
        {
            lock (FailureDumpLock)
            {
                var jsonPath = FloorHeatingJsonSerializer.SaveFloorDump(DumpDirectory, "last_failure", graph);
                var metaPath = Path.Combine(DumpDirectory, "last_failure_meta.txt");
                var sb = new StringBuilder();
                sb.AppendLine("Timestamp: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                sb.AppendLine("GraphJson: " + jsonPath);
                sb.AppendLine("Mode: " + settings.RoutingMode);
                sb.AppendLine("Pipe: OD=" + settings.PipeOuterDiameterMm.ToString("0.#", CultureInfo.InvariantCulture) +
                              " wall=" + settings.PipeWallThicknessMm.ToString("0.##", CultureInfo.InvariantCulture) + " mm");
                sb.AppendLine("MaxLoopLengthMm: " + settings.MaxLoopLengthMm.ToString("0", CultureInfo.InvariantCulture) +
                              " LimitByDp=" + settings.LimitLoopByPressureDrop +
                              " MaxDpKpa=" + settings.MaxLoopPressureDropKpa.ToString("0.#", CultureInfo.InvariantCulture) +
                              " MaxSpreadPct=" + (settings.MaxAllowedSpreadPct?.ToString("0.#", CultureInfo.InvariantCulture) ?? "null"));
                sb.AppendLine("AllowWallPenetrationFallback: " + settings.AllowWallPenetrationFallback +
                              " SleeveDiaMm=" + (settings.WallPenetrationSleeveDiameterMm?.ToString("0.#", CultureInfo.InvariantCulture) ?? "auto"));
                sb.AppendLine("Collectors (" + settings.Collectors.Count + "):");
                foreach (var c in settings.Collectors)
                {
                    var fwd = c.ForwardDir is { } f
                        ? "(" + f.X.ToString("0.###", CultureInfo.InvariantCulture) + "," + f.Y.ToString("0.###", CultureInfo.InvariantCulture) + ")"
                        : "null";
                    sb.AppendLine("  - " + c.CollectorId + " room=" + c.RoomId +
                                  " pt=(" + c.CenterPoint.X.ToString("0.##", CultureInfo.InvariantCulture) + "," + c.CenterPoint.Y.ToString("0.##", CultureInfo.InvariantCulture) + ")" +
                                  " fwd=" + fwd + " spanMm=" + c.SpanMm.ToString("0", CultureInfo.InvariantCulture) +
                                  " rearExit=" + c.AllowRearWallExit +
                                  " maxCircuits=" + (c.MaxCircuits?.ToString(CultureInfo.InvariantCulture) ?? "null") +
                                  " t=" + c.SupplyTempC.ToString("0.#", CultureInfo.InvariantCulture) + "/" + c.ReturnTempC.ToString("0.#", CultureInfo.InvariantCulture) + "C");
                }
                var offRooms = roomsSnap
                    .Where(r => settings.Rooms.TryGetValue(r.RoomId, out var rs) && !rs.IsHeated)
                    .Select(r => r.RoomId + " (" + r.Name + ")")
                    .ToList();
                sb.AppendLine("UnheatedRooms (" + offRooms.Count + "): " + string.Join(", ", offRooms));
                sb.AppendLine("Diagnostics (" + diagnostics.Count + "):");
                foreach (var d in diagnostics)
                    sb.AppendLine("  - [" + d.Severity + "] " + d.Code + ": " + d.Message);

                File.WriteAllText(metaPath, sb.ToString(), Encoding.UTF8);
                return jsonPath;
            }
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("FloorHeating failure dump skipped: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Логирует детальную сводку <c>Horizontal.Issues</c> / <c>Vertical.Issues</c> и счётчики аудитора,
    /// когда ядро вернуло <c>ok=True</c>, но <c>IsFullyRigidRevitBuild=False</c>.
    /// </summary>
    private static void LogNonRigidPlanDetails(
        FhRevitFloorPlan plan,
        FhFloorGraph graph,
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap)
    {
        static string FormatReport(string tag, FhRevitAssemblyReport? rep)
        {
            if (rep is null) return tag + "=null";
            var issueSummary = rep.Issues.Count == 0
                ? "none"
                : string.Join(" | ", rep.Issues.Take(5).Select(i => "[" + i.Severity + "] " + i.Code + " C" + i.CircuitIndex + ": " + i.Message));
            return tag + "(rigid=" + rep.IsFullyRigidRevitBuild +
                   ", err=" + (rep.ErrorCount?.ToString(CultureInfo.InvariantCulture) ?? "null") +
                   ", asymDrop=" + rep.AsymmetricDropCount +
                   ", nonStdU=" + rep.NonStandardUTurnCount +
                   ", sNoPipe=" + rep.SBendMissingStraightPipeCount +
                   ", arcArc=" + rep.DirectArcToArcJointCount +
                   ", microAng=" + rep.MicroAngleElbowCount +
                   ", over90=" + rep.Over90ElbowCount +
                   ", rViol=" + rep.RadiusViolationArcCount +
                   ", issues=" + rep.Issues.Count + " [" + issueSummary + "])";
        }

        var dumpPath = TrySaveNonRigidDump(graph, settings, roomsSnap, plan);
        SmartConLogger.Warn(
            "FloorHeating non-rigid RevitFloorPlan (ok=True, rigid=False): " +
            FormatReport("H", plan.Horizontal) + "; " + FormatReport("V", plan.Vertical) +
            (dumpPath is not null ? " [Dump=" + dumpPath + "]" : string.Empty) +
            " [Action: проверьте перечисленные issues и JSON-дамп в FloorHeatingDumps]");
    }

    /// <summary>Сохраняет JSON-дамп графа для случаев <c>ok=True &amp;&amp; rigid=False</c> в <c>FloorHeatingDumps\last_non_rigid.json</c>.</summary>
    private static string? TrySaveNonRigidDump(
        FhFloorGraph graph,
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        FhRevitFloorPlan plan)
    {
        if (settings.Collectors.Count == 0) return null;
        try
        {
            lock (FailureDumpLock)
            {
                var jsonPath = FloorHeatingJsonSerializer.SaveFloorDump(DumpDirectory, "last_non_rigid", graph);
                var metaPath = Path.Combine(DumpDirectory, "last_non_rigid_meta.txt");
                var sb = new StringBuilder();
                sb.AppendLine("Timestamp: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                sb.AppendLine("GraphJson: " + jsonPath);
                sb.AppendLine("Mode: " + settings.RoutingMode + " Rooms=" + roomsSnap.Count + " Circuits=" + plan.Circuits.Count);
                sb.AppendLine("Horizontal Issues (" + plan.Horizontal.Issues.Count + "):");
                foreach (var i in plan.Horizontal.Issues)
                    sb.AppendLine("  - [" + i.Severity + "] " + i.Code + " C" + i.CircuitIndex + ": " + i.Message);
                if (plan.Vertical is not null)
                {
                    sb.AppendLine("Vertical Issues (" + plan.Vertical.Issues.Count + "):");
                    foreach (var i in plan.Vertical.Issues)
                        sb.AppendLine("  - [" + i.Severity + "] " + i.Code + " C" + i.CircuitIndex + ": " + i.Message);
                }
                File.WriteAllText(metaPath, sb.ToString(), Encoding.UTF8);
                return jsonPath;
            }
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("FloorHeating non-rigid dump skipped: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Вычисляет связанный теплотехнический баланс всего этажа с учётом теплоотдачи транзитов,
    /// вычета занятой ими площади и остывания теплоносителя до входа в дальние помещения.
    /// </summary>
    private static (List<FhRoomThermalResult> List, Dictionary<string, FhRoomThermalResult> Map) ComputeThermalMap(
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        FhFloorRoutingOutput output,
        IReadOnlyDictionary<string, double>? pitchOverrides = null)
    {
        var roomAreas = new List<(string RoomId, double AreaM2)>(roomsSnap.Count);
        for (var i = 0; i < roomsSnap.Count; i++)
            roomAreas.Add((roomsSnap[i].RoomId, roomsSnap[i].AreaM2));

        return FloorHeatingTransitThermalEngine.EvaluateFloor(settings, roomAreas, output.Layout, pitchOverrides);
    }

    /// <summary>
    /// Собирает граф этажа <see cref="FhFloorGraph"/> для Rust-ядра маршрутизации,
    /// включая геометрические отверстия и пользовательские зоны без тёплого пола (<see cref="FhHoleKind.UserExclusion"/>).
    /// </summary>
    private static FhFloorGraph BuildFloorGraph(
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        IReadOnlyList<FhDoorPortal> doorsSnap,
        IReadOnlyDictionary<string, int>? forcedCountOverrides = null,
        IReadOnlyDictionary<string, double>? pitchOverrides = null)
    {
        // Собираем все валидные пользовательские зоны без ТП со всего этажа, чтобы они работали свободно
        // при перетаскивании через границы помещений (как на стенде ядра), а зоны за пределами комнаты не передавались лишний раз.
        var allExclusions = new List<FhManualExclusionZone>();
        var seenExIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var roomCfg in settings.Rooms.Values)
        {
            if (roomCfg?.ManualExclusions is not { Count: > 0 }) continue;
            for (var exIdx = 0; exIdx < roomCfg.ManualExclusions.Count; exIdx++)
            {
                var ex = roomCfg.ManualExclusions[exIdx];
                if (ex is null || ex.WidthMm < 150.0 || ex.HeightMm < 150.0) continue;
                if (!string.IsNullOrWhiteSpace(ex.Id) && !seenExIds.Add(ex.Id)) continue;
                allExclusions.Add(ex);
            }
        }

        // Детерминированная сортировка вырезов по стабильному Id повышает кэш-хиты FM-07 при перетаскивании.
        allExclusions.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));

        var collectorsById = new Dictionary<string, FhCollectorSettings>(StringComparer.OrdinalIgnoreCase);
        for (var ci = 0; ci < settings.Collectors.Count; ci++)
        {
            var cItem = settings.Collectors[ci];
            if (!string.IsNullOrWhiteSpace(cItem.CollectorId) && !collectorsById.ContainsKey(cItem.CollectorId))
                collectorsById[cItem.CollectorId] = cItem;
        }
        var defaultCollector = settings.Collectors.FirstOrDefault();

        var floorRooms = new List<FhFloorRoom>(roomsSnap.Count);
        for (var i = 0; i < roomsSnap.Count; i++)
        {
            var snap = roomsSnap[i];
            if (!settings.Rooms.TryGetValue(snap.RoomId, out var rs))
                rs = new FhRoomDesignSettings();

            int? forcedCount = rs.ForcedCircuitCount;
            if (!forcedCount.HasValue && forcedCountOverrides is not null &&
                forcedCountOverrides.TryGetValue(snap.RoomId, out var ovCount))
                forcedCount = ovCount;

            var effectivePitch = pitchOverrides is not null && pitchOverrides.TryGetValue(snap.RoomId, out var ovPitch) && ovPitch >= 50.0
                ? ovPitch
                : rs.PitchMm;

            // Q8: рассчитываем эквивалентные длины отводов и калача по формуле Идельчика с учётом
            // диаметра/толщины стенки, режима гибки и теплоносителя назначенного коллектора.
            FhCollectorSettings? roomCol = null;
            if (!string.IsNullOrWhiteSpace(rs.CollectorId))
                collectorsById.TryGetValue(rs.CollectorId!, out roomCol);
            roomCol ??= defaultCollector;
            var carrier = roomCol?.HeatCarrier ?? FhHeatCarrierType.Water;
            var avgTempC = roomCol is not null ? 0.5 * (roomCol.SupplyTempC + roomCol.ReturnTempC) : 38.5;
            var (eq45Mm, eq90Mm, eq180Mm) = FloorHeatingHydraulicsEngine.ComputeFittingEquivalentLengthsMm(
                settings.PipeOuterDiameterMm,
                settings.PipeWallThicknessMm,
                settings.PipeRoughnessMm,
                settings.BendMode,
                customMinBendRadiusMm: null,
                heatCarrier: carrier,
                avgTempC: avgTempC);

            // Метаданные рёбер (наружные стены, рантовые зоны FM-04, индивидуальные отступы OverrideOffsetMm).
            IReadOnlyList<FhEdgeMeta>? boundaryEdges = null;
            FhPerimeterZoneMode? perimMode = null;
            bool? perimSupplyFirst = null;
            if (snap.Boundary.Count >= 3)
            {
                var exteriorSet = snap.ExteriorEdgeIndices is { Count: > 0 }
                    ? new HashSet<int>(snap.ExteriorEdgeIndices)
                    : null;

                var perimByEdge = new Dictionary<int, FhEdgePerimeterZoneSetting>();
                if (rs.IsHeated && effectivePitch > 50.0 && rs.EdgePerimeterZones is { Count: > 0 })
                {
                    for (var ei = 0; ei < rs.EdgePerimeterZones.Count; ei++)
                    {
                        var epz = rs.EdgePerimeterZones[ei];
                        if (epz is null || epz.EdgeIndex < 0 || epz.EdgeIndex >= snap.Boundary.Count) continue;
                        if (epz.WidthMm <= 150.0 || epz.PitchMm < 50.0) continue;
                        perimByEdge[epz.EdgeIndex] = epz;
                    }
                }

                var overrideOffsetsByEdge = new Dictionary<int, double>();
                if (rs.EdgeOverrideOffsets is { Count: > 0 })
                {
                    for (var oi = 0; oi < rs.EdgeOverrideOffsets.Count; oi++)
                    {
                        var ov = rs.EdgeOverrideOffsets[oi];
                        if (ov is null || ov.EdgeIndex < 0 || ov.EdgeIndex >= snap.Boundary.Count) continue;
                        if (ov.OffsetMm >= 50.0 && ov.OffsetMm <= 2000.0)
                            overrideOffsetsByEdge[ov.EdgeIndex] = ov.OffsetMm;
                    }
                }

                var hasAnyMeta = (exteriorSet is { Count: > 0 }) || perimByEdge.Count > 0 || overrideOffsetsByEdge.Count > 0;
                if (hasAnyMeta)
                {
                    var edgeList = new List<FhEdgeMeta>(snap.Boundary.Count);
                    for (var ei = 0; ei < snap.Boundary.Count; ei++)
                    {
                        var hasPerim = perimByEdge.TryGetValue(ei, out var epz);
                        var hasOv = overrideOffsetsByEdge.TryGetValue(ei, out var ovMm);
                        var isExt = (exteriorSet is not null && exteriorSet.Contains(ei)) || hasPerim;
                        FhEdgePerimeterZoneSpec? pzSpec = null;
                        if (hasPerim && epz is not null)
                        {
                            var safePitch = System.Math.Max(50.0, System.Math.Min(epz.PitchMm, effectivePitch - 50.0));
                            pzSpec = new FhEdgePerimeterZoneSpec(
                                WidthMm: epz.WidthMm,
                                PitchMm: safePitch,
                                Mode: epz.Mode,
                                OuterOffsetMm: epz.OuterOffsetMm);
                        }

                        edgeList.Add(new FhEdgeMeta(
                            SourceEdgeId: ei,
                            IsExteriorWall: isExt,
                            OverrideOffsetMm: hasOv ? ovMm : null,
                            ThermalZoneTag: hasPerim ? "perimeter" : null,
                            PerimeterZone: pzSpec));
                    }
                    boundaryEdges = edgeList;
                    if (perimByEdge.Count > 0)
                    {
                        perimMode = rs.PerimeterZoneMode;
                        perimSupplyFirst = rs.PerimeterSupplyFirst;
                    }
                }
            }

            var p = new FhLayoutParams
            {
                PitchMm = effectivePitch,
                PipeOuterDiameterMm = settings.PipeOuterDiameterMm,
                BendMode = settings.BendMode,
                MaxLoopLengthMm = settings.MaxLoopLengthMm,
                ForcedCircuitCount = forcedCount,
                // По умолчанию null (без жёсткого лимита, балансировка расходомерами с предупреждением > 5%);
                // при выборе пользователем 5% / 10% передаём жёсткий лимит в ядро.
                MaxAllowedSpreadPct = settings.MaxAllowedSpreadPct,
                AllowInternalParallelism = false,
                SBendProfile = settings.SBendProfile,
                Elbow45EqLengthMm = eq45Mm,
                Elbow90EqLengthMm = eq90Mm,
                UTurn180EqLengthMm = eq180Mm,
                BalanceMode = FhCircuitBalanceMode.PressureDropProxy,
                PerimeterZoneMode = perimMode,
                PerimeterSupplyFirst = perimSupplyFirst,
                // При Auto передаём null для 100% побитовой совместимости с прежним поведением ядра (CORE-02).
                SplitOrientation = rs.SplitOrientation == FhZoneSplitOrientation.Auto ? null : rs.SplitOrientation
            };

            var holes = snap.Holes
                .Select((h, idx) => new FhHole("H_" + idx, new FhContour(h), FhHoleKind.StructuralColumn))
                .ToList();
            if (allExclusions.Count > 0 && snap.Boundary.Count >= 3)
            {
                var rMinX = snap.Boundary[0].X;
                var rMaxX = rMinX;
                var rMinY = snap.Boundary[0].Y;
                var rMaxY = rMinY;
                for (var bp = 1; bp < snap.Boundary.Count; bp++)
                {
                    var ptB = snap.Boundary[bp];
                    if (ptB.X < rMinX) rMinX = ptB.X;
                    if (ptB.X > rMaxX) rMaxX = ptB.X;
                    if (ptB.Y < rMinY) rMinY = ptB.Y;
                    if (ptB.Y > rMaxY) rMaxY = ptB.Y;
                }

                for (var exIdx = 0; exIdx < allExclusions.Count; exIdx++)
                {
                    var ex = allExclusions[exIdx];
                    // Передаём зону в комнату только если она заходит в её габарит глубже 50 мм (исключает случайные касания сквозь стену).
                    if (ex.XMm + ex.WidthMm <= rMinX + 50.0 || ex.XMm >= rMaxX - 50.0 ||
                        ex.YMm + ex.HeightMm <= rMinY + 50.0 || ex.YMm >= rMaxY - 50.0)
                        continue;
                    var holeId = string.IsNullOrWhiteSpace(ex.Id) ? "EX_" + exIdx : "EX_" + ex.Id;
                    var warmBand = ex.WarmPerimeterBand is { Enabled: true } wb ? wb : null;
                    holes.Add(new FhHole(holeId, ex.ToContour(), FhHoleKind.UserExclusion, WarmPerimeterBand: warmBand));
                }
            }

            floorRooms.Add(new FhFloorRoom(snap.RoomId, new FhContour(snap.Boundary), holes, p, rs.IsHeated, boundaryEdges)
            {
                HeatByTransitsInSingleLayer = rs.HeatByTransitsInSingleLayer,
                CollectorId = string.IsNullOrWhiteSpace(rs.CollectorId) ? null : rs.CollectorId,
                ContinueFromParentCircuit = rs.ContinueFromParentCircuit,
                ContinueFromRoomId = string.IsNullOrWhiteSpace(rs.ContinueFromRoomId) ? null : rs.ContinueFromRoomId
            });
        }

        var collectors = settings.Collectors.Select(c =>
        {
            // Ширину створа всегда считаем строго по числу контуров (инженер оперирует кол-вом выходов,
            // а не физической шириной шкафа — иначе старые/усечённые значения вроде 700 мм блокируют расчёт).
            var cap = c.MaxCircuits ?? 12;
            var pitch = System.Math.Max(50.0, c.PortPitchMm);
            var effectiveSpan = System.Math.Ceiling(((2 * System.Math.Max(2, cap) - 1) * pitch + settings.PipeOuterDiameterMm + 150.0) / 50.0) * 50.0;
            var colForCore = c with { SpanMm = effectiveSpan };

            var roomSnap = roomsSnap.FirstOrDefault(r => string.Equals(r.RoomId, c.RoomId, StringComparison.Ordinal));
            var (pt, fwd) = roomSnap is not null
                ? FloorHeatingPlacementHelper.NormalizeCollectorPlacement(colForCore, roomSnap.RoomId, roomSnap.Boundary, doorsSnap)
                : (c.CenterPoint, c.ForwardDir);
            return new FhFloorCollector(c.RoomId, pt, effectiveSpan, c.PortPitchMm, 0.0, fwd)
            {
                CollectorId = c.CollectorId,
                MaxCircuits = c.MaxCircuits,
                AllowRearWallExit = c.AllowRearWallExit
            };
        }).ToList();

        var fallbackPt = roomsSnap[0].Boundary.Count > 0 ? roomsSnap[0].Boundary[0] : new FhPoint(0, 0);
        var primary = collectors.Count > 0
            ? collectors[0]
            : new FhFloorCollector(roomsSnap[0].RoomId, fallbackPt, 1400.0, 50.0);

        // Детерминированный порядок дверей повышает стабильность SHA-256 ключей инкрементального кэша FM-07.
        var orderedDoors = doorsSnap.Count > 1
            ? doorsSnap.OrderBy(d => d.Id, StringComparer.Ordinal).ToList()
            : doorsSnap;

        return new FhFloorGraph(
            primary,
            floorRooms,
            orderedDoors,
            settings.RoutingMode,
            new FhPoint(0, 0),
            settings.ElevationShiftMm)
        {
            Collectors = collectors.Count > 0 ? collectors : null,
            SBendProfile = settings.SBendProfile,
            // Глобальное авто-объединение выключено (ускоряет первичную генерацию): объединяются только помещения с явной галочкой ContinueFromParentCircuit.
            AllowAdjacentRoomContinuation = false,
            AllowWallPenetrationFallback = settings.AllowWallPenetrationFallback,
            MinWallEdgeClearanceMm = settings.MinWallEdgeClearanceMm,
            WallPenetrationPitchMm = settings.WallPenetrationPitchMm,
            WallPenetrationSleeveDiameterMm = settings.WallPenetrationSleeveDiameterMm
        };
    }

    /// <summary>Преобразует рассчитанную раскладку этажа в плоские SVG-примитивы для отображения в WebView2.</summary>
    private static List<FhUiCircuitDrawData> BuildSvgDrawData(FhFloorLayoutResult layout)
    {
        var list = new List<FhUiCircuitDrawData>();
        for (var i = 0; i < layout.Transits.Count; i++)
        {
            var tr = layout.Transits[i];
            var segs = new List<FhUiSvgSegment>();
            for (var p = 0; p < tr.Passages.Count; p++)
            {
                AppendPrimitives(segs, tr.Passages[p].Supply, forceRole: "TransitSupply");
                AppendPrimitives(segs, tr.Passages[p].Return, forceRole: "TransitReturn");
            }
            if (segs.Count > 0)
                list.Add(new FhUiCircuitDrawData(tr.CollectorId, tr.RoomId, tr.CircuitIndex, tr.LengthMm / 1000.0, true, segs));
        }

        for (var r = 0; r < layout.Rooms.Count; r++)
        {
            var rm = layout.Rooms[r];
            for (var c = 0; c < rm.Circuits.Count; c++)
            {
                var cir = rm.Circuits[c];
                var segs = new List<FhUiSvgSegment>();
                AppendPrimitives(segs, cir.Primitives);
                if (segs.Count > 0)
                    list.Add(new FhUiCircuitDrawData(rm.CollectorId ?? "C1", rm.RoomId, cir.CircuitIndex, cir.TotalLengthMm / 1000.0, false, segs));
            }
        }
        return list;
    }

    /// <summary>Добавляет отрезки и дуги из списка <paramref name="prims"/> в буфер SVG-сегментов.</summary>
    private static void AppendPrimitives(List<FhUiSvgSegment> target, IReadOnlyList<FhPathPrimitive> prims, string? forceRole = null)
    {
        for (var i = 0; i < prims.Count; i++)
        {
            var pr = prims[i];
            if (pr is FhLineSegment ln)
            {
                target.Add(new FhUiSvgSegment("line", ln.StartPoint.X, ln.StartPoint.Y, ln.EndPoint.X, ln.EndPoint.Y, Role: forceRole ?? ln.Role.ToString()));
            }
            else if (pr is FhCircularArc arc)
            {
                var p1 = arc.PointAtAngle(arc.StartAngleRad);
                var p2 = arc.PointAtAngle(arc.EndAngleRad);
                target.Add(new FhUiSvgSegment("arc", p1.X, p1.Y, p2.X, p2.Y, arc.Center.X, arc.Center.Y, arc.RadiusMm, arc.StartAngleRad, arc.SweepAngleRad, forceRole ?? arc.Role.ToString()));
            }
        }
    }
}
