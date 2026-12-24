using Math = System.Math;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Читает фактические длины и параметр <c>ADSK_Количество</c> (в метрах) с элементов,
/// сгенерированных модулем тёплого пола (по скрытому маркеру <c>ExtensibleStorage</c>),
/// для точной сверки с предрасчётом в окне <c>WebView2</c>.
/// </summary>
public static class FloorHeatingRevitQuantityReader
{
    private const string AdskQtyParamName = "ADSK_Количество";

    /// <summary>
    /// Возвращает сводку спецификации по всем элементам документа с указанным <paramref name="generationTag"/>.
    /// </summary>
    public static FhRevitSpecSummary ReadSummary(Document doc, string generationTag)
    {
        var ids = FloorHeatingElementMarker.FindElementIdsByTag(doc, generationTag);
        var pipeLenM = 0.0;
        var pipeCount = 0;
        var elbowsM = 0.0;
        var elbowCount = 0;
        var uTurnsM = 0.0;
        var uTurnCount = 0;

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
                var qty = ReadAdskQuantityMeters(fi);
                if (famName.IndexOf("Калач", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    uTurnCount++;
                    uTurnsM += qty;
                }
                else if (fi.Category?.Id.GetValue() == (long)BuiltInCategory.OST_PipeFitting)
                {
                    elbowCount++;
                    elbowsM += qty;
                }
            }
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
            SBendCount = 0
        };
    }

    private static double ReadAdskQuantityMeters(FamilyInstance fi)
    {
        var p = fi.LookupParameter(AdskQtyParamName);
        if (p is null) return 0.0;
        if (p.StorageType == StorageType.Double)
            return p.AsDouble();
        if (p.StorageType == StorageType.Integer)
            return p.AsInteger();
        return 0.0;
    }
}
