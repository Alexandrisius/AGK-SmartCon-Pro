using System.IO;
using System.Reflection;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Реализация провайдера встроенных семейств тёплого пола (PEX-отвод и омега-калач).
/// Извлекает <c>.rfa</c> из <c>EmbeddedResource</c> во временный файл, загружает в проект
/// с безопасным <see cref="IFamilyLoadOptions"/> и гарантированно удаляет временный файл.
/// </summary>
public sealed class RevitFloorHeatingFamilyProvider : IFloorHeatingFamilyProvider
{
    private readonly ITransactionService _transactionService;

    /// <summary>Создаёт провайдер встроенных семейств с использованием общего сервиса транзакций.</summary>
    public RevitFloorHeatingFamilyProvider(ITransactionService transactionService)
    {
        _transactionService = transactionService ?? throw new ArgumentNullException(nameof(transactionService));
    }

    /// <inheritdoc />
    public ElementId? EnsureFamilyLoadedFromResource(
        Document doc,
        string familyName,
        Assembly resourceAssembly,
        string manifestResourceName)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (string.IsNullOrWhiteSpace(familyName)) throw new ArgumentException("Имя семейства пусто.", nameof(familyName));
        if (resourceAssembly is null) throw new ArgumentNullException(nameof(resourceAssembly));
        if (string.IsNullOrWhiteSpace(manifestResourceName)) throw new ArgumentException("Имя ресурса пусто.", nameof(manifestResourceName));

        using var _scope = SmartConLogger.BeginScope("FloorHeatingFamily", ("Family", familyName));

        // Сначала проверяем, не загружено ли уже семейство с таким именем в проект.
        var existing = FindFamilyByName(doc, familyName);
        if (existing is not null)
        {
            SmartConLogger.Debug("Семейство уже загружено в проект: " + familyName);
            return existing;
        }

        using var stream = resourceAssembly.GetManifestResourceStream(manifestResourceName);
        if (stream is null)
        {
            SmartConLogger.Warn(
                "Встроенный ресурс семейства не найден: " + manifestResourceName +
                " [Action: проверьте EmbeddedResource в .csproj или загрузите семейство вручную]");
            return null;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "SmartCon", "FloorHeating", Guid.NewGuid().ToString("N"));
        var safeFileName = SanitizeFileName(familyName) + ".rfa";
        var tempRfaPath = Path.Combine(tempDir, safeFileName);

