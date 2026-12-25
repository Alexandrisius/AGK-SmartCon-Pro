using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Structure;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Часть <see cref="RevitFloorHeatingLayoutBuilder"/>: создание труб, штатных отводов
/// и жёсткого параметрического семейства <c>UTurn</c> (калач).
/// </summary>
public sealed partial class RevitFloorHeatingLayoutBuilder
{
    private const double MarkerSlotHalfGapMm = 5.0; // Половина длины корпуса AGK_Тёплый пол (10 мм)

    private static int CreateStraightPipes(
        Document doc,
        FhCircuitBuildPlan plan,
        ElementId supplyOrDefaultSystemTypeId,
        ElementId? returnSystemTypeId,
        ElementId pipeTypeId,
        ElementId levelId,
        double pipeZFt,
        double diameterFt,
        FhTagContext tagCtx,
        int splitSegmentSequenceIndex,
        Dictionary<int, ElementId> segmentStartPipeIds,
        Dictionary<int, ElementId> segmentEndPipeIds,
        List<long> createdIds,
        List<FhBuildIssue> issues,
        out long? markerSupplyPipeId,
        out long? markerReturnPipeId)
    {
        var count = 0;
        markerSupplyPipeId = null;
        markerReturnPipeId = null;
        var hasSplit = splitSegmentSequenceIndex >= 0 &&
                       returnSystemTypeId is not null &&
                       returnSystemTypeId != supplyOrDefaultSystemTypeId;

        for (var i = 0; i < plan.Segments.Count; i++)
        {
            var seg = plan.Segments[i];
            if (hasSplit && seg.SequenceIndex == splitSegmentSequenceIndex)
            {
                // Разрезаем выбранный центральный сегмент на подающую и обратную половины с 10-мм окном под маркер AGK_Тёплый пол.
                var p0 = ToXyz(seg.StartMm, pipeZFt);
                var p1 = ToXyz(seg.EndMm, pipeZFt);
                var vec = p1 - p0;
                var lenFt = vec.GetLength();
                var halfGapFt = FloorHeatingRevitPlanBuilder.MmToFeet(MarkerSlotHalfGapMm);
                var splitSucceeded = false;

                if (lenFt > halfGapFt * 2.0 + FloorHeatingRevitPlanBuilder.MmToFeet(100.0))
                {
                    var dir = vec.Normalize();
                    var mid = (p0 + p1) * 0.5;
                    var supEnd = mid - dir * halfGapFt;
                    var retStart = mid + dir * halfGapFt;
                    Pipe? pipeSup = null;
                    Pipe? pipeRet = null;
                    try
                    {
                        pipeSup = Pipe.Create(doc, supplyOrDefaultSystemTypeId, pipeTypeId, levelId, p0, supEnd);
                        var supDia = pipeSup.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
                        if (supDia is not null && !supDia.IsReadOnly) supDia.Set(diameterFt);
                        MarkGeneratedElement(pipeSup, tagCtx);

                        pipeRet = Pipe.Create(doc, returnSystemTypeId!, pipeTypeId, levelId, retStart, p1);
                        var retDia = pipeRet.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
                        if (retDia is not null && !retDia.IsReadOnly) retDia.Set(diameterFt);
                        MarkGeneratedElement(pipeRet, tagCtx);

                        segmentStartPipeIds[seg.SequenceIndex] = pipeSup.Id;
                        segmentEndPipeIds[seg.SequenceIndex] = pipeRet.Id;
                        markerSupplyPipeId = pipeSup.Id.GetValue();
                        markerReturnPipeId = pipeRet.Id.GetValue();
                        createdIds.Add(pipeSup.Id.GetValue());
                        createdIds.Add(pipeRet.Id.GetValue());
                        count += 2;
                        splitSucceeded = true;
                    }
                    catch (Exception ex)
                    {
                        // При частичном отказе удаляем осиротевшую половину и строим сегмент целиком в единой системе.
                        TryDeleteSilent(doc, pipeRet?.Id);
                        TryDeleteSilent(doc, pipeSup?.Id);
                        issues.Add(new FhBuildIssue(
                            FhBuildIssueKind.PipeCreationFailed,
                            plan.CircuitIndex,
                            "Не удалось разделить центральный сегмент под маркер — контур строится единой системой: " + ex.Message,
                            seg.StartMm,
                            seg.LengthMm));
                    }
                }

                if (splitSucceeded)
                    continue;

                // Сплит не удался или сегмент оказался короче порога — сбрасываем hasSplit,
                // чтобы не создавать стык SupplyHydronic ↔ ReturnHydronic без маркера между ними.
                hasSplit = false;
            }

            var segSystemId = hasSplit && seg.SequenceIndex > splitSegmentSequenceIndex
                ? returnSystemTypeId!
                : supplyOrDefaultSystemTypeId;

            try
            {
                var pipe = Pipe.Create(doc, segSystemId, pipeTypeId, levelId, ToXyz(seg.StartMm, pipeZFt), ToXyz(seg.EndMm, pipeZFt));
                var diaParam = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
                if (diaParam is not null && !diaParam.IsReadOnly)
                    diaParam.Set(diameterFt);

                MarkGeneratedElement(pipe, tagCtx);
                segmentStartPipeIds[seg.SequenceIndex] = pipe.Id;
                segmentEndPipeIds[seg.SequenceIndex] = pipe.Id;
                createdIds.Add(pipe.Id.GetValue());
                count++;
            }
            catch (Exception ex)
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.PipeCreationFailed,
                    plan.CircuitIndex,
                    "Ошибка Pipe.Create (L=" + seg.LengthMm.ToString("F2", CultureInfo.InvariantCulture) + " мм): " + ex.Message,
                    seg.StartMm,
                    seg.LengthMm));
            }
        }
        return count;
    }

    private static int CreateSpecialFlexPipes(
        Document doc,
        FhCircuitBuildPlan plan,
        ElementId systemTypeId,
        ElementId? flexPipeTypeId,
        ElementId levelId,
        double pipeZFt,
        double diameterFt,
        FhTagContext tagCtx,
        List<long> createdIds,
        List<FhBuildIssue> issues)
    {
        if (flexPipeTypeId is null)
        {
            issues.Add(new FhBuildIssue(FhBuildIssueKind.MissingRevitType, plan.CircuitIndex, "В шаблоне отсутствует FlexPipeType."));
            return 0;
        }

        var count = 0;
        for (var i = 0; i < plan.SpecialBends.Count; i++)
        {
            var sp = plan.SpecialBends[i];
            var pts = SampleSpecialBendPointsFt(sp, pipeZFt);
            try
            {
                var startTan = new XYZ(sp.StartTangent.X, sp.StartTangent.Y, 0.0).Normalize();
                var endTan = new XYZ(sp.EndTangent.X, sp.EndTangent.Y, 0.0).Normalize();
                var flex = FlexPipe.Create(doc, systemTypeId, flexPipeTypeId, levelId, startTan, endTan, pts);
                var diaParam = flex.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
                if (diaParam is not null && !diaParam.IsReadOnly)
                    diaParam.Set(diameterFt);

                MarkGeneratedElement(flex, tagCtx);
                createdIds.Add(flex.Id.GetValue());
                count++;
            }
            catch (Exception ex)
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.FlexPipeCreationFailed,
                    plan.CircuitIndex,
                    "Ошибка FlexPipe.Create (#" + sp.GroupIndex + ", ω=" + sp.TotalAngleDeg.ToString("F1", CultureInfo.InvariantCulture) + "°): " + ex.Message,
                    sp.StartMm,
                    sp.TotalAngleDeg));
            }
        }
        return count;
    }

    private int CreateElbows(
        Document doc,
        FhCircuitBuildPlan plan,
        ElementId levelId,
        double pipeZFt,
        FhBuildOptions opts,
        FhTagContext tagCtx,
        Dictionary<int, ElementId> segmentStartPipeIds,
        Dictionary<int, ElementId> segmentEndPipeIds,
        Dictionary<(int, int), FhElbowHint> hintByPair,
        List<long> createdIds,
        List<FhBuildIssue> issues)
    {
        var count = 0;
        var level = doc.GetElement(levelId) as Level;
        for (var i = 0; i + 1 < plan.Segments.Count; i++)
        {
            var prevSeg = plan.Segments[i];
            var nextSeg = plan.Segments[i + 1];
            if (nextSeg.BreakChainBefore.HasValue) continue;
            if (prevSeg.EndMm.DistanceTo(nextSeg.StartMm) > FloorHeatingRevitPlanBuilder.FeetToMm(ConnectorMatchToleranceFt)) continue;
            if (!segmentEndPipeIds.TryGetValue(prevSeg.SequenceIndex, out var prevId) ||
                !segmentStartPipeIds.TryGetValue(nextSeg.SequenceIndex, out var nextId)) continue;
            if (doc.GetElement(prevId) is not Pipe prevPipe || doc.GetElement(nextId) is not Pipe nextPipe) continue;

            var (c1, c2) = FindClosestFreeConnectors(prevPipe, nextPipe);
            if (c1 is null || c2 is null) continue;

            var hasHint = hintByPair.TryGetValue((prevSeg.SequenceIndex, nextSeg.SequenceIndex), out var hint);
            // На коротких перемычках (< 200 мм, например двойной отвод 34°..80° с межапексной длиной 61..155 мм вместо S-утки)
            // штатный NewElbowFitting создаёт ADSK-отвод с дефолтным k=2, что может перевернуть короткую трубу
            // и откатить транзакцию. Размещаем экземпляр отвода напрямую с целевым радиусом ДО подключения к трубам.
            if (hasHint && level is not null && (prevSeg.LengthMm < 200.0 || nextSeg.LengthMm < 200.0))
            {
                var directElbow = TryPlaceDirectShortBridgeElbow(
                    doc, level, prevPipe, nextPipe, c1, c2, pipeZFt, opts, hint!, plan.CircuitIndex, issues);
                if (directElbow is not null)
                {
                    MarkGeneratedElement(directElbow, tagCtx);
                    createdIds.Add(directElbow.Id.GetValue());
                    count++;
                    continue;
                }
            }

            FamilyInstance elbow;
            try
            {
                elbow = doc.Create.NewElbowFitting(c1, c2);
                MarkGeneratedElement(elbow, tagCtx);
                createdIds.Add(elbow.Id.GetValue());
                count++;
            }
            catch (Exception ex)
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.ElbowCreationFailed,
                    plan.CircuitIndex,
                    "Не удалось поставить отвод между #" + prevSeg.SequenceIndex + " и #" + nextSeg.SequenceIndex + ": " + ex.Message,
                    prevSeg.EndMm));
                continue;
            }

            if (hasHint)
            {
                TryApplyElbowBendRadius(doc, elbow, opts.ElbowRadiusParameterName, hint!.TargetRadiusMm, plan.CircuitIndex, issues);
                if (nextSeg.LengthMm < 200.0 || prevSeg.LengthMm < 200.0)
                    doc.Regenerate();
            }
        }
        return count;
    }

    private int PlaceUTurnFamilies(
        Document doc,
        FhCircuitBuildPlan plan,
        ElementId levelId,
        double pipeZFt,
        FhBuildOptions opts,
        FhTagContext tagCtx,
        Dictionary<int, ElementId> segmentStartPipeIds,
        Dictionary<int, ElementId> segmentEndPipeIds,
        List<long> createdIds,
        List<FhBuildIssue> issues)
    {
        if (plan.UTurns.Count == 0 || doc.GetElement(levelId) is not Level level)
            return 0;

        var count = 0;
        for (var i = 0; i < plan.UTurns.Count; i++)
        {
            var uturn = plan.UTurns[i];
            var symbolId = _familyProvider.FindFittingSymbolId(doc, opts.UTurnFamilyName, uturn.NominalPitchMm);
            if (symbolId is null || doc.GetElement(symbolId) is not FamilySymbol symbol)
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.MissingFittingFamily,
                    plan.CircuitIndex,
                    "Семейство U-калача '" + opts.UTurnFamilyName + "' (номинал " + uturn.NominalPitchMm + " мм) не загружено — оставлен зазор.",
                    uturn.InsertPointMm,
                    uturn.SpanMm));
                continue;
            }

            try
            {
                if (!symbol.IsActive) symbol.Activate();
                // Размещаем в рабочей точке и выравниваем строго по фактическим коннекторам (см. Alignment.cs) —
                // работает для любого положения Origin в .rfa и обоих знаков обхода (OK / FLIPPED).
                var origin = ToXyz(uturn.InsertPointMm, pipeZFt);
                var instance = doc.Create.NewFamilyInstance(origin, symbol, level, StructuralType.NonStructural);

                TryApplyDoubleParameter(instance, "B", FloorHeatingRevitPlanBuilder.MmToFeet(uturn.SpanMm), plan.CircuitIndex, issues, warnOnly: true);
                TryApplyDoubleParameter(instance, "R", FloorHeatingRevitPlanBuilder.MmToFeet(opts.PipeDiameterMm * 0.5), plan.CircuitIndex, issues, warnOnly: true);
                TryApplyDoubleParameter(instance, "BendRadius", FloorHeatingRevitPlanBuilder.MmToFeet(uturn.BendRadiusMm), plan.CircuitIndex, issues, warnOnly: true);
                TryApplyDoubleParameter(instance, "Depth", FloorHeatingRevitPlanBuilder.MmToFeet(uturn.DepthMm), plan.CircuitIndex, issues, warnOnly: true);
                MarkGeneratedElement(instance, tagCtx);
                doc.Regenerate();

                AlignAndConnectUTurn(doc, instance, uturn, pipeZFt, segmentStartPipeIds, segmentEndPipeIds, plan.CircuitIndex, issues);

                createdIds.Add(instance.Id.GetValue());
                count++;
            }
            catch (Exception ex)
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.FittingPlacementFailed,
                    plan.CircuitIndex,
                    "Ошибка вставки U-калача #" + uturn.SlotIndex + ": " + ex.Message,
                    uturn.InsertPointMm));
            }
        }
        return count;
    }
}
