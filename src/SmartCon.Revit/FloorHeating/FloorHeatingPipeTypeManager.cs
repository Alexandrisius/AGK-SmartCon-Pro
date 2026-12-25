using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Результат проверки совместимости одного <see cref="PipeType"/> проекта для построения тёплого пола.
/// </summary>
public sealed record FhRevitPipeTypeInspection(
    string Name,
    bool IsSmartConManaged,
    bool HasCompatibleElbow,
    IReadOnlyList<int> AvailableDiametersMm,
    string? Warning);

/// <summary>
/// Информация об одном <see cref="PipingSystemType"/> документа Revit для выбора подачи/обратки.
/// </summary>
public sealed record FhRevitSystemTypeInspection(
    string Name,
    string Classification);

/// <summary>
/// Результат инспекции всех типов труб и систем активного документа Revit.
/// </summary>
public sealed record FhRevitDocumentPipingInfo(
    IReadOnlyList<FhRevitPipeTypeInspection> PipeTypes,
    IReadOnlyList<FhRevitSystemTypeInspection> SystemTypes,
    string? SuggestedSupplySystemName,
    string? SuggestedReturnSystemName);

/// <summary>
/// Сервис управления выделенным типом трубы <c>SmartCon_ТП_PEX</c> (с собственным <see cref="PipeScheduleType"/>,
/// <see cref="PipeSegment"/> на диаметры <c>Ø16×2.2</c>, <c>Ø17×2.0</c>, <c>Ø20×2.8</c> и встроенным отводом)
/// и безопасного резолва типов систем подачи/обратки без изменения пользовательских типов проекта.
/// Методы работы с системами и инспекции документа вынесены в <c>FloorHeatingPipeTypeManager.Systems.cs</c>.
/// </summary>
public static partial class FloorHeatingPipeTypeManager
{
    /// <summary>Имя выделенного типа трубопроводов SmartCon для водяного тёплого пола.</summary>
    public const string DefaultPipeTypeName = "SmartCon_ТП_PEX";

    /// <summary>Имя сортамента (<see cref="PipeScheduleType"/>) для сегмента труб SmartCon.</summary>
    public const string DefaultScheduleName = "SmartCon_ТП_PEX";

    /// <summary>Имя материала сегмента труб SmartCon (для уникальности пары MaterialId + ScheduleId).</summary>
    public const string DefaultMaterialName = "SmartCon_PEX-a";

    /// <summary>Имя создаваемой по умолчанию системы подачи тёплого пола (если в проекте нет ни одной SupplyHydronic).</summary>
    public const string DefaultSupplySystemName = "SmartCon_ТП_Подача";

    /// <summary>Имя создаваемой по умолчанию системы обратки тёплого пола (если в проекте нет ни одной ReturnHydronic).</summary>
    public const string DefaultReturnSystemName = "SmartCon_ТП_Обратка";

    /// <summary>Служебный маркер настройки «единая система с подачей» для обратки.</summary>
    public const string SameAsSupplyToken = "__SAME__";

    /// <summary>Стандартные размеры PEX-труб тёплого пола: (номинал, внутренний, наружный) в мм.</summary>
    public static readonly (int NominalMm, double InnerMm, double OuterMm)[] StandardSizesMm =
    [
        (16, 11.6, 16.0),
        (17, 13.0, 17.0),
        (20, 14.4, 20.0)
    ];

    private const double SizeToleranceFt = 0.0005; // ~0.15 мм

    /// <summary>
    /// Гарантирует существование и корректную настройку выделенного типа трубы <see cref="DefaultPipeTypeName"/>:
    /// дублирует базовый <see cref="PipeType"/> проекта (не трогая настройки пользователя),
    /// создаёт собственный <see cref="PipeScheduleType"/> + <see cref="PipeSegment"/> с размерами Ø16/17/20
    /// и назначает встроенный отвод <see cref="FloorHeatingEmbeddedFamilies.ElbowFamilyName"/> на позицию 0.
    /// Если тип уже полностью настроен — возвращает его ID без открытия пустой транзакции.
    /// </summary>
    public static ElementId? EnsureSmartConPipeType(
        Document doc,
        ITransactionService txService,
        IFloorHeatingFamilyProvider familyProvider)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (txService is null) throw new ArgumentNullException(nameof(txService));
        if (familyProvider is null) throw new ArgumentNullException(nameof(familyProvider));

        using var _scope = SmartConLogger.BeginScope("FloorHeatingPipeType", ("Method", nameof(EnsureSmartConPipeType)));

