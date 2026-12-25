using System.Reflection;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Реестр встроенных <c>.rfa</c>-семейств тёплого пола (<c>EmbeddedResource</c> внутри <c>SmartCon.Revit.dll</c>).
/// Позволяет плагину работать полностью автономно в проектах без заранее загруженных ADSK-семейств.
/// </summary>
public static class FloorHeatingEmbeddedFamilies
{
    /// <summary>Имя семейства PEX-отвода (BIM2B/ADSK «Поворот без фиксатора»).</summary>
    public const string ElbowFamilyName = "ADSK_Пресс-фитинг ПЭ_Поворот без фиксатора";

    /// <summary>Имя семейства U-калача (межосевое расстояние задаётся параметром экземпляра <c>B</c>).</summary>
    public const string UTurnFamilyName = "ADSK_Пресс-фитинг ПЭ_Калач";

    /// <summary>Имя мини-семейства расхода и паспорта контура тёплого пола (категория <c>OST_MechanicalEquipment</c>).</summary>
    public const string MarkerFamilyName = "AGK_Тёплый пол";

    /// <summary>Логическое имя ресурса PEX-отвода в сборке <c>SmartCon.Revit</c>.</summary>
    public const string ElbowResourceName = "SmartCon.FloorHeating.adsk_pex_elbow.rfa";

    /// <summary>Логическое имя ресурса U-калача в сборке <c>SmartCon.Revit</c>.</summary>
    public const string UTurnResourceName = "SmartCon.FloorHeating.adsk_pex_uturn.rfa";

    /// <summary>Логическое имя ресурса маркера расхода/паспорта контура в сборке <c>SmartCon.Revit</c>.</summary>
    public const string MarkerResourceName = "SmartCon.FloorHeating.agk_floor_heating_marker.rfa";

    /// <summary>
    /// Результат гарантированной загрузки встроенных семейств тёплого пола в документ Revit.
    /// </summary>
    public sealed record LoadSummary(
        ElementId? ElbowFamilyId,
        ElementId? UTurnFamilyId,
        bool ElbowRuleAssigned,
        ElementId? MarkerFamilyId = null);

    /// <summary>
    /// Проверяет наличие всех встроенных семейств ТП (отвод + калач ADSK и маркер расхода AGK) в документе
    /// и при отсутствии догружает их из ресурсов сборки <c>SmartCon.Revit</c>.
    /// </summary>
    /// <param name="doc">Активный документ Revit.</param>
    /// <param name="provider">Провайдер загрузки семейств через <see cref="ITransactionService"/>.</param>
    /// <param name="preferredPipeTypeName">
    /// Опциональное имя целевого <see cref="PipeType"/> для проверки/назначения правила отвода
    /// (назначается только если у этого типа ещё нет ни одного правила отвода или это совпадающий тип).
    /// </param>
    public static LoadSummary EnsureAllLoaded(
        Document doc,
        IFloorHeatingFamilyProvider provider,
        string? preferredPipeTypeName = null)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (provider is null) throw new ArgumentNullException(nameof(provider));

        var asm = typeof(FloorHeatingEmbeddedFamilies).Assembly;
        var elbowId = provider.EnsureFamilyLoadedFromResource(doc, ElbowFamilyName, asm, ElbowResourceName);
        var uTurnId = provider.EnsureFamilyLoadedFromResource(doc, UTurnFamilyName, asm, UTurnResourceName);
        var markerId = provider.EnsureFamilyLoadedFromResource(doc, MarkerFamilyName, asm, MarkerResourceName);

        var elbowRuleAssigned = TryEnsureElbowRule(doc, provider, preferredPipeTypeName);
        return new LoadSummary(elbowId, uTurnId, elbowRuleAssigned, markerId);
    }

    /// <summary>
    /// Возвращает сборку, содержащую встроенные <c>.rfa</c>-ресурсы тёплого пола.
    /// </summary>
    public static Assembly ResourceAssembly => typeof(FloorHeatingEmbeddedFamilies).Assembly;

    private static bool TryEnsureElbowRule(
        Document doc,
        IFloorHeatingFamilyProvider provider,
        string? preferredPipeTypeName)
    {
        if (string.IsNullOrWhiteSpace(preferredPipeTypeName))
        {
            SmartConLogger.Debug("TryEnsureElbowRule skipped: preferredPipeTypeName не задан (будет использован SmartCon_ТП_PEX).");
            return false;
        }

        PipeType? targetPipeType = null;
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(PipeType)))
        {
            foreach (var elem in col)
            {
                if (elem is PipeType pt && string.Equals(pt.Name, preferredPipeTypeName, StringComparison.OrdinalIgnoreCase))
                {
                    targetPipeType = pt;
                    break;
                }
            }
        }

        if (targetPipeType is null)
        {
            SmartConLogger.Info(
                "TryEnsureElbowRule: PipeType '" + preferredPipeTypeName +
                "' не найден в документе — настройка отвода будет выполнена через '" +
                FloorHeatingPipeTypeManager.DefaultPipeTypeName + "'.");
            return false;
        }

        var rpm = targetPipeType.RoutingPreferenceManager;
        var existingRuleCount = rpm.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows);
        var isManaged = string.Equals(targetPipeType.Name, FloorHeatingPipeTypeManager.DefaultPipeTypeName, StringComparison.OrdinalIgnoreCase);

        // Для пользовательских типов труб не перезаписываем существующие правила отводов, но явно логируем диагностику.
        if (!isManaged && existingRuleCount > 0)
        {
            var topElem = doc.GetElement(rpm.GetRule(RoutingPreferenceRuleGroupType.Elbows, 0).MEPPartId);
            var topName = topElem is FamilySymbol fs ? fs.FamilyName : (topElem?.Name ?? "null");
            if (!string.Equals(topName, ElbowFamilyName, StringComparison.OrdinalIgnoreCase))
            {
                SmartConLogger.Warn(
                    "PipeType '" + targetPipeType.Name + "' уже содержит другой отвод ('" + topName +
                    "') — пользовательское правило не перезаписано [Action: выберите «Авто (SmartCon_ТП_PEX)» на вкладке «Трубы и системы»]");
            }
            else
            {
                SmartConLogger.Debug("TryEnsureElbowRule: у PipeType '" + targetPipeType.Name + "' уже настроен встроенный отвод.");
            }
            return false;
        }

        var elbowSymbolId = provider.FindFittingSymbolId(doc, ElbowFamilyName);
        if (elbowSymbolId is null)
        {
            SmartConLogger.Warn(
                "Не найден типоразмер встроенного отвода '" + ElbowFamilyName + "' для назначения на '" +
                targetPipeType.Name + "' [Action: проверьте EmbeddedResource adsk_pex_elbow.rfa]");
            return false;
        }

        return provider.TryAssignElbowRoutingRule(doc, targetPipeType.Id, elbowSymbolId, "SmartCon ADSK PEX Bend");
    }
}
