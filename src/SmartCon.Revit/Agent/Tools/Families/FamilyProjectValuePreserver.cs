using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Revit.Agent.Tools.Project;

namespace SmartCon.Revit.Agent.Tools.Families;

/// <summary>
/// Универсальная защита существующих проектных значений параметров при добавлении общих параметров
/// внутрь документа семейства (<c>.rfa</c>) и последующей перезагрузке <c>LoadFamily</c>.
/// Когда параметр переходит из проектной привязки в параметр семейства, Revit сбрасывает ранее заполненные
/// типовые и экземплярные значения проекта в пустой дефолт нового параметра — а при несовпадении области
/// видимости (<c>instance ↔ type</c>) вообще вытесняет слот противоположного scope.
/// Данный помощник снимает снимок непустых значений в ОБОИХ scope до перезагрузки, предупреждает
/// о конфликте scope и перезаписи формулами, и автоматически восстанавливает/переносит сохранённые
/// значения после <c>LoadFamily</c>.
/// </summary>
internal static partial class FamilyProjectValuePreserver
{
    /// <summary>Описание добавляемого параметра семейства для инспекции проектных значений.</summary>
    internal sealed class PreservedParamSpec
    {
        /// <summary>Имя добавляемого параметра.</summary>
        public required string Name { get; init; }

        /// <summary>GUID общего параметра (если известен).</summary>
        public Guid? SharedGuid { get; init; }

        /// <summary>Признак параметра экземпляра (<c>true</c>) или типа (<c>false</c>) в семействе.</summary>
        public bool IsInstance { get; init; }

        /// <summary>
        /// <c>true</c>, если параметр создаётся с формулой, явным начальным значением или сразу перезаписывается из источника:
        /// старые проектные значения нельзя восстановить поверх формулы/маппинга, поэтому выдаётся предупреждение.
        /// </summary>
        public bool OverwritesWithFormulaOrMap { get; init; }
    }

    /// <summary>Сохранённое непустое значение одного параметра на конкретном типе или экземпляре проекта.</summary>
    internal sealed class CapturedValue
    {
        /// <summary>UniqueId целевого элемента проекта (<see cref="FamilySymbol"/> или <see cref="FamilyInstance"/>).</summary>
        public required string ElementUniqueId { get; init; }

        /// <summary>Имя типоразмера для резервного поиска <see cref="FamilySymbol"/> после <c>LoadFamily</c>.</summary>
        public string? TypeName { get; init; }

        /// <summary>Имя параметра.</summary>
        public required string ParamName { get; init; }

        /// <summary>GUID общего параметра (если задан, поиск выполняется строго по GUID).</summary>
        public Guid? SharedGuid { get; init; }

        /// <summary>Целевой scope записи после перезагрузки (<c>true</c> — экземпляр, <c>false</c> — тип).</summary>
        public bool IsInstance { get; init; }

        /// <summary>Тип хранения значения Revit.</summary>
        public StorageType StorageType { get; init; }

        /// <summary>Строковое значение (при <see cref="StorageType.String"/>).</summary>
        public string? StringValue { get; init; }

        /// <summary>Числовое значение во внутренних единицах Revit (при <see cref="StorageType.Double"/>).</summary>
        public double DoubleValue { get; init; }

        /// <summary>Целочисленное значение (при <see cref="StorageType.Integer"/>).</summary>
        public int IntegerValue { get; init; }

        /// <summary>Идентификатор элемента (при <see cref="StorageType.ElementId"/>).</summary>
        public long ElementIdValue { get; init; }
    }

    /// <summary>
    /// Зафиксированный неразрешимый конфликт при переносе <c>instance → type</c>:
    /// у одного типоразмера разные экземпляры содержат различающиеся непустые значения.
    /// </summary>
    internal sealed class HeterogeneousConflict
    {
        /// <summary>Имя параметра с конфликтом.</summary>
        public required string ParamName { get; init; }

        /// <summary>Имя типоразмера, на экземплярах которого обнаружены разные значения.</summary>
        public required string TypeName { get; init; }