        try
        {
            Directory.CreateDirectory(tempDir);
            using (var fileStream = new FileStream(tempRfaPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.CopyTo(fileStream);
            }

            return LoadFamilyFromFile(doc, tempRfaPath);
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "Не удалось извлечь встроенное семейство " + familyName + ": " + ex.GetType().Name + ": " + ex.Message +
                " [Action: проверьте права записи в %TEMP% и наличие ресурса]");
            return null;
        }
        finally
        {
            TryDeleteTempDirectory(tempDir);
        }
    }

    /// <inheritdoc />
    public ElementId? LoadFamilyFromFile(Document doc, string rfaFilePath)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (string.IsNullOrWhiteSpace(rfaFilePath) || !File.Exists(rfaFilePath))
        {
            SmartConLogger.Warn(
                "Файл семейства не найден: " + Path.GetFileName(rfaFilePath ?? string.Empty) +
                " [Action: укажите существующий путь к .rfa]");
            return null;
        }

        ElementId? loadedId = null;
        var loadOptions = new SilentOverwriteFamilyLoadOptions();

        var committed = _transactionService.RunInTransaction(doc, "SmartCon: загрузка семейства ТП", d =>
        {
            if (d.LoadFamily(rfaFilePath, loadOptions, out var family) && family is not null)
            {
                loadedId = family.Id;
            }
        });

        if (!committed || loadedId is null)
        {
            SmartConLogger.Warn(
                "Загрузка семейства завершилась без результата: " + Path.GetFileName(rfaFilePath) +
                " [Action: убедитесь, что версия .rfa не новее текущей версии Revit]");
            return null;
        }

        SmartConLogger.Info("Загружено семейство ТП: " + Path.GetFileName(rfaFilePath));
        return loadedId;
    }

    /// <inheritdoc />
    public bool TryAssignElbowRoutingRule(
        Document doc,
        ElementId pipeTypeId,
        ElementId elbowSymbolId,
        string ruleDescription = "SmartCon PEX Bend")
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (pipeTypeId is null || pipeTypeId == ElementId.InvalidElementId) return false;
        if (elbowSymbolId is null || elbowSymbolId == ElementId.InvalidElementId) return false;

        var assigned = false;
        var committed = _transactionService.RunInTransaction(doc, "SmartCon: назначение отвода ТП", d =>
        {
            if (d.GetElement(pipeTypeId) is not PipeType pipeType)
                return;
            if (d.GetElement(elbowSymbolId) is not FamilySymbol elbowSymbol)
                return;

            if (!elbowSymbol.IsActive)
            {
                elbowSymbol.Activate();
                d.Regenerate();
            }

            var rpm = pipeType.RoutingPreferenceManager;
            // Проверяем наличие правила: если оно уже на позиции 0 — выходим, если ниже — поднимаем на первую позицию.
            var count = rpm.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows);
            for (var i = 0; i < count; i++)
            {
                var existing = rpm.GetRule(RoutingPreferenceRuleGroupType.Elbows, i);
                if (existing.MEPPartId == elbowSymbolId)
                {
                    if (i == 0)
                    {
                        assigned = true;
                        return;
                    }

                    rpm.RemoveRule(RoutingPreferenceRuleGroupType.Elbows, i);
                    break;
                }
            }

            var rule = new RoutingPreferenceRule(elbowSymbolId, ruleDescription);
            rule.AddCriterion(PrimarySizeCriterion.All());
            rpm.AddRule(RoutingPreferenceRuleGroupType.Elbows, rule, 0);
            assigned = true;
        });

        if (!committed || !assigned)
        {
            SmartConLogger.Warn(
                "Не удалось назначить правило отвода на PipeType: rule='" + ruleDescription +
                "' committed=" + committed + " assigned=" + assigned +
                " [Action: проверьте, что PipeType и FamilySymbol отвода существуют в текущем документе]");
        }

        return committed && assigned;
    }

    /// <inheritdoc />
    public ElementId? FindFittingSymbolId(
        Document doc,
        string familyName,
        int? preferredNominalMm = null)
    {
        if (doc is null || string.IsNullOrWhiteSpace(familyName))
            return null;

        ElementId? fallback = null;
        var token = preferredNominalMm?.ToString(System.Globalization.CultureInfo.InvariantCulture);

        using var collector = new FilteredElementCollector(doc)
            .OfCategory(BuiltInCategory.OST_PipeFitting)
            .OfClass(typeof(FamilySymbol));
        foreach (var elem in collector)
        {
            if (elem is not FamilySymbol symbol) continue;
            if (!string.Equals(symbol.FamilyName, familyName, StringComparison.OrdinalIgnoreCase))
                continue;

            fallback ??= symbol.Id;
            if (token is not null && symbol.Name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                return symbol.Id;
        }
        return fallback;
    }

    private static ElementId? FindFamilyByName(Document doc, string familyName)
    {
        using var collector = new FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Family));
        foreach (var element in collector)
        {
            if (string.Equals(element.Name, familyName, StringComparison.OrdinalIgnoreCase))
                return element.Id;
        }
        return null;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
                chars[i] = '_';
        }
        return new string(chars);
    }

    private static void TryDeleteTempDirectory(string tempDir)
    {
        try
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("Не удалось удалить временный каталог семейства: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// Неинтерактивные параметры загрузки семейства (без всплывающих окон, при конфликте сохраняем существующее).
    /// </summary>
    private sealed class SilentOverwriteFamilyLoadOptions : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = false;
            return true;
        }

        public bool OnSharedFamilyFound(
            Autodesk.Revit.DB.Family sharedFamily,
            bool familyInUse,
            out FamilySource source,
            out bool overwriteParameterValues)
        {
            source = FamilySource.Project;
            overwriteParameterValues = false;
            return true;
        }
    }
}
