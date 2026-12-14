using Autodesk.Revit.DB;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Revit.Agent.Tools.Families;
using RevitFamilyManager = Autodesk.Revit.DB.FamilyManager;

namespace SmartCon.Revit.Agent.Jobs.Actions;

/// <summary>
/// Apply-time half of createTarget mappings (#431): resolves (or idempotently
/// creates) the shared definition in the active shared parameter file and adds
/// the parameter to the family inside the unit's own transaction, after
/// BuildPlan has recorded the add undo-op (J-04).
/// </summary>
public sealed partial class MapFamilyParametersJobAction
{
    /// <summary>Код ошибки: определение с таким именем уже существует в ФОП с другим типом данных.</summary>
    private const string TargetDefinitionSpecConflict = "target_definition_spec_conflict";

    /// <summary>Код ошибки: определение с таким именем уже существует в ФОП с другим GUID.</summary>
    private const string TargetDefinitionGuidConflict = "target_definition_guid_conflict";

    /// <summary>Typed apply failure so a createTarget problem can carry its own code.</summary>
    private sealed record PlanApplyError(string Code, string Detail);

    private static PlanApplyError ItemFailed(string detail) =>
        new(JobErrorCodes.ItemFailed, detail);

    /// <summary>
    /// Выполняет read-only проверку всех <c>createTarget</c>-записей плана на этапе Preview:
    /// выявляет коллизию типа данных или GUID с существующим определением в активном ФОП
    /// до Apply (не модифицируя файл ФОП на диске).
    /// </summary>
    private static PlanApplyError? ValidateCreateTargetDefinitions(
        RevitFamilyManager manager,
        Document projectDoc,
        FamilyMapPlan plan)
    {
        if (!plan.Entries.Any(entry => entry.CreateTarget))
            return null;

        DefinitionFile? file;
        try
        {
            file = projectDoc.Application.OpenSharedParameterFile();
        }
        catch (Exception)
        {
            // Ошибка доступа к ФОП будет сообщена на Apply (или не мешает dry-run при временной недоступности).
            return null;
        }

        if (file is null)
            return null;

        foreach (var entry in plan.Entries)
        {
            if (!entry.CreateTarget)
                continue;

            var source = FindParameter(manager, entry.Source);
            if (source is null)
                continue;

            ForgeTypeId spec;
            try
            {
                spec = source.Definition.GetDataType();
            }
            catch (Exception)
            {
                continue;
            }

            Guid? targetGuid = null;
            if (!string.IsNullOrWhiteSpace(entry.Target.SharedParameterGuid)
                && Guid.TryParse(entry.Target.SharedParameterGuid, out var parsedGuid))
            {
                targetGuid = parsedGuid;
            }

            FindExistingDefinitionReadOnly(
                file,
                entry.TargetName,
                spec,
                targetGuid,
                out var conflictCode,
                out var mismatchError);
            if (mismatchError is not null)
                return new PlanApplyError(conflictCode ?? TargetDefinitionSpecConflict, mismatchError);
        }

        return null;
    }

