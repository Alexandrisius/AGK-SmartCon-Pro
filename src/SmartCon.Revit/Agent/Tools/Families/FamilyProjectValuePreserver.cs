using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Revit.Agent.Jobs.Actions;

namespace SmartCon.Revit.Agent.Tools.Families;

/// <summary>
/// Универсальная защита существующих проектных значений параметров при добавлении общих параметров
/// внутрь документа семейства (<c>.rfa</c>) и последующей перезагрузке <c>LoadFamily</c>.
/// Когда параметр переходит из проектной привязки в параметр семейства, Revit сбрасывает
/// ранее заполненные типовые и экземплярные значения проекта в пустой дефолт нового параметра.
/// Данный помощник снимает снимок непустых значений ДО перезагрузки, предупреждает о перезаписи
/// формулами и автоматически восстанавливает сброшенные значения без формул ПОСЛЕ <c>LoadFamily</c>.
/// </summary>
internal static class FamilyProjectValuePreserver
{
    /// <summary>Описание добавляемого параметра семейства для инспекции проектных значений.</summary>
    internal sealed class PreservedParamSpec
    {
        /// <summary>Имя добавляемого параметра.</summary>
        public required string Name { get; init; }

        /// <summary>GUID общего параметра (если известен).</summary>
        public Guid? SharedGuid { get; init; }

        /// <summary>Признак параметра экземпляра (<c>true</c>) или типа (<c>false</c>).</summary>
        public bool IsInstance { get; init; }

        /// <summary>
        /// <c>true</c>, если параметр создаётся с формулой или сразу перезаписывается из источника:
        /// старые проектные значения нельзя восстановить поверх формулы, поэтому выдаётся предупреждение.
        /// </summary>
        public bool OverwritesWithFormulaOrMap { get; init; }
    }

    /// <summary>Сохранённое непустое значение одного параметра на конкретном типе или экземпляре проекта.</summary>
    internal sealed class CapturedValue
    {
        public required string ElementUniqueId { get; init; }

        public string? TypeName { get; init; }

        public required string ParamName { get; init; }

        public Guid? SharedGuid { get; init; }

        public bool IsInstance { get; init; }

        public StorageType StorageType { get; init; }

        public string? StringValue { get; init; }

        public double DoubleValue { get; init; }

        public int IntegerValue { get; init; }

        public long ElementIdValue { get; init; }
    }

    /// <summary>Снимок проектных значений до перезагрузки семейства и сопутствующие предупреждения.</summary>
    internal sealed class ProjectValueSnapshot
    {
        /// <summary>Непустые значения параметров без формулы, подлежащие авто-восстановлению после LoadFamily.</summary>
        public List<CapturedValue> ToRestore { get; } = new();

        /// <summary>Предупреждения для этапа Preview (и об авто-восстановлении, и о перезаписи формулами).</summary>
        public List<string> PreviewWarnings { get; } = new();

        /// <summary>Предупреждения для этапа Apply с привязкой к имени параметра (чтобы отфильтровать параметры с отклонённой формулой).</summary>
        public List<(string ParamName, string Warning)> OverwriteWarningsByParam { get; } = new();

        /// <summary>Предупреждения для этапа Apply (о существующих проектных значениях, перезаписанных формулой/маппингом).</summary>
        public IEnumerable<string> OverwriteWarnings => OverwriteWarningsByParam.Select(item => item.Warning);
    }