        /// <summary>Количество экземпляров с непустыми значениями у этого типоразмера.</summary>
        public int InstanceCount { get; init; }

        /// <summary>Первый образец значения.</summary>
        public required string FirstSample { get; init; }

        /// <summary>Второй отличный образец значения.</summary>
        public required string SecondSample { get; init; }
    }

    /// <summary>Снимок проектных значений до перезагрузки семейства и сопутствующие предупреждения.</summary>
    internal sealed class ProjectValueSnapshot
    {
        /// <summary>Непустые значения того же scope без формулы, подлежащие авто-восстановлению после LoadFamily.</summary>
        public List<CapturedValue> ToRestore { get; } = new();

        /// <summary>
        /// Непустые значения из противоположного scope (<c>instance → type</c> при однородности по типоразмеру
        /// или <c>type → instance</c>), подлежащие автоматическому переносу после <c>LoadFamily</c>.
        /// </summary>
        public List<CapturedValue> CrossScopeToRestore { get; } = new();

        /// <summary>
        /// Неразрешимые конфликты <c>instance → type</c>, когда экземпляры одного типоразмера имеют разные значения.
        /// </summary>
        public List<HeterogeneousConflict> HeterogeneousConflicts { get; } = new();

        /// <summary>Предупреждения для этапа Preview (авто-восстановление, перезапись формулами и конфликты scope).</summary>
        public List<string> PreviewWarnings { get; } = new();

        /// <summary>Предупреждения для этапа Preview с привязкой к имени параметра (для фильтрации по фактически валидным элементам).</summary>
        public List<(string ParamName, string Warning)> PreviewWarningsByParam { get; } = new();

        /// <summary>Предупреждения для этапа Apply с привязкой к имени параметра (чтобы отфильтровать параметры с отклонённой формулой).</summary>
        public List<(string ParamName, string Warning)> OverwriteWarningsByParam { get; } = new();

        /// <summary>Предупреждения о конфликтах scope с привязкой к имени параметра (для Preview и Apply).</summary>
        public List<(string ParamName, string Warning)> ScopeConflictWarningsByParam { get; } = new();

        /// <summary>Предупреждения для этапа Apply о существующих проектных значениях, перезаписанных формулой/маппингом.</summary>
        public IEnumerable<string> OverwriteWarnings => OverwriteWarningsByParam.Select(item => item.Warning);

        /// <summary>Предупреждения о конфликтах области видимости (instance ↔ type).</summary>
        public IEnumerable<string> ScopeConflictWarnings => ScopeConflictWarningsByParam.Select(item => item.Warning);
    }

    /// <summary>
    /// Снимает read-only снимок непустых проектных значений для всех указанных добавляемых параметров
    /// в обоих scope (на типах и на размещённых экземплярах семейства <paramref name="family"/>).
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
        var symbolById = new Dictionary<long, FamilySymbol>(symbolIds.Count);
        foreach (var id in symbolIds)
        {
            if (projectDoc.GetElement(id) is FamilySymbol symbol)
            {
                symbols.Add(symbol);
                symbolById[id.GetValue()] = symbol;
            }
        }

        if (symbols.Count == 0)
            return snapshot;

        // Всегда собираем размещённые экземпляры семейства, чтобы обнаружить значения
        // как в целевом scope, так и в противоположном (конфликт instance ↔ type).
        var instances = new FilteredElementCollector(projectDoc)
            .OfClass(typeof(FamilyInstance))
            .Cast<FamilyInstance>()
            .Where(inst => inst.Symbol is not null && symbolById.ContainsKey(inst.Symbol.Id.GetValue()))
            .ToList();

        foreach (var spec in specs)
        {
            var sameScopeCapturedIds = CaptureSameScope(spec, symbols, instances, snapshot);
            CaptureCrossScope(spec, symbols, symbolById, instances, sameScopeCapturedIds, snapshot);
        }