    private static PlanApplyError? EnsureSharedTargetParameter(
        RevitFamilyManager manager,
        Document projectDoc,
        MapPlanEntry entry,
        List<string> warnings)
    {
        var source = FindParameter(manager, entry.Source);
        if (source is null)
        {
            // Live v18: the nameless variant gave the agent nothing to fix.
            return ItemFailed(
                "The mapped source parameter '" + (entry.SourceName ?? entry.Source.Name) +
                "' disappeared while applying. [Action: run the preview again]");
        }

        ForgeTypeId spec;
        ForgeTypeId? resolvedGroup = null;
        try
        {
            spec = source.Definition.GetDataType();
            // targetGroup (live v18 wave 9): an explicit group wins over the
            // source's own — the live run's customer duplicates inherited the
            // vendor's "Текст" group from their sources and the operator could
            // not force PG_DATA. The preview already validated the token.
            if (!string.IsNullOrWhiteSpace(entry.TargetGroup))
            {
                AgentFamilySpecs.TryResolveGroup(entry.TargetGroup, out resolvedGroup, out _);
            }

            resolvedGroup ??= source.Definition.GetGroupTypeId();
        }
        catch (Exception ex)
        {
            return ItemFailed(
                "The source parameter spec could not be read (" + ex.GetType().Name + ": " + ex.Message +
                "). [Action: run the preview again]");
        }

        Guid? targetGuid = null;
        if (!string.IsNullOrWhiteSpace(entry.Target.SharedParameterGuid))
        {
            if (!Guid.TryParse(entry.Target.SharedParameterGuid, out var parsedGuid))
            {
                return ItemFailed(
                    "target guid '" + entry.Target.SharedParameterGuid + "' is not a valid GUID. " +
                    "[Action: run the preview again with a valid guid]");
            }

            targetGuid = parsedGuid;
        }

        DefinitionFile? file;
        try
        {
            file = projectDoc.Application.OpenSharedParameterFile();
        }
        catch (Exception ex)
        {
            return new PlanApplyError(
                "shared_parameter_file_missing",
                "The shared parameter file could not be opened: " + ex.Message +
                ". [Action: configure a shared parameter file in Manage > Shared Parameters and retry]");
        }

        if (file is null)
        {
            return new PlanApplyError(
                "shared_parameter_file_missing",
                "No shared parameter file is configured, so the target parameter '" + entry.TargetName +
                "' cannot be created. [Action: configure a shared parameter file in Manage > Shared " +
                "Parameters and retry]");
        }

        // Сначала проверяем существующее определение read-only, чтобы коллизия типа данных или GUID
        // вернула точный код (target_definition_spec_conflict / target_definition_guid_conflict),
        // а не ложный shared_parameter_file_missing.
        var existing = FindExistingDefinitionReadOnly(
            file,
            entry.TargetName,
            spec,
            targetGuid,
            out var conflictCode,
            out var conflictDetail);
        if (conflictDetail is not null)
            return new PlanApplyError(conflictCode ?? TargetDefinitionSpecConflict, conflictDetail);

        ExternalDefinition? definition = existing;
        if (definition is null)
        {
            try
            {
                definition = CreateDefinitionInFile(file, entry.TargetName, spec, targetGuid, warnings);
            }
            catch (Exception ex)
            {
                return new PlanApplyError(
                    "shared_parameter_file_missing",
                    "The shared parameter definition '" + entry.TargetName + "' could not be created: " +
                    ex.Message + ". [Action: check that the shared parameter file is writable and has no " +
                    "duplicate names]");
            }
        }

        if (definition is null)
        {
            return new PlanApplyError(
                "shared_parameter_file_missing",
                "Revit did not create the shared parameter definition '" + entry.TargetName +
                "'. [Action: check the shared parameter file and retry]");
        }

        try
        {
            manager.AddParameter(definition, resolvedGroup!, entry.TargetIsInstance);
        }
        catch (Exception ex)
        {
            return ItemFailed(
                "Revit refused to create the target parameter '" + entry.TargetName + "': " + ex.Message +
                ". [Action: check the mapping spec and run the preview again]");
        }

        return null;
    }

    /// <summary>
    /// Добавляет целевой параметр внутрь откатываемой транзакции Preview БЕЗ модификации внешнего файла ФОП на диске.
    /// Если определение уже есть в открытом ФОП — использует его; если ещё отсутствует — создаёт временный
    /// обычный параметр семейства с тем же именем/типом/группой/областью видимости (откатится вместе с транзакцией).
    /// </summary>
    private static PlanApplyError? EnsureProbeTargetParameter(
        RevitFamilyManager manager,
        Document projectDoc,
        MapPlanEntry entry)
    {
        var source = FindParameter(manager, entry.Source);
        if (source is null)
        {
            return ItemFailed(
                "The mapped source parameter '" + (entry.SourceName ?? entry.Source.Name) +
                "' disappeared while previewing. [Action: run the preview again]");
        }

        ForgeTypeId spec;
        ForgeTypeId? resolvedGroup = null;
        try
        {
            spec = source.Definition.GetDataType();
            if (!string.IsNullOrWhiteSpace(entry.TargetGroup))
            {
                AgentFamilySpecs.TryResolveGroup(entry.TargetGroup, out resolvedGroup, out _);
            }

            resolvedGroup ??= source.Definition.GetGroupTypeId();
        }
        catch (Exception ex)
        {
            return ItemFailed(
                "The source parameter spec could not be read (" + ex.GetType().Name + ": " + ex.Message +
                "). [Action: run the preview again]");
        }

        Guid? targetGuid = null;
        if (!string.IsNullOrWhiteSpace(entry.Target.SharedParameterGuid)
            && Guid.TryParse(entry.Target.SharedParameterGuid, out var parsedGuid))
        {
            targetGuid = parsedGuid;
        }

        // Read-only поиск существующего определения в ФОП (никогда не вызываем Groups.Create/Definitions.Create в Preview).
        ExternalDefinition? existing = null;
        try
        {
            var file = projectDoc.Application.OpenSharedParameterFile();
            if (file is not null)
            {
                existing = FindExistingDefinitionReadOnly(
                    file, entry.TargetName, spec, targetGuid, out var probeConflictCode, out var mismatchError);
                if (mismatchError is not null)
                    return new PlanApplyError(probeConflictCode ?? TargetDefinitionSpecConflict, mismatchError);
            }
        }
        catch (Exception)
        {
            // Файл ФОП недоступен в Preview — проверяем формулу на временном параметре семейства.
            existing = null;
        }

        try
        {
            if (existing is not null)
            {
                manager.AddParameter(existing, resolvedGroup!, entry.TargetIsInstance);
            }
            else
            {
                manager.AddParameter(entry.TargetName, resolvedGroup!, spec, entry.TargetIsInstance);
            }
        }
        catch (Exception ex)
        {
            return ItemFailed(
                "Revit refused to create the preview probe target parameter '" + entry.TargetName + "': " + ex.Message +
                ". [Action: check the mapping spec and run the preview again]");
        }

        return null;
    }