    /// <summary>
    /// Снимает read-only снимок непустых проектных значений для всех указанных добавляемых параметров
    /// на типах и размещённых экземплярах семейства <paramref name="family"/>.
    /// </summary>
    public static ProjectValueSnapshot Capture(
        Document projectDoc,
        RevitFamily family,
        IReadOnlyList<PreservedParamSpec> specs)
    {
        var snapshot = new ProjectValueSnapshot();
        if (specs.Count == 0)
            return snapshot;

        var symbolIds = family.GetFamilySymbolIds();
        if (symbolIds is null || symbolIds.Count == 0)
            return snapshot;

        var symbols = new List<FamilySymbol>(symbolIds.Count);
        var symbolIdValues = new HashSet<long>();
        foreach (var id in symbolIds)
        {
            if (projectDoc.GetElement(id) is FamilySymbol symbol)
            {
                symbols.Add(symbol);
                symbolIdValues.Add(id.GetValue());
            }
        }

        if (symbols.Count == 0)
            return snapshot;

        List<FamilyInstance>? instances = null;
        if (specs.Any(s => s.IsInstance))
        {
            instances = new FilteredElementCollector(projectDoc)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Where(inst => inst.Symbol is not null && symbolIdValues.Contains(inst.Symbol.Id.GetValue()))
                .ToList();
        }

        foreach (var spec in specs)
        {
            var foundCount = 0;
            string? sampleDisplay = null;

            if (!spec.IsInstance)
            {
                foreach (var symbol in symbols)
                {
                    var param = ResolveParameter(symbol, spec.SharedGuid, spec.Name);
                    if (param is null || !TryCaptureNonEmpty(symbol, symbol.Name, param, spec, out var captured, out var display))
                        continue;

                    foundCount++;
                    sampleDisplay ??= display;
                    if (!spec.OverwritesWithFormulaOrMap)
                        snapshot.ToRestore.Add(captured!);
                }
            }
            else if (instances is { Count: > 0 })
            {
                foreach (var instance in instances)
                {
                    var param = ResolveParameter(instance, spec.SharedGuid, spec.Name);
                    if (param is null || !TryCaptureNonEmpty(instance, instance.Symbol?.Name, param, spec, out var captured, out var display))
                        continue;

                    foundCount++;
                    sampleDisplay ??= display;
                    if (!spec.OverwritesWithFormulaOrMap)
                        snapshot.ToRestore.Add(captured!);
                }
            }

            if (foundCount == 0)
                continue;

            var scopeWord = spec.IsInstance ? "instance(s)" : "type(s)";
            var samplePart = string.IsNullOrEmpty(sampleDisplay) ? string.Empty : " (e.g. \"" + sampleDisplay + "\")";

            if (spec.OverwritesWithFormulaOrMap)
            {
                var warn =
                    "parameter '" + spec.Name + "': already has non-empty project value(s) on " +
                    foundCount + " " + scopeWord + samplePart +
                    "; creating it with a formula/mapped value in the family will overwrite them.";
                snapshot.PreviewWarnings.Add(warn);
                snapshot.OverwriteWarningsByParam.Add((spec.Name, warn));
            }
            else
            {
                snapshot.PreviewWarnings.Add(
                    "parameter '" + spec.Name + "': has existing non-empty project value(s) on " +
                    foundCount + " " + scopeWord + samplePart +
                    "; SmartCon will snapshot and auto-restore them after family reload.");
            }
        }

        if (snapshot.ToRestore.Count > 0 || snapshot.OverwriteWarningsByParam.Count > 0)
        {
            SmartConLogger.Debug(
                "FamilyProjectValuePreserver.Capture: family='" + family.Name +
                "', toRestore=" + snapshot.ToRestore.Count +
                ", overwriteWarnings=" + snapshot.OverwriteWarningsByParam.Count);
        }

        return snapshot;
    }