        if (snapshot.ToRestore.Count > 0
            || snapshot.CrossScopeToRestore.Count > 0
            || snapshot.HeterogeneousConflicts.Count > 0
            || snapshot.OverwriteWarningsByParam.Count > 0)
        {
            SmartConLogger.Debug(
                "FamilyProjectValuePreserver.Capture: family='" + family.Name +
                "', toRestore=" + snapshot.ToRestore.Count +
                ", crossScopeToRestore=" + snapshot.CrossScopeToRestore.Count +
                ", heterogeneousConflicts=" + snapshot.HeterogeneousConflicts.Count +
                ", overwriteWarnings=" + snapshot.OverwriteWarningsByParam.Count);
        }

        return snapshot;
    }

    /// <summary>
    /// Восстанавливает сохранённые непустые проектные значения (того же scope и однородные cross-scope)
    /// после успешной перезагрузки семейства в отдельной короткой транзакции проекта
    /// через <see cref="ITransactionService"/> (I-03 / I-07), если Revit сбросил их в пустой дефолт.
    /// </summary>
    public static int RestoreAfterLoadBack(
        Document projectDoc,
        ITransactionService? transactions,
        string familyName,
        ProjectValueSnapshot snapshot,
        List<string> warnings)
    {
        // Сначала всегда фиксируем честное предупреждение о неразрешимых неоднородных конфликтах instance → type.
        ReportHeterogeneousConflicts(snapshot.HeterogeneousConflicts, warnings);

        var totalPending = snapshot.ToRestore.Count + snapshot.CrossScopeToRestore.Count;
        if (totalPending == 0)
            return 0;

        if (transactions is null)
        {
            SmartConLogger.Warn(
                "FamilyProjectValuePreserver.RestoreAfterLoadBack: ITransactionService is unavailable for family '" +
                familyName + "' (captured=" + totalPending +
                ") [Action: verify parameter values on placed types/instances]");
            warnings.Add(
                "Could not auto-restore existing project parameter values after family reload because " +
                "ITransactionService is unavailable in this host. [Action: verify parameter values on placed types/instances]");
            return 0;
        }

        Dictionary<string, FamilySymbol>? symbolsByTypeName = null;
        var restoredByParam = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var migratedByParam = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var readOnlyByParam = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var restoredTotal = 0;
        var migratedTotal = 0;

        try
        {
            using var scope = transactions.BeginTransaction(projectDoc, "SmartCon: restore project parameter values");

            restoredTotal = ApplyRestoreList(
                projectDoc,
                familyName,
                snapshot.ToRestore,
                ref symbolsByTypeName,
                restoredByParam,
                readOnlyByParam);

            migratedTotal = ApplyRestoreList(
                projectDoc,
                familyName,
                snapshot.CrossScopeToRestore,
                ref symbolsByTypeName,
                migratedByParam,
                readOnlyByParam);

            var writtenTotal = restoredTotal + migratedTotal;
            if (writtenTotal > 0)
            {
                var commitStatus = scope.Commit();
                if (commitStatus != TransactionStatus.Committed)
                {
                    SmartConLogger.Warn(
                        "FamilyProjectValuePreserver.RestoreAfterLoadBack: Revit rolled back restore transaction for family '" +
                        familyName + "' (status=" + commitStatus + ", attempted=" + writtenTotal +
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
            ", crossScopeCaptured=" + snapshot.CrossScopeToRestore.Count +
            ", crossScopeMigrated=" + migratedTotal +
            ", readOnly=" + readOnlyByParam.Values.Sum());

        if (restoredTotal > 0)
        {
            warnings.Add(
                "Auto-restored " + restoredTotal + " existing project value(s) preserved across family reload (" +
                string.Join(", ", restoredByParam.Select(p => p.Key + " ×" + p.Value)) + ").");
        }

        if (migratedTotal > 0)
        {
            warnings.Add(
                "Auto-migrated " + migratedTotal + " existing project value(s) across scope change (instance↔type) after family reload (" +
                string.Join(", ", migratedByParam.Select(p => p.Key + " ×" + p.Value)) + ").");
        }

        if (readOnlyByParam.Count > 0)
        {
            warnings.Add(
                "Could not restore project value(s) on read-only element(s) (e.g. nested shared family): " +
                string.Join(", ", readOnlyByParam.Select(p => p.Key + " ×" + p.Value)) +
                ". [Action: set those values inside the nested .rfa with set_family_parameter_values]");
        }

        return restoredTotal + migratedTotal;
    }

    /// <summary>
    /// Предупреждает, что общий параметр с данным GUID уже привязан как параметр проекта
    /// (группа в палитре свойств следует проектной привязке) и отдельно сигнализирует
    /// о расхождении области видимости (<c>instance ↔ type</c>) между проектной привязкой и добавляемым параметром семейства.
    /// </summary>
    public static void WarnProjectBoundGroups(
        Document projectDoc,
        IReadOnlyList<PreservedParamSpec> specs,
        List<string> warnings)
    {
        Dictionary<string, bool>? boundScopes = null;
        foreach (var spec in specs)
        {
            if (!spec.SharedGuid.HasValue || spec.SharedGuid.Value == Guid.Empty)
                continue;

            boundScopes ??= LoadProjectBindings(projectDoc);
            var guidKey = spec.SharedGuid.Value.ToString("D");
            if (!boundScopes.TryGetValue(guidKey, out var projectIsInstance))
                continue;

            warnings.Add(
                "parameter '" + spec.Name + "': this shared GUID is ALSO bound as a PROJECT " +
                "parameter, so the properties palette (its group among the rest) follows the " +
                "PROJECT binding — the requested family-side group shows only inside the Family " +
                "Editor. [Action: list_project_parameters to inspect the binding]");

            if (projectIsInstance != spec.IsInstance)
            {
                var projectScopeWord = projectIsInstance ? "INSTANCE" : "TYPE";
                var familyScopeWord = spec.IsInstance ? "INSTANCE" : "TYPE";
                var recommendedFlag = projectIsInstance ? "true" : "false";
                warnings.Add(
                    "SCOPE MISMATCH for parameter '" + spec.Name + "': project binding is " + projectScopeWord +
                    ", while requested family scope is " + familyScopeWord +
                    " — reloading the family overrides the " + projectScopeWord +
                    " slot on this family's elements. [Action: pass isInstance:" + recommendedFlag +
                    " to match the project binding, or verify auto-migration warnings]");
            }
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

    /// <summary>
    /// Находит определение общего параметра по GUID в текущем активном файле общих параметров (ФОП)
    /// без изменения самого файла ФОП.
    /// </summary>
    public static ExternalDefinition? FindSharedDefinition(Document projectDoc, Guid guid)
    {
        if (guid == Guid.Empty)
            return null;

        try
        {
            var file = projectDoc.Application.OpenSharedParameterFile();
            if (file is null)
                return null;

            foreach (DefinitionGroup candidate in file.Groups)
            {
                foreach (Definition definition in candidate.Definitions)
                {
                    if (definition is ExternalDefinition external && external.GUID == guid)
                        return external;
                }
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Собирает карту проектных привязок общих параметров: GUID -> признак <c>instance</c>.
    /// Использует <see cref="AgentProjectParameterReader.Collect"/>, т.к. в Revit API ключом
    /// <see cref="Document.ParameterBindings"/> выступает <see cref="InternalDefinition"/>, а не <see cref="ExternalDefinition"/>.
    /// </summary>
    private static Dictionary<string, bool> LoadProjectBindings(Document projectDoc)
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            foreach (var row in AgentProjectParameterReader.Collect(projectDoc))
            {
                if (row.Guid.HasValue && row.Guid.Value != Guid.Empty)
                {
                    map[row.Guid.Value.ToString("D")] =
                        string.Equals(row.BindingType, "instance", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch (Exception)
        {
            // При ошибке чтения ParameterBindings возвращаем то, что успели собрать.
        }

        return map;
    }
}