        // Сначала гарантируем, что встроенный отвод загружен в проект (LoadFamily запускает свою транзакцию).
        var elbowSymbolId = familyProvider.FindFittingSymbolId(doc, FloorHeatingEmbeddedFamilies.ElbowFamilyName);
        if (elbowSymbolId is null)
        {
            familyProvider.EnsureFamilyLoadedFromResource(
                doc,
                FloorHeatingEmbeddedFamilies.ElbowFamilyName,
                FloorHeatingEmbeddedFamilies.ResourceAssembly,
                FloorHeatingEmbeddedFamilies.ElbowResourceName);
            elbowSymbolId = familyProvider.FindFittingSymbolId(doc, FloorHeatingEmbeddedFamilies.ElbowFamilyName);
        }

        // Быстрая read-only проверка: если наш PipeType уже полностью настроен (сегмент Ø16/17/20 + наш отвод с All),
        // не открываем лишнюю пустую транзакцию в Undo-стеке Revit.
        var existingManaged = FindPipeTypeByName(doc, DefaultPipeTypeName);
        if (existingManaged is not null && IsManagedPipeTypeFullyConfigured(doc, existingManaged, elbowSymbolId))
        {
            SmartConLogger.Debug("SmartCon PipeType already configured (skip tx): '" + DefaultPipeTypeName + "'");
            return existingManaged.Id;
        }

        ElementId? resultPipeTypeId = null;
        var createdPipeType = false;
        var createdSegment = false;
        var sizesAdded = 0;
        var elbowConfigured = false;

        var committed = txService.RunInTransaction(doc, "SmartCon: настройка типа трубы ТП", d =>
        {
            var segment = EnsureSmartConPipeSegment(d, out createdSegment, out sizesAdded);
            var pipeType = FindPipeTypeByName(d, DefaultPipeTypeName);
            if (pipeType is null)
            {
                var prototype = FindAnyPipeType(d);
                if (prototype is null)
                {
                    SmartConLogger.Warn(
                        "В документе нет ни одного системного PipeType для дублирования '" + DefaultPipeTypeName +
                        "' [Action: откройте шаблон с настроенными трубопроводами]");
                    return;
                }

                pipeType = prototype.Duplicate(DefaultPipeTypeName) as PipeType;
                createdPipeType = pipeType is not null;
            }

            if (pipeType is null)
                return;

            var rpm = pipeType.RoutingPreferenceManager;
            if (segment is not null)
                SetSingleRuleAtTop(rpm, RoutingPreferenceRuleGroupType.Segments, segment.Id, "SmartCon PEX Ø16/17/20");

            if (elbowSymbolId is not null && d.GetElement(elbowSymbolId) is FamilySymbol elbowSym)
            {
                if (!elbowSym.IsActive)
                {
                    elbowSym.Activate();
                    d.Regenerate();
                }

                SetSingleRuleAtTop(rpm, RoutingPreferenceRuleGroupType.Elbows, elbowSym.Id, "SmartCon ADSK PEX Bend");
                elbowConfigured = true;
            }

            resultPipeTypeId = pipeType.Id;
        });

        if (!committed || resultPipeTypeId is null)
        {
            SmartConLogger.Warn(
                "Не удалось подготовить выделенный тип трубы '" + DefaultPipeTypeName +
                "' (committed=" + committed + ") [Action: проверьте наличие базового PipeType и прав редактирования документа]");
            return null;
        }