    /// <summary>
    /// Восстанавливает сохранённые непустые проектные значения после успешной перезагрузки семейства
    /// в отдельной короткой транзакции проекта через <see cref="ITransactionService"/> (I-03 / I-07),
    /// если Revit сбросил их в пустой дефолт.
    /// </summary>
    public static int RestoreAfterLoadBack(
        Document projectDoc,
        ITransactionService? transactions,
        string familyName,
        ProjectValueSnapshot snapshot,
        List<string> warnings)
    {
        if (snapshot.ToRestore.Count == 0)
            return 0;

        if (transactions is null)
        {
            SmartConLogger.Warn(
                "FamilyProjectValuePreserver.RestoreAfterLoadBack: ITransactionService is unavailable for family '" +
                familyName + "' (captured=" + snapshot.ToRestore.Count +
                ") [Action: verify parameter values on placed types/instances]");
            warnings.Add(
                "Could not auto-restore existing project parameter values after family reload because " +
                "ITransactionService is unavailable in this host. [Action: verify parameter values on placed types/instances]");
            return 0;
        }

        Dictionary<string, FamilySymbol>? symbolsByTypeName = null;
        var restoredByParam = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var readOnlyByParam = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var restoredTotal = 0;

        try
        {
            using var scope = transactions.BeginTransaction(projectDoc, "SmartCon: restore project parameter values");

            foreach (var entry in snapshot.ToRestore)
            {
                Element? target = projectDoc.GetElement(entry.ElementUniqueId);
                if (target is null && !entry.IsInstance && !string.IsNullOrEmpty(entry.TypeName))
                {
                    symbolsByTypeName ??= LoadFamilySymbolsByName(projectDoc, familyName);
                    if (symbolsByTypeName.TryGetValue(entry.TypeName!, out var fallbackSymbol))
                        target = fallbackSymbol;
                }

                if (target is null)
                    continue;

                var param = ResolveParameter(target, entry.SharedGuid, entry.ParamName);
                if (param is null)
                    continue;

                // Если значение не сбросилось при LoadFamily — не трогаем его.
                if (HasNonEmptyValue(param))
                    continue;

                if (param.IsReadOnly)
                {
                    Increment(readOnlyByParam, entry.ParamName);
                    continue;
                }

                if (TryWriteCapturedValue(param, entry))
                {
                    restoredTotal++;
                    Increment(restoredByParam, entry.ParamName);
                }
            }

            if (restoredTotal > 0)
            {
                var commitStatus = scope.Commit();
                if (commitStatus != TransactionStatus.Committed)
                {
                    SmartConLogger.Warn(
                        "FamilyProjectValuePreserver.RestoreAfterLoadBack: Revit rolled back restore transaction for family '" +
                        familyName + "' (status=" + commitStatus + ", attempted=" + restoredTotal +
                        ") [Action: verify parameter values on placed types/instances]");
                    warnings.Add(
                        "Revit rolled back the project parameter restore transaction after family reload (status " +
                        commitStatus + "). [Action: verify parameter values on placed types/instances]");
                    return 0;
                }
            }
            else
            {
                scope.RollBack();
            }
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "FamilyProjectValuePreserver.RestoreAfterLoadBack: failed for family '" + familyName +
                "' (" + ex.GetType().Name + ": " + ex.Message +
                ") [Action: verify parameter values on placed types/instances]");
            warnings.Add(
                "Could not auto-restore existing project parameter values after family reload (" +
                ex.GetType().Name + ": " + ex.Message +
                "). [Action: verify parameter values on placed types/instances]");
            return 0;
        }

        SmartConLogger.Debug(
            "FamilyProjectValuePreserver.RestoreAfterLoadBack: family='" + familyName +
            "', captured=" + snapshot.ToRestore.Count +
            ", restored=" + restoredTotal +
            ", readOnly=" + readOnlyByParam.Values.Sum());

        if (restoredTotal > 0)
        {
            warnings.Add(
                "Auto-restored " + restoredTotal + " existing project value(s) preserved across family reload (" +
                string.Join(", ", restoredByParam.Select(p => p.Key + " ×" + p.Value)) + ").");
        }

        if (readOnlyByParam.Count > 0)
        {
            warnings.Add(
                "Could not restore project value(s) on read-only element(s) (e.g. nested shared family): " +
                string.Join(", ", readOnlyByParam.Select(p => p.Key + " ×" + p.Value)) +
                ". [Action: set those values inside the nested .rfa with set_family_parameter_values]");
        }

