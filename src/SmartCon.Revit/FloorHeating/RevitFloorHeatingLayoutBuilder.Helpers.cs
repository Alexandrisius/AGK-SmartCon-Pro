using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Часть <see cref="RevitFloorHeatingLayoutBuilder"/>: вспомогательные методы стыковки коннекторов,
/// измерения длин, записи параметров, работы с тегами и резолва типов документа.
/// Вынесена из <c>.Fittings.cs</c> для соблюдения лимита размера файлов.
/// </summary>
public sealed partial class RevitFloorHeatingLayoutBuilder
{
    private static double MeasureCreatedLengthMm(Document doc, List<long> createdIds)
    {
        var totalMm = 0.0;
        for (var i = 0; i < createdIds.Count; i++)
        {
            var elem = doc.GetElement(ElementIdCompat.Create(createdIds[i]));
            if (elem is Pipe or FlexPipe)
            {
                var lenParam = elem.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH);
                if (lenParam is not null)
                    totalMm += FloorHeatingRevitPlanBuilder.FeetToMm(lenParam.AsDouble());
            }
        }
        return totalMm;
    }

    private static List<XYZ> SampleSpecialBendPointsFt(FhSpecialBendPlan bend, double zFt)
    {
        var points = new List<XYZ>();
        for (var a = 0; a < bend.Arcs.Count; a++)
        {
            var arc = bend.Arcs[a];
            var steps = System.Math.Max(4, (int)System.Math.Ceiling(System.Math.Abs(arc.SweepAngleRad) / (System.Math.PI / 6.0)));
            var startIdx = a == 0 ? 0 : 1;
            for (var s = startIdx; s <= steps; s++)
            {
                var angle = s == steps ? arc.EndAngleRad : arc.StartAngleRad + arc.SweepAngleRad * s / steps;
                points.Add(ToXyz(arc.PointAtAngle(angle), zFt));
            }
        }
        return points;
    }

    private const string Bim2bBendCoeffParam = "Коэффициент гиба";
    private const string Bim2bArcRadiusParam = "Z";

    /// <summary>
    /// Задаёт целевой радиус осевой дуги гибки (<paramref name="targetRadiusMm"/>) на отводе:
    /// напрямую через <paramref name="radiusParameterName"/> (если параметр свободен) либо через
    /// формульный <c>Коэффициент гиба</c> семейства типа «Поворот трубы» (BIM2B), где фактическим
    /// радиусом осевой дуги является <c>Z = L / tan(Угол / 2)</c>.
    /// </summary>
    private static void TryApplyElbowBendRadius(
        Document doc,
        FamilyInstance elbow,
        string? radiusParameterName,
        double targetRadiusMm,
        int circuitIndex,
        List<FhBuildIssue> issues)
    {
        if (!(targetRadiusMm > 0.0) || double.IsNaN(targetRadiusMm) || double.IsInfinity(targetRadiusMm)) return;

        var targetRadiusFt = FloorHeatingRevitPlanBuilder.MmToFeet(targetRadiusMm);
        if (!string.IsNullOrWhiteSpace(radiusParameterName))
        {
            var direct = elbow.LookupParameter(radiusParameterName!);
            if (direct is not null && !direct.IsReadOnly && direct.StorageType == StorageType.Double)
            {
                TryApplyDoubleParameter(elbow, radiusParameterName!, targetRadiusFt, circuitIndex, issues);
                return;
            }
        }

        // Fallback для формульного семейства BIM2B «Поворот трубы»: меняем свободный «Коэффициент гиба» по фактическому Z.
        var coeffParam = elbow.LookupParameter(Bim2bBendCoeffParam);
        var zParam = elbow.LookupParameter(Bim2bArcRadiusParam);
        if (coeffParam is null || coeffParam.IsReadOnly || coeffParam.StorageType != StorageType.Double ||
            zParam is null || zParam.StorageType != StorageType.Double)
        {
            if (!string.IsNullOrWhiteSpace(radiusParameterName))
                TryApplyDoubleParameter(elbow, radiusParameterName!, targetRadiusFt, circuitIndex, issues);
            return;
        }

        try
        {
            var currentZFt = zParam.AsDouble();
            if (currentZFt <= 1e-6)
            {
                doc.Regenerate();
                currentZFt = zParam.AsDouble();
            }

            if (currentZFt <= 1e-6)
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.ElbowRadiusParameterNotSet,
                    circuitIndex,
                    "Параметр 'Z' отвода равен 0 — не удалось вычислить 'Коэффициент гиба'."));
                return;
            }

            var currentCoeff = coeffParam.AsDouble();
            if (!(currentCoeff > 1e-6) || double.IsNaN(currentCoeff) || double.IsInfinity(currentCoeff))
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.ElbowRadiusParameterNotSet,
                    circuitIndex,
                    "Текущее значение параметра 'Коэффициент гиба' некорректно — пересчёт отменён."));
                return;
            }

            var baseZFt = currentZFt / currentCoeff;
            var targetCoeff = targetRadiusFt / baseZFt;
            if (!(targetCoeff > 0.0) || double.IsNaN(targetCoeff) || double.IsInfinity(targetCoeff))
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.ElbowRadiusParameterNotSet,
                    circuitIndex,
                    "Расчётное значение 'Коэффициент гиба' некорректно — запись отменена."));
                return;
            }

            if (!coeffParam.Set(targetCoeff))
            {
                issues.Add(new FhBuildIssue(
                    FhBuildIssueKind.ElbowRadiusParameterNotSet,
                    circuitIndex,
                    "Revit отклонил запись в параметр 'Коэффициент гиба'."));
            }
        }
        catch (Exception ex)
        {
            issues.Add(new FhBuildIssue(
                FhBuildIssueKind.ElbowRadiusParameterNotSet,
                circuitIndex,
                "Ошибка расчёта/записи 'Коэффициент гиба': " + ex.Message));
        }
    }

    private static void TryApplyDoubleParameter(
        FamilyInstance instance,
        string parameterName,
        double valueFt,
        int circuitIndex,
        List<FhBuildIssue> issues,
        bool warnOnly = false)
    {
        try
        {
            var param = instance.LookupParameter(parameterName);
            if (param is null || param.IsReadOnly || param.StorageType != StorageType.Double)
            {
                if (!warnOnly)
                    issues.Add(new FhBuildIssue(FhBuildIssueKind.ElbowRadiusParameterNotSet, circuitIndex, "Параметр '" + parameterName + "' недоступен на отводе."));
                return;
            }
            if (!param.Set(valueFt) && !warnOnly)
                issues.Add(new FhBuildIssue(FhBuildIssueKind.ElbowRadiusParameterNotSet, circuitIndex, "Revit отклонил запись в параметр '" + parameterName + "'."));
        }
        catch (Exception ex)
        {
            if (!warnOnly)
                issues.Add(new FhBuildIssue(FhBuildIssueKind.ElbowRadiusParameterNotSet, circuitIndex, "Ошибка записи параметра '" + parameterName + "': " + ex.Message));
        }
    }

    private static (Connector? First, Connector? Second) FindClosestFreeConnectors(Pipe firstPipe, Pipe secondPipe) =>
        FindClosestFreeConnectors(firstPipe.ConnectorManager.Connectors, secondPipe.ConnectorManager.Connectors);

    private static (Connector? First, Connector? Second) FindClosestFreeConnectors(ConnectorSet setA, ConnectorSet setB)
    {
        Connector? bestA = null;
        Connector? bestB = null;
        var minDist = double.MaxValue;
        foreach (Connector c1 in setA)
        {
            if (c1.IsConnected || c1.ConnectorType == ConnectorType.Curve) continue;
            foreach (Connector c2 in setB)
            {
                if (c2.IsConnected || c2.ConnectorType == ConnectorType.Curve) continue;
                var d = c1.Origin.DistanceTo(c2.Origin);
                if (d < minDist) { minDist = d; bestA = c1; bestB = c2; }
            }
        }
        return minDist <= ConnectorMatchToleranceFt ? (bestA, bestB) : (null, null);
    }

    private static Dictionary<(int, int), FhElbowHint> BuildElbowHintMap(IReadOnlyList<FhElbowHint> hints)
    {
        var map = new Dictionary<(int, int), FhElbowHint>(hints.Count);
        for (var i = 0; i < hints.Count; i++)
            map[(hints[i].FirstSegmentIndex, hints[i].SecondSegmentIndex)] = hints[i];
        return map;
    }

    // Префикс устаревших опорных плоскостей (сохранён в ClearGenerated для чистой перестройки ранее созданных моделей).
    private const string RefPlaneNamePrefix = "SC_FH_RP__";
    private const string RefPlaneNameSeparator = "__";

    private static string SanitizeRefPlaneTag(string tag) =>
        tag.Replace("|", RefPlaneNameSeparator)
           .Replace('\\', '_').Replace(':', '_').Replace('{', '_').Replace('}', '_')
           .Replace('[', '_').Replace(']', '_').Replace(';', '_').Replace('<', '_').Replace('>', '_')
           .Replace('?', '_').Replace('`', '_').Replace('~', '_');

    private static void CollectTaggedElements(Document doc, Type elementType, string tag, List<ElementId> target)
    {
        using var collector = new FilteredElementCollector(doc).OfClass(elementType);
        foreach (var elem in collector)
            if (HasTag(elem, tag)) target.Add(elem.Id);
    }

    private static void CollectTaggedReferencePlanes(Document doc, string generationTag, List<ElementId> target)
    {
        var prefix = RefPlaneNamePrefix + SanitizeRefPlaneTag(generationTag) + RefPlaneNameSeparator;
        using var collector = new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane));
        foreach (var elem in collector)
        {
            if (elem is ReferencePlane rp && !string.IsNullOrEmpty(rp.Name) && rp.Name.StartsWith(prefix, StringComparison.Ordinal))
                target.Add(rp.Id);
        }
    }

    private static bool HasTag(Element elem, string tag)
    {
        var comment = elem.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
        return !string.IsNullOrEmpty(comment) &&
               (string.Equals(comment, tag, StringComparison.Ordinal) || comment!.StartsWith(tag + "|", StringComparison.Ordinal));
    }

    internal sealed record FhTagContext(
        string GenerationTag,
        string CollectorId,
        int CircuitIndex,
        string LegacyCommentTag,
        bool WriteLegacyComment);

    private static void MarkGeneratedElement(Element elem, FhTagContext ctx)
    {
        FloorHeatingElementMarker.Mark(elem, ctx.GenerationTag, ctx.CollectorId, ctx.CircuitIndex);
        if (ctx.WriteLegacyComment)
            SetCommentTag(elem, ctx.LegacyCommentTag);
    }

    private static void SetCommentTag(Element elem, string tag)
    {
        var comment = elem.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
        if (comment is not null && !comment.IsReadOnly) comment.Set(tag);
    }

    private static XYZ ToXyz(FhPoint ptMm, double zFt) =>
        new(FloorHeatingRevitPlanBuilder.MmToFeet(ptMm.X), FloorHeatingRevitPlanBuilder.MmToFeet(ptMm.Y), zFt);

    private static double GetLevelElevationFt(Document doc, ElementId levelId) =>
        doc.GetElement(levelId) is Level lvl ? lvl.Elevation : 0.0;

    private static ElementId? ResolvePipeTypeId(Document doc, string? name)
    {
        using var collector = new FilteredElementCollector(doc).OfClass(typeof(PipeType));
        ElementId? fallback = null;
        foreach (var elem in collector)
        {
            fallback ??= elem.Id;
            if (!string.IsNullOrWhiteSpace(name) && string.Equals(elem.Name, name, StringComparison.OrdinalIgnoreCase))
                return elem.Id;
        }
        return fallback;
    }

    private static ElementId? ResolveFlexPipeTypeId(Document doc)
    {
        using var collector = new FilteredElementCollector(doc).OfClass(typeof(FlexPipeType));
        return collector.FirstElementId() is var id && id != ElementId.InvalidElementId ? id : null;
    }

    private static ElementId? ResolvePipingSystemTypeId(Document doc, string? name)
    {
        using var collector = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType));
        ElementId? fallback = null;
        ElementId? hydronicFallback = null;
        foreach (var elem in collector)
        {
            if (elem is not PipingSystemType pst) continue;
            fallback ??= pst.Id;
            if (pst.SystemClassification == MEPSystemClassification.SupplyHydronic) hydronicFallback ??= pst.Id;
            if (!string.IsNullOrWhiteSpace(name) && string.Equals(pst.Name, name, StringComparison.OrdinalIgnoreCase)) return pst.Id;
        }
        return hydronicFallback ?? fallback;
    }

    private static ElementId? ResolveLevelId(Document doc, string? name)
    {
        using var collector = new FilteredElementCollector(doc).OfClass(typeof(Level));
        Level? lowest = null;
        foreach (var elem in collector)
        {
            if (elem is not Level lvl) continue;
            if (!string.IsNullOrWhiteSpace(name) && string.Equals(lvl.Name, name, StringComparison.OrdinalIgnoreCase)) return lvl.Id;
            if (lowest is null || lvl.Elevation < lowest.Elevation) lowest = lvl;
        }
        return lowest?.Id;
    }

    private static string BuildMissingTypeMessage(ElementId? pipeTypeId, ElementId? systemTypeId, ElementId? levelId)
    {
        var missing = new List<string>(3);
        if (pipeTypeId is null) missing.Add("PipeType");
        if (systemTypeId is null) missing.Add("PipingSystemType");
        if (levelId is null) missing.Add("Level");
        return "В документе Revit не найдены обязательные типы: " + string.Join(", ", missing);
    }
}