    /// <summary>
    /// Выполняет строго read-only поиск определения общего параметра в открытом ФОП без создания новых записей на диске.
    /// При коллизии типа данных или GUID заполняет <paramref name="conflictCode"/> и <paramref name="mismatchError"/>.
    /// </summary>
    private static ExternalDefinition? FindExistingDefinitionReadOnly(
        DefinitionFile file,
        string name,
        ForgeTypeId spec,
        Guid? guid,
        out string? conflictCode,
        out string? mismatchError)
    {
        conflictCode = null;
        mismatchError = null;
        foreach (DefinitionGroup candidate in file.Groups)
        {
            foreach (Definition definition in candidate.Definitions)
            {
                if (definition is not ExternalDefinition external)
                    continue;

                var sameGuid = guid.HasValue && external.GUID == guid.Value;
                var sameName = string.Equals(external.Name, name, StringComparison.OrdinalIgnoreCase);
                if (!sameGuid && !sameName)
                    continue;

                if (!SameDataType(external.GetDataType(), spec))
                {
                    conflictCode = TargetDefinitionSpecConflict;
                    mismatchError =
                        "The shared parameter definition '" + external.Name + "' (" +
                        external.GUID.ToString("D") + ") has a different data type (" +
                        external.GetDataType().TypeId + ") than the mapped source (" +
                        spec.TypeId + "). [Action: pick a target definition with a matching data type]";
                    return null;
                }

                if (guid.HasValue && external.GUID != guid.Value)
                {
                    conflictCode = TargetDefinitionGuidConflict;
                    mismatchError =
                        "The shared parameter definition '" + external.Name + "' already exists with GUID " +
                        external.GUID.ToString("D") + ", not " + guid.Value.ToString("D") +
                        ". [Action: use the existing GUID or pick a different target parameter name]";
                    return null;
                }

                return external;
            }
        }

        return null;
    }

    /// <summary>
    /// Создаёт отсутствующее определение общего параметра в группе SmartCon открытого ФОП.
    /// Запись изменяет внешний файл на диске (не откатывается undo), о чём добавляется предупреждение.
    /// </summary>
    private static ExternalDefinition? CreateDefinitionInFile(
        DefinitionFile file,
        string name,
        ForgeTypeId spec,
        Guid? guid,
        List<string> warnings)
    {
        var group = file.Groups.get_Item("SmartCon") ?? file.Groups.Create("SmartCon");
        if (group is null)
        {
            throw new InvalidOperationException("The shared parameter group 'SmartCon' could not be created");
        }

        var options = new ExternalDefinitionCreationOptions(name, spec);
        if (guid.HasValue)
        {
            options.GUID = guid.Value;
        }

        var created = group.Definitions.Create(options) as ExternalDefinition;
        if (created is not null)
        {
            // The external file is not part of the family transaction: state the
            // side effect so a rolled-back unit never hides it.
            warnings.Add(
                "The shared parameter definition '" + name + "' was written to the shared parameter file (" +
                Path.GetFileName(file.Filename) + "); job undo does not revert this external file change.");
        }

        return created;
    }

    private static bool SameDataType(ForgeTypeId left, ForgeTypeId right) =>
        left.Equals(right)
        || (AgentFamilySpecs.SpecKey(left).Length > 0
            && string.Equals(AgentFamilySpecs.SpecKey(left), AgentFamilySpecs.SpecKey(right),
                StringComparison.Ordinal));
}
