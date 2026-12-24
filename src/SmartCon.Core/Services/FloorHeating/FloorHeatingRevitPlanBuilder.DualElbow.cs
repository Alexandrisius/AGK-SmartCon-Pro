using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Часть <see cref="FloorHeatingRevitPlanBuilder"/>: разложение горизонтального слота
/// <see cref="FhSBendSlot"/> на два штатных отвода и прямую наклонную трубу между ними
/// (<c>Pipe → Elbow(θ, R) → Pipe(d ≥ 20 мм) → Elbow(θ, R) → Pipe</c>) без вставки семейства S-утки.
/// </summary>
public static partial class FloorHeatingRevitPlanBuilder
{
    /// <summary>
    /// Раскладывает горизонтальный слот <paramref name="sSlot"/> в два штатных отвода и прямую трубу.
    /// Возвращает <c>false</c>, если геометрия слота вырождена и не позволяет вписать два отвода.
    /// </summary>
    private static bool TryAppendHorizontalDualElbow(
        FhSBendSlot sSlot,
        IReadOnlyList<FhPathPrimitive> primitives,
        FhBuildOptions options,
        List<WorkingSegment> rawSegments,
        List<FhElbowHint> elbowHints,
        List<FhUTurnInstancePlan> uTurns,
        ref int? pendingBreakGroup,
        ref int? pendingSlotLinkGroup,
        ref PendingTangentCorner? pendingCorner,
        double minPipeMm,
        int circuitIndex,
        List<FhBuildIssue> issues)
    {
        var portIn = OffsetPoint(sSlot.PortIn, options);
        var portOut = OffsetPoint(sSlot.PortOut, options);
        var fwdLen = System.Math.Sqrt(sSlot.ForwardDir.X * sSlot.ForwardDir.X + sSlot.ForwardDir.Y * sSlot.ForwardDir.Y);
        if (fwdLen < 1e-6)
            return false;

        var fwd = new FhPoint(sSlot.ForwardDir.X / fwdLen, sSlot.ForwardDir.Y / fwdLen);
        var dx = portOut.X - portIn.X;
        var dy = portOut.Y - portIn.Y;
        var axialMm = dx * fwd.X + dy * fwd.Y;
        var latX = dx - fwd.X * axialMm;
        var latY = dy - fwd.Y * axialMm;
        var lateralMm = System.Math.Sqrt(latX * latX + latY * latY);
        if (axialMm <= 1.0 || lateralMm <= 1.0)
            return false;

        var targetRadiusMm = FloorHeatingSBendDecomposer.ResolveTargetRadiusMm(options);
        var decomp = FloorHeatingSBendDecomposer.TryDecompose(
            axialMm,
            lateralMm,
            targetRadiusMm,
            options.DualElbowMinBridgeMm);
        if (decomp is null)
            return false;

        var q1 = new FhPoint(
            portIn.X + fwd.X * decomp.Apex1AxialMm,
            portIn.Y + fwd.Y * decomp.Apex1AxialMm);
        var tailFromQ2 = axialMm - decomp.Apex2AxialMm;
        var q2 = new FhPoint(
            portOut.X - fwd.X * tailFromQ2,
            portOut.Y - fwd.Y * tailFromQ2);

        if (q1.DistanceTo(q2) < minPipeMm)
            return false;

        var role = sSlot.StartPrimitiveIndex >= 0 && sSlot.StartPrimitiveIndex < primitives.Count
            ? primitives[sSlot.StartPrimitiveIndex].Role
            : FhBranchRole.LoopSupply;

        var canExtendPrev = rawSegments.Count > 0 && pendingBreakGroup is null &&
                            rawSegments[rawSegments.Count - 1].End.DistanceTo(portIn) < 1.0 &&
                            IsCollinearDirection(rawSegments[rawSegments.Count - 1].Start, rawSegments[rawSegments.Count - 1].End, q1);
        if (!canExtendPrev && portIn.DistanceTo(q1) < minPipeMm)
            return false;

        int? inSegIdx = null;
        var slotLinkToApply = pendingSlotLinkGroup;
        pendingSlotLinkGroup = null;

        if (canExtendPrev)
        {
            var last = rawSegments[rawSegments.Count - 1];
            rawSegments[rawSegments.Count - 1] = last with { End = q1 };
            inSegIdx = rawSegments.Count - 1;
        }
        else
        {
            inSegIdx = TryAddWorkingSegment(
                rawSegments, portIn, q1, role, ref pendingBreakGroup, minPipeMm, circuitIndex, issues);
            if (inSegIdx.HasValue && slotLinkToApply.HasValue)
                LinkOutgoingUTurnSlot(slotLinkToApply.Value, inSegIdx.Value, uTurns);
        }

        var bridgeIdx = TryAddWorkingSegment(
            rawSegments, q1, q2, role, ref pendingBreakGroup, minPipeMm, circuitIndex, issues);

        if (inSegIdx.HasValue && bridgeIdx.HasValue &&
            inSegIdx.Value != bridgeIdx.Value &&
            rawSegments[bridgeIdx.Value].BreakGroup is null)
        {
            elbowHints.Add(new FhElbowHint(
                inSegIdx.Value,
                bridgeIdx.Value,
                q1,
                decomp.BendRadiusMm,
                decomp.TurnAngleDeg,
                IsFromTangentCorner: true));
        }

        pendingCorner = bridgeIdx.HasValue
            ? new PendingTangentCorner(bridgeIdx.Value, q2, portOut, decomp.BendRadiusMm, decomp.TurnAngleDeg, role)
            : null;
        return true;
    }
}