        SmartConLogger.Info(
            "SmartCon PipeType ready: name='" + DefaultPipeTypeName +
            "', createdType=" + createdPipeType +
            ", createdSegment=" + createdSegment +
            ", sizesAdded=" + sizesAdded +
            ", elbowConfigured=" + elbowConfigured);
        return resultPipeTypeId;
    }

    /// <summary>
    /// Резолвит тип трубы для построения: для пустого имени или <see cref="DefaultPipeTypeName"/>
    /// создаёт/обновляет выделенный <see cref="DefaultPipeTypeName"/>; для пользовательского типа
    /// возвращает его без перезаписи правил (с предупреждением в лог, если тип несовместим).
    /// </summary>
    public static ElementId? ResolveOrEnsurePipeTypeId(
        Document doc,
        ITransactionService txService,
        IFloorHeatingFamilyProvider familyProvider,
        string? requestedPipeTypeName,
        double targetDiameterMm,
        bool suppressCompatibilityWarnings = false)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));

        var isAuto = string.IsNullOrWhiteSpace(requestedPipeTypeName) ||
                     string.Equals(requestedPipeTypeName, DefaultPipeTypeName, StringComparison.OrdinalIgnoreCase);
        if (isAuto)
            return EnsureSmartConPipeType(doc, txService, familyProvider);

        var explicitType = FindPipeTypeByName(doc, requestedPipeTypeName!);
        if (explicitType is not null)
        {
            if (!suppressCompatibilityWarnings)
            {
                var info = InspectSinglePipeType(doc, explicitType);
                if (!info.HasCompatibleElbow)
                {
                    SmartConLogger.Warn(
                        "Выбранный пользовательский PipeType '" + explicitType.Name +
                        "' не содержит встроенный отвод '" + FloorHeatingEmbeddedFamilies.ElbowFamilyName +
                        "' на позиции 0 — возможны сбои отводов или нулевое ADSK_Количество [Action: выберите «Авто (SmartCon_ТП_PEX)» на вкладке «Трубы и системы»]");
                }

                var targetInt = (int)System.Math.Round(targetDiameterMm);
                if (!info.AvailableDiametersMm.Contains(targetInt))
                {
                    SmartConLogger.Warn(
                        "Выбранный пользовательский PipeType '" + explicitType.Name +
                        "' не содержит диаметр Ø" + targetInt.ToString(CultureInfo.InvariantCulture) +
                        " мм в сегментах [Action: выберите «Авто (SmartCon_ТП_PEX)» на вкладке «Трубы и системы»]");
                }
            }

            return explicitType.Id;
        }

        if (!suppressCompatibilityWarnings)
        {
            SmartConLogger.Warn(
                "Запрошенный PipeType '" + requestedPipeTypeName +
                "' не найден в документе — используется выделенный '" + DefaultPipeTypeName +
                "' [Action: обновите выбор типа трубы на вкладке «Трубы и системы»]");
        }
        return EnsureSmartConPipeType(doc, txService, familyProvider);
    }

    private static bool IsManagedPipeTypeFullyConfigured(Document doc, PipeType pipeType, ElementId? elbowSymbolId)
    {
        var rpm = pipeType.RoutingPreferenceManager;
        if (rpm.GetNumberOfRules(RoutingPreferenceRuleGroupType.Segments) != 1)
            return false;

        var segRule = rpm.GetRule(RoutingPreferenceRuleGroupType.Segments, 0);
        if (!IsRuleAllSizes(segRule) || doc.GetElement(segRule.MEPPartId) is not PipeSegment seg)
            return false;

        var segSizes = seg.GetSizes();
        for (var i = 0; i < StandardSizesMm.Length; i++)
        {
            var expectedFt = FloorHeatingRevitPlanBuilder.MmToFeet(StandardSizesMm[i].NominalMm);
            if (!segSizes.Any(s => System.Math.Abs(s.NominalDiameter - expectedFt) <= SizeToleranceFt))
                return false;
        }

        if (elbowSymbolId is not null)
        {
            if (rpm.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows) != 1)
                return false;
            var elbowRule = rpm.GetRule(RoutingPreferenceRuleGroupType.Elbows, 0);
            if (elbowRule.MEPPartId != elbowSymbolId || !IsRuleAllSizes(elbowRule))
                return false;
            if (doc.GetElement(elbowSymbolId) is FamilySymbol sym && !sym.IsActive)
                return false;
        }

        return true;
    }

    private static PipeSegment? EnsureSmartConPipeSegment(Document doc, out bool created, out int sizesAdded)
    {
        created = false;
        sizesAdded = 0;

        var scheduleId = EnsurePipeScheduleType(doc, DefaultScheduleName);
        if (scheduleId is null)
            return null;

        var materialId = EnsureMaterial(doc, DefaultMaterialName);
        if (materialId is null)
            return null;

        // Ищем существующий PipeSegment именно для пары (SmartCon_PEX-a, SmartCon_ТП_PEX) или любого с нашим сортом.
        PipeSegment? existing = null;
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(PipeSegment)))
        {
            foreach (var elem in col)
            {
                if (elem is PipeSegment ps && ps.ScheduleTypeId == scheduleId)
                {
                    existing = ps;
                    if (ps.MaterialId == materialId) break;
                }
            }
        }

        if (existing is not null)
        {
            sizesAdded = EnsureRequiredSizesOnSegment(existing);
            return existing;
        }

        var mepSizes = BuildStandardMepSizes();
        try
        {
            var seg = PipeSegment.Create(doc, materialId, scheduleId, mepSizes);
            created = true;
            sizesAdded = mepSizes.Count;
            return seg;
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "PipeSegment.Create не удался для '" + DefaultScheduleName + "': " + ex.Message +
                " [Action: проверьте наличие материалов и сортаментов труб в проекте]");
            return null;
        }
    }

    private static int EnsureRequiredSizesOnSegment(PipeSegment segment)
    {
        var added = 0;
        var existingSizes = segment.GetSizes();
        var std = BuildStandardMepSizes();
        for (var i = 0; i < std.Count; i++)
        {
            var target = std[i];
            if (existingSizes.Any(s => System.Math.Abs(s.NominalDiameter - target.NominalDiameter) <= SizeToleranceFt))
                continue;
            try
            {
                segment.AddSize(target);
                added++;
            }
            catch (Exception ex)
            {
                SmartConLogger.Debug("PipeSegment.AddSize skip: " + ex.Message);
            }
        }
        return added;
    }

    private static List<MEPSize> BuildStandardMepSizes()
    {
        var list = new List<MEPSize>(StandardSizesMm.Length);
        for (var i = 0; i < StandardSizesMm.Length; i++)
        {
            var (nom, inner, outer) = StandardSizesMm[i];
            list.Add(new MEPSize(
                FloorHeatingRevitPlanBuilder.MmToFeet(nom),
                FloorHeatingRevitPlanBuilder.MmToFeet(inner),
                FloorHeatingRevitPlanBuilder.MmToFeet(outer),
                usedInSizeLists: true,
                usedInSizing: true));
        }
        return list;
    }

    private static ElementId? EnsurePipeScheduleType(Document doc, string scheduleName)
    {
        var existingId = PipeScheduleType.GetPipeScheduleId(doc, scheduleName);
        if (existingId != ElementId.InvalidElementId)
            return existingId;

        using (var col = new FilteredElementCollector(doc).OfClass(typeof(PipeScheduleType)))
        {
            foreach (var elem in col)
            {
                if (elem is PipeScheduleType pst && string.Equals(pst.Name, scheduleName, StringComparison.OrdinalIgnoreCase))
                    return pst.Id;
            }
        }

        try
        {
            // Важно (Trap 8): PipeScheduleType наследует ElementType — передаётся .Id, НЕ .GetTypeId().
            return PipeScheduleType.Create(doc, scheduleName).Id;
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn("PipeScheduleType.Create '" + scheduleName + "' failed: " + ex.Message + " [Action: проверьте имя сортамента]");
            return null;
        }
    }

    private static ElementId? EnsureMaterial(Document doc, string materialName)
    {
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(Material)))
        {
            foreach (var elem in col)
            {
                if (elem is Material mat && string.Equals(mat.Name, materialName, StringComparison.OrdinalIgnoreCase))
                    return mat.Id;
            }
        }

        try
        {
            return Material.Create(doc, materialName);
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn("Material.Create '" + materialName + "' failed: " + ex.Message + " [Action: используется первый материал документа]");
            using var col = new FilteredElementCollector(doc).OfClass(typeof(Material));
            return col.FirstElementId() is var id && id != ElementId.InvalidElementId ? id : null;
        }
    }

    private static void SetSingleRuleAtTop(
        RoutingPreferenceManager rpm,
        RoutingPreferenceRuleGroupType group,
        ElementId partId,
        string description)
    {
        var count = rpm.GetNumberOfRules(group);
        if (count == 1)
        {
            var top = rpm.GetRule(group, 0);
            if (top.MEPPartId == partId && IsRuleAllSizes(top))
                return;
        }

        // Сначала вставляем новое правило на позицию 0 (для Segments Revit запрещает удалять последнее правило).
        var rule = new RoutingPreferenceRule(partId, description);
        rule.AddCriterion(PrimarySizeCriterion.All());
        rpm.AddRule(group, rule, 0);

        // Затем удаляем все остальные правила ниже позиции 0 (с конца к началу).
        var newCount = rpm.GetNumberOfRules(group);
        for (var i = newCount - 1; i >= 1; i--)
            rpm.RemoveRule(group, i);
    }

    private static bool IsRuleAllSizes(RoutingPreferenceRule rule)
    {
        if (rule.NumberOfCriteria == 0) return false;
        for (var i = 0; i < rule.NumberOfCriteria; i++)
        {
            if (rule.GetCriterion(i) is PrimarySizeCriterion psc &&
                psc.MinimumSize <= 1e-6 &&
                psc.MaximumSize >= 1e6)
            {
                return true;
            }
        }
        return false;
    }

    private static PipeType? FindPipeTypeByName(Document doc, string name)
    {
        using var col = new FilteredElementCollector(doc).OfClass(typeof(PipeType));
        foreach (var elem in col)
        {
            if (elem is PipeType pt && string.Equals(pt.Name, name, StringComparison.OrdinalIgnoreCase))
                return pt;
        }
        return null;
    }

    private static PipeType? FindAnyPipeType(Document doc)
    {
        using var col = new FilteredElementCollector(doc).OfClass(typeof(PipeType));
        return col.FirstElement() as PipeType;
    }
}