        return restoredTotal;
    }

    /// <summary>
    /// Предупреждает, что общий параметр с данным GUID уже привязан как параметр проекта,
    /// поэтому группа в палитре свойств определяется проектной привязкой, а не семейством.
    /// </summary>
    public static void WarnProjectBoundGroups(
        Document projectDoc,
        IReadOnlyList<AddFamilyParameterRequest> parameters,
        List<string> warnings)
    {
        HashSet<string>? boundGuids = null;
        foreach (var request in parameters)
        {
            if (!request.IsShared || string.IsNullOrWhiteSpace(request.Name))
                continue;

            boundGuids ??= LoadProjectBoundGuids(projectDoc);
            var definition = FindSharedDefinition(projectDoc, request.Name!.Trim());
            if (definition is null || definition.GUID == Guid.Empty
                || !boundGuids.Contains(definition.GUID.ToString("D")))
            {
                continue;
            }

            warnings.Add(
                "parameter '" + request.Name + "': this shared GUID is ALSO bound as a PROJECT " +
                "parameter, so the properties palette (its group among the rest) follows the " +
                "PROJECT binding — the requested family-side group shows only inside the Family " +
                "Editor. [Action: list_project_parameters to inspect the binding]");
        }
    }

    /// <summary>
    /// Находит определение общего параметра по имени в текущем активном файле общих параметров (ФОП)
    /// без изменения самого файла ФОП.
    /// </summary>
    public static ExternalDefinition? FindSharedDefinition(Document projectDoc, string name)
    {
        try
        {
            var file = projectDoc.Application.OpenSharedParameterFile();
            if (file is null)
                return null;

            foreach (DefinitionGroup candidate in file.Groups)
            {
                foreach (Definition definition in candidate.Definitions)
                {
                    if (definition is ExternalDefinition external
                        && string.Equals(external.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return external;
                    }
                }
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Собирает GUID всех общих параметров, привязанных на уровне проекта.</summary>
    private static HashSet<string> LoadProjectBoundGuids(Document projectDoc)
    {
        var guids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var iterator = projectDoc.ParameterBindings.ForwardIterator();
            while (iterator.MoveNext())
            {
                if (iterator.Key is ExternalDefinition external && external.GUID != Guid.Empty)
                    guids.Add(external.GUID.ToString("D"));
            }
        }
        catch (Exception)
        {
            // При ошибке чтения ParameterBindings просто не добавляем предупреждений.
        }

        return guids;
    }

    /// <summary>
    /// Находит параметр элемента строго по GUID общего параметра, если GUID задан
    /// (чтобы не подхватить чужой одноимённый параметр с другим GUID), и по имени только при отсутствии GUID.
    /// </summary>
    private static Parameter? ResolveParameter(Element element, Guid? sharedGuid, string name)
    {
        if (sharedGuid.HasValue && sharedGuid.Value != Guid.Empty)
            return element.get_Parameter(sharedGuid.Value);

        return element.LookupParameter(name);
    }

    /// <summary>
    /// Проверяет, содержит ли параметр значимое (непустое) значение.
    /// Ограничение: для <see cref="StorageType.Integer"/> явный ноль (например, <c>No</c> у параметра <c>YesNo</c>)
    /// не отличим от целочисленного значения по умолчанию и считается пустым.
    /// </summary>
    private static bool HasNonEmptyValue(Parameter parameter)
    {
        if (!parameter.HasValue)
            return false;

        return parameter.StorageType switch
        {
            StorageType.String => !string.IsNullOrWhiteSpace(parameter.AsString()),
            StorageType.Double => Math.Abs(parameter.AsDouble()) > 1e-12,
            StorageType.Integer => parameter.AsInteger() != 0,
            StorageType.ElementId => parameter.AsElementId().GetValue() >= 0,
            _ => false
        };
    }

    /// <summary>Извлекает снимок непустого значения параметра и короткую строку-образец для предупреждения.</summary>
    private static bool TryCaptureNonEmpty(
        Element element,
        string? typeName,
        Parameter parameter,
        PreservedParamSpec spec,
        out CapturedValue? captured,
        out string? sampleDisplay)
    {
        captured = null;
        sampleDisplay = null;
        if (!HasNonEmptyValue(parameter))
            return false;

        string? strVal = null;
        var dblVal = 0.0;
        var intVal = 0;
        var idVal = -1L;

        switch (parameter.StorageType)
        {
            case StorageType.String:
                strVal = parameter.AsString();
                sampleDisplay = TruncateSample(strVal);
                break;
            case StorageType.Double:
                dblVal = parameter.AsDouble();
                sampleDisplay = TruncateSample(parameter.AsValueString() ?? dblVal.ToString("G", System.Globalization.CultureInfo.InvariantCulture));
                break;
            case StorageType.Integer:
                intVal = parameter.AsInteger();
                sampleDisplay = TruncateSample(parameter.AsValueString() ?? intVal.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case StorageType.ElementId:
                idVal = parameter.AsElementId().GetValue();
                sampleDisplay = TruncateSample(parameter.AsValueString() ?? "#" + idVal);
                break;
            default:
                return false;
        }

        captured = new CapturedValue
        {
            ElementUniqueId = element.UniqueId,
            TypeName = typeName,
            ParamName = spec.Name,
            SharedGuid = spec.SharedGuid,
            IsInstance = spec.IsInstance,
            StorageType = parameter.StorageType,
            StringValue = strVal,
            DoubleValue = dblVal,
            IntegerValue = intVal,
            ElementIdValue = idVal
        };
        return true;
    }

    /// <summary>Записывает ранее сохранённое значение обратно в параметр элемента после LoadFamily.</summary>
    private static bool TryWriteCapturedValue(Parameter parameter, CapturedValue entry)
    {
        if (parameter.StorageType != entry.StorageType)
            return false;

        return entry.StorageType switch
        {
            StorageType.String => parameter.Set(entry.StringValue ?? string.Empty),
            StorageType.Double => parameter.Set(entry.DoubleValue),
            StorageType.Integer => parameter.Set(entry.IntegerValue),
            StorageType.ElementId => parameter.Set(ElementIdCompat.Create(entry.ElementIdValue)),
            _ => false
        };
    }

    /// <summary>Загружает карту типов перезагруженного семейства по имени типа для резервного поиска.</summary>
    private static Dictionary<string, FamilySymbol> LoadFamilySymbolsByName(
        Document projectDoc,
        string familyName)
    {
        var map = new Dictionary<string, FamilySymbol>(StringComparer.OrdinalIgnoreCase);
        var family = new FilteredElementCollector(projectDoc)
            .OfClass(typeof(RevitFamily))
            .Cast<RevitFamily>()
            .FirstOrDefault(f => string.Equals(f.Name, familyName, StringComparison.OrdinalIgnoreCase));
        if (family is null)
            return map;

        foreach (var id in family.GetFamilySymbolIds())
        {
            if (projectDoc.GetElement(id) is FamilySymbol symbol && !map.ContainsKey(symbol.Name))
                map[symbol.Name] = symbol;
        }

        return map;
    }

    /// <summary>Усекает строковый образец значения до 60 символов для компактного предупреждения.</summary>
    private static string? TruncateSample(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value!.Trim();
        return trimmed.Length <= 60 ? trimmed : trimmed.Substring(0, 59) + "…";
    }

    /// <summary>Увеличивает счётчик обработанных значений по имени параметра на единицу.</summary>
    private static void Increment(Dictionary<string, int> counts, string key)
    {
        counts.TryGetValue(key, out var current);
        counts[key] = current + 1;
    }
}
