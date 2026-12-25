using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Часть <see cref="FloorHeatingPipeTypeManager"/>: резолв и автосоздание типов трубопроводных систем
/// (<c>SupplyHydronic</c> / <c>ReturnHydronic</c>) и инспекция совместимости всех типов документа для UI.
/// </summary>
public static partial class FloorHeatingPipeTypeManager
{
    /// <summary>
    /// Резолвит пару типов систем (подача + опциональная обратка) по настройкам пользователя.
    /// При пустых именах автоматически подбирает подходящие системы проекта либо создаёт
    /// <see cref="DefaultSupplySystemName"/> / <see cref="DefaultReturnSystemName"/>.
    /// </summary>
    public static (ElementId? SupplySystemTypeId, ElementId? ReturnSystemTypeId) ResolveOrEnsureSystemTypeIds(
        Document doc,
        ITransactionService txService,
        string? requestedSupplyName,
        string? requestedReturnName)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (txService is null) throw new ArgumentNullException(nameof(txService));

        var supplyId = ResolveOrEnsureSingleSystem(
            doc, txService, requestedSupplyName, MEPSystemClassification.SupplyHydronic, DefaultSupplySystemName);

        if (string.Equals(requestedReturnName, SameAsSupplyToken, StringComparison.OrdinalIgnoreCase))
            return (supplyId, supplyId);

        if (!string.IsNullOrWhiteSpace(requestedReturnName) &&
            string.Equals(requestedReturnName, requestedSupplyName, StringComparison.OrdinalIgnoreCase))
            return (supplyId, supplyId);

        var returnId = ResolveOrEnsureSingleSystem(
            doc, txService, requestedReturnName, MEPSystemClassification.ReturnHydronic, DefaultReturnSystemName);

