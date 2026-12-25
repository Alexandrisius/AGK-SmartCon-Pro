using Math = System.Math;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Читает фактические длины и параметр <c>ADSK_Количество</c> (в метрах) с элементов,
/// сгенерированных модулем тёплого пола (по скрытому маркеру <c>ExtensibleStorage</c>),
/// для точной сверки с предрасчётом в окне <c>WebView2</c>.
/// При отсутствии <c>ADSK_Количество</c> на фитингах (например, при выборе пользовательского <c>PipeType</c>)
/// логирует предупреждение и при наличии аналитических длин подставляет их вместо тихого нуля.
/// </summary>
public static class FloorHeatingRevitQuantityReader
{
    private const string AdskQtyParamName = "ADSK_Количество";

    /// <summary>
    /// Возвращает сводку спецификации по всем элементам документа с указанным <paramref name="generationTag"/>.
    /// </summary>
    /// <param name="doc">Активный документ Revit.</param>
    /// <param name="generationTag">Скрытый тег генерации <c>ExtensibleStorage</c>.</param>
    /// <param name="analyticalElbowsFallbackM">Опциональная аналитическая длина дуг отводов (м) при отсутствии <c>ADSK_Количество</c>.</param>
    /// <param name="analyticalUTurnsFallbackM">Опциональная аналитическая длина U-калачей (м) при отсутствии <c>ADSK_Количество</c>.</param>
    public static FhRevitSpecSummary ReadSummary(
        Document doc,
        string generationTag,
        double? analyticalElbowsFallbackM = null,
        double? analyticalUTurnsFallbackM = null)
    {
        var ids = FloorHeatingElementMarker.FindElementIdsByTag(doc, generationTag);
        var pipeLenM = 0.0;
        var pipeCount = 0;
        var elbowsM = 0.0;
        var elbowCount = 0;
        var elbowsMissingQty = 0;
        var uTurnsM = 0.0;
        var uTurnCount = 0;
        var uTurnsMissingQty = 0;

        for (var i = 0; i < ids.Count; i++)
        {
            var elem = doc.GetElement(ids[i]);
            if (elem is Pipe pipe)
            {
                pipeCount++;
                var lenParam = pipe.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH);
                if (lenParam is not null)
                    pipeLenM += FloorHeatingRevitPlanBuilder.FeetToMm(lenParam.AsDouble()) / 1000.0;
            }
            else if (elem is FamilyInstance fi)
            {
                var famName = fi.Symbol?.FamilyName ?? string.Empty;
                var hasQty = TryReadAdskQuantityMeters(fi, out var qty);
                if (famName.IndexOf("Калач", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    uTurnCount++;
                    if (hasQty) uTurnsM += qty;
                    else uTurnsMissingQty++;
                }
                else if (fi.Category?.Id.GetValue() == (long)BuiltInCategory.OST_PipeFitting)
                {
                    elbowCount++;
                    if (hasQty) elbowsM += qty;
                    else elbowsMissingQty++;
                }
            }
        }

        var totalMissingQty = elbowsMissingQty + uTurnsMissingQty;
        var usedFallback = false;

        if (elbowsMissingQty > 0 && elbowsM <= 1e-6 && analyticalElbowsFallbackM is > 0.0)
        {
            elbowsM = analyticalElbowsFallbackM.Value;
            usedFallback = true;
        }
        if (uTurnsMissingQty > 0 && uTurnsM <= 1e-6 && analyticalUTurnsFallbackM is > 0.0)
        {
            uTurnsM = analyticalUTurnsFallbackM.Value;
            usedFallback = true;
        }

        if (totalMissingQty > 0)
        {
            SmartConLogger.Warn(
                "У " + totalMissingQty + " фитингов ТП (отводы=" + elbowsMissingQty + "/" + elbowCount +
                ", калачи=" + uTurnsMissingQty + "/" + uTurnCount + ") отсутствует параметр '" + AdskQtyParamName + "'" +
                (usedFallback ? " — применена аналитическая оценка длин" : string.Empty) +
                " [Action: выберите тип трубы «Авто (SmartCon_ТП_PEX)» на вкладке «Трубы и системы» для точного учёта ADSK_Количество]");
        }

        return new FhRevitSpecSummary
        {
            PipeLengthM = Math.Round(pipeLenM, 2),
            PipeCount = pipeCount,
            ElbowsAdskM = Math.Round(elbowsM, 2),
            ElbowCount = elbowCount,
            UTurnsAdskM = Math.Round(uTurnsM, 2),
            UTurnCount = uTurnCount,
            SBendsAdskM = 0.0,
            SBendCount = 0,
            MissingAdskQuantityCount = totalMissingQty,
            UsedAnalyticalFallback = usedFallback
        };
    }

    private static bool TryReadAdskQuantityMeters(FamilyInstance fi, out double value)
    {
        value = 0.0;
        var p = fi.LookupParameter(AdskQtyParamName);
        if (p is null) return false;
        if (p.StorageType == StorageType.Double)
        {
            value = p.AsDouble();
            return true;
        }
        if (p.StorageType == StorageType.Integer)
        {
            value = p.AsInteger();
            return true;
        }
        return false;
    }
}
