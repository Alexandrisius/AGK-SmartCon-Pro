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
    private static int CreateStraightPipes(
        Document doc,
        FhCircuitBuildPlan plan,
        ElementId systemTypeId,
        ElementId pipeTypeId,
        ElementId levelId,
        double pipeZFt,
        double diameterFt,
        FhTagContext tagCtx,
        Dictionary<int, ElementId> segmentPipeIds,
        List<long> createdIds,
        List<FhBuildIssue> issues)
    {
        var count = 0;
        for (var i = 0; i < plan.Segments.Count; i++)
        {
            var seg = plan.Segments[i];
            try
            {
                var pipe = Pipe.Create(doc, systemTypeId, pipeTypeId, levelId, ToXyz(seg.StartMm, pipeZFt), ToXyz(seg.EndMm, pipeZFt));
                var diaParam = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
                if (diaParam is not null && !diaParam.IsReadOnly)
                    diaParam.Set(diameterFt);

                MarkGeneratedElement(pipe, tagCtx);
                segmentPipeIds[seg.SequenceIndex] = pipe.Id;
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
        Dictionary<int, ElementId> segmentPipeIds,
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
            if (!segmentPipeIds.TryGetValue(prevSeg.SequenceIndex, out var prevId) ||
                !segmentPipeIds.TryGetValue(nextSeg.SequenceIndex, out var nextId)) continue;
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
        Dictionary<int, ElementId> segmentPipeIds,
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

                AlignAndConnectUTurn(doc, instance, uturn, pipeZFt, segmentPipeIds, plan.CircuitIndex, issues);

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