        return (supplyId, returnId ?? supplyId);
    }

    /// <summary>
    /// Собирает информацию о всех типах труб и трубопроводных системах документа для вкладки «Трубы и системы».
    /// </summary>
    public static FhRevitDocumentPipingInfo InspectDocumentPiping(Document doc)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));

        var pipeInfos = new List<FhRevitPipeTypeInspection>();
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(PipeType)))
        {
            foreach (var elem in col)
            {
                if (elem is PipeType pt && !string.IsNullOrWhiteSpace(pt.Name))
                    pipeInfos.Add(InspectSinglePipeType(doc, pt));
            }
        }
        pipeInfos.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var sysInfos = new List<FhRevitSystemTypeInspection>();
        var allSysTypes = new List<PipingSystemType>();
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)))
        {
            foreach (var elem in col)
            {
                if (elem is PipingSystemType st && !string.IsNullOrWhiteSpace(st.Name))
                {
                    allSysTypes.Add(st);
                    var cls = st.SystemClassification switch
                    {
                        MEPSystemClassification.SupplyHydronic => "SupplyHydronic",
                        MEPSystemClassification.ReturnHydronic => "ReturnHydronic",
                        _ => "Other"
                    };
                    sysInfos.Add(new FhRevitSystemTypeInspection(st.Name, cls));
                }
            }
        }
        sysInfos.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var suggestedSup = PickBestSystemByClassification(allSysTypes, MEPSystemClassification.SupplyHydronic)?.Name;
        var suggestedRet = PickBestSystemByClassification(allSysTypes, MEPSystemClassification.ReturnHydronic)?.Name;

        return new FhRevitDocumentPipingInfo(pipeInfos, sysInfos, suggestedSup, suggestedRet);
    }

    /// <summary>Проверяет совместимость одного <see cref="PipeType"/> (отвод на позиции 0 и наличие Ø16/17/20).</summary>
    internal static FhRevitPipeTypeInspection InspectSinglePipeType(Document doc, PipeType pipeType)
    {
        var isManaged = string.Equals(pipeType.Name, DefaultPipeTypeName, StringComparison.OrdinalIgnoreCase);
        var rpm = pipeType.RoutingPreferenceManager;

        var hasCompatibleElbow = false;
        if (rpm.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows) > 0)
        {
            var topRule = rpm.GetRule(RoutingPreferenceRuleGroupType.Elbows, 0);
            if (doc.GetElement(topRule.MEPPartId) is FamilySymbol fs &&
                string.Equals(fs.FamilyName, FloorHeatingEmbeddedFamilies.ElbowFamilyName, StringComparison.OrdinalIgnoreCase))
            {
                hasCompatibleElbow = true;
            }
        }

        var available = new HashSet<int>();
        var segCount = rpm.GetNumberOfRules(RoutingPreferenceRuleGroupType.Segments);
        for (var i = 0; i < segCount; i++)
        {
            var segRule = rpm.GetRule(RoutingPreferenceRuleGroupType.Segments, i);
            if (doc.GetElement(segRule.MEPPartId) is not Segment seg) continue;
            foreach (var sz in seg.GetSizes())
            {
                var nomMm = FloorHeatingRevitPlanBuilder.FeetToMm(sz.NominalDiameter);
                var outMm = FloorHeatingRevitPlanBuilder.FeetToMm(sz.OuterDiameter);
                for (var k = 0; k < StandardSizesMm.Length; k++)
                {
                    var std = StandardSizesMm[k].NominalMm;
                    if (System.Math.Abs(nomMm - std) <= 0.35 || System.Math.Abs(outMm - std) <= 0.35)
                        available.Add(std);
                }
            }
        }

        var sortedAvail = available.OrderBy(x => x).ToList();
        var warnings = new List<string>(2);
        if (!hasCompatibleElbow)
            warnings.Add("в трассировке на позиции 0 не задан встроенный отвод «" + FloorHeatingEmbeddedFamilies.ElbowFamilyName + "»");
        var missingDias = StandardSizesMm
            .Select(s => s.NominalMm)
            .Where(d => !available.Contains(d))
            .ToList();
        if (missingDias.Count > 0)
            warnings.Add("в сегментах отсутствуют диаметры Ø" + string.Join("/Ø", missingDias) + " мм");

        var warning = warnings.Count > 0 ? string.Join("; ", warnings) + "." : null;
        return new FhRevitPipeTypeInspection(pipeType.Name, isManaged, hasCompatibleElbow, sortedAvail, warning);
    }

    private static ElementId? ResolveOrEnsureSingleSystem(
        Document doc,
        ITransactionService txService,
        string? requestedName,
        MEPSystemClassification targetClassification,
        string defaultCreateName)
    {
        var all = new List<PipingSystemType>();
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)))
        {
            foreach (var elem in col)
            {
                if (elem is PipingSystemType st)
                    all.Add(st);
            }
        }

        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            var exact = all.FirstOrDefault(s => string.Equals(s.Name, requestedName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact.Id;

            SmartConLogger.Warn(
                "Тип трубопроводной системы '" + requestedName + "' не найден в проекте — выполняется автоподбор (" +
                targetClassification + ") [Action: проверьте настройки систем на вкладке «Трубы и системы»]");
        }

        var best = PickBestSystemByClassification(all, targetClassification);
        if (best is not null)
            return best.Id;

        // Подбираем свободное имя на случай, если defaultCreateName уже занято системой другой классификации.
        var uniqueName = ChooseUniqueSystemName(all, defaultCreateName);
        ElementId? createdId = null;
        var committed = txService.RunInTransaction(doc, "SmartCon: создание типа системы ТП", d =>
        {
            try
            {
                var created = PipingSystemType.Create(d, targetClassification, uniqueName);
                createdId = created.Id;
            }
            catch (Exception ex)
            {
                SmartConLogger.Warn(
                    "PipingSystemType.Create '" + uniqueName + "' (" + targetClassification + ") failed: " + ex.Message +
                    " [Action: проверьте наличие типов трубопроводных систем в проекте]");
            }
        });

        if (committed && createdId is not null)
        {
            SmartConLogger.Info("Created PipingSystemType: '" + uniqueName + "' (" + targetClassification + ")");
            return createdId;
        }

        return all.FirstOrDefault()?.Id;
    }

    private static string ChooseUniqueSystemName(List<PipingSystemType> existing, string baseName)
    {
        if (!existing.Any(s => string.Equals(s.Name, baseName, StringComparison.OrdinalIgnoreCase)))
            return baseName;

        for (var suffix = 2; suffix <= 10; suffix++)
        {
            var candidate = baseName + "_" + suffix.ToString(CultureInfo.InvariantCulture);
            if (!existing.Any(s => string.Equals(s.Name, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }
        return baseName + "_" + Guid.NewGuid().ToString("N").Substring(0, 4);
    }

    private static PipingSystemType? PickBestSystemByClassification(
        List<PipingSystemType> all,
        MEPSystemClassification classification)
    {
        var candidates = all.Where(s => s.SystemClassification == classification).ToList();
        if (candidates.Count == 0)
            return null;

        // Приоритет для русскоязычных ADSK/BIM2B-шаблонов напольного отопления.
        string[] preferredTokens = classification == MEPSystemClassification.SupplyHydronic
            ? ["Т11", "Т1.1", "ТП_Под", "Тёпл", "Тепл", "ADSK_Отопление", "Под"]
            : ["Т21", "Т2.1", "ТП_Обр", "Тёпл", "Тепл", "ADSK_Отопление", "Обр"];

        for (var t = 0; t < preferredTokens.Length; t++)
        {
            var match = candidates.FirstOrDefault(s =>
                s.Name.IndexOf(preferredTokens[t], StringComparison.OrdinalIgnoreCase) >= 0);
            if (match is not null)
                return match;
        }

        return candidates[0];
    }
}
