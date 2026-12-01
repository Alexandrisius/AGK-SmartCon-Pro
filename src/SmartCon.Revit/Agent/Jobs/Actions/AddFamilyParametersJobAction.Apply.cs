using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;
using RevitFamilyManager = Autodesk.Revit.DB.FamilyManager;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Agent;
using SmartCon.Revit.Agent.Tools.Families;
using SmartCon.Revit.Agent.Tools.Write;

namespace SmartCon.Revit.Agent.Jobs.Actions;

/// <summary>
/// Preview and apply half of the add action. The preview stays read-only (no
/// backup) and reports same-name parameters as skips; the apply backs the .rfa
/// up first, re-derives the plan (preview-stale guard), persists the undo
/// anchor before the first write (J-04) and runs every add + authored formula
/// inside one family-document transaction per family. Rollback restores the
/// pre-edit backup — a reload changes family ids, so value replay is not a
/// honest undo path.
/// </summary>
public sealed partial class AddFamilyParametersJobAction
{
    public override JobUnitPreview Preview(JobActionContext context, JobUnit unit)
    {
        var args = Parse<AddFamilyUnitArgs>(unit.ArgsJson);
        if (args is null)
        {
            return Fail(JobErrorCodes.InvalidSpec, "Unit arguments are unreadable. [Action: run the preview again]");
        }

        if (args.Error is not null)
        {
            return Fail(FamilyAddInvalid, args.Error!);
        }

        if (!TryResolveFamily(context.Document, unit.UnitKey, null, out var family) || family is null)
        {
            return Fail(
                JobErrorCodes.ItemFailed,
                "The family '" + args.FamilyName + "' no longer exists in the project. [Action: list the " +
                "loaded families and run the preview again]");
        }

        var outcome = new WriteOutcome();
        AgentFamilySession? session = null;
        try
        {
            session = AgentFamilySession.Open(context.Document, family, outcome, context.RevitContext);
            if (session is null)
            {
                return Fail(FamilyJobOutcome.CodeOf(outcome), FamilyJobOutcome.Describe(outcome));
            }

            var plan = BuildPlan(session.FamilyDoc.FamilyManager, args.Parameters!);
            var skippedParameters = plan.Entries.Count(entry =>
                string.Equals(entry.Action, "skip", StringComparison.Ordinal));
            // Wave 11: a project-bound shared GUID owns the palette group —
            // say it up front instead of letting the requested group "change"
            // silently (live run 6 nuance).
            WarnProjectBoundGroups(context.Document, session, args.Parameters!, plan.Warnings);
            return new JobUnitPreview
            {
                Skipped = plan.ChangeCount == 0,
                // skippedByReason honesty (wave 9): a no-op add unit reports WHY
                // — parameters already present / no scope source — instead of
                // the default "already_matches".
                SkipReason = plan.ChangeCount == 0 && skippedParameters > 0
                    ? skippedParameters + " parameter(s) skipped: already present in this family " +
                      "or their matchInstanceSource is missing here"
                    : null,
                ExpectedJson = Json(plan.Entries
                    .Where(entry => string.Equals(entry.Action, "add", StringComparison.Ordinal))
                    .Select(entry => new AddFamilyEntryState
                    {
                        Name = entry.Name,
                        Scope = entry.IsInstance ? "instance" : "type",
                        Formula = entry.Formula
                    })
                    .ToList()),
                // Wave 11: oldValue is the CURRENT state per requested name
                // (exists? which scope? will it be added?) — the live run 6
                // model could not tell "already present" from "will be added"
                // because the old ActualJson echoed the requested spec.
                ActualJson = Json(plan.Entries
                    .Select(entry => new AddFamilyCurrentState
                    {
                        Name = entry.Name,
                        Exists = entry.ExistingScope is not null,
                        ExistingScope = entry.ExistingScope,
                        WillAdd = string.Equals(entry.Action, "add", StringComparison.Ordinal)
                    })
                    .ToList()),
                UndoJson = Json(new AddFamilyUndoPlan
                {
                    FamilyName = session.FamilyName,
                    BackupPath = null
                }),
                Label = session.FamilyName,
                Warnings = plan.Warnings
            };
        }
        finally
        {
            session?.Dispose();
        }
    }

    private static AddFamilyPlan BuildPlan(
        RevitFamilyManager manager,
        IReadOnlyList<AddFamilyParameterRequest> parameters)
    {
        var plan = new AddFamilyPlan();
        var knownNames = new List<string>();
        foreach (FamilyParameter candidate in manager.GetParameters())
        {
            knownNames.Add(candidate.Definition.Name);
        }

        foreach (var request in parameters)
        {
            var name = request.Name!.Trim();

            // matchInstanceSource (live v18 wave 7): the vendor library mixes
            // type- and instance-scope parameters of the same name, so one
            // fixed isInstance fragmented the migration into 17 signature
            // groups. The scope inherits from the SOURCE parameter of THIS
            // family — exactly the map_action semantics ("the duplicate scope
            // repeats the source").
            var isInstance = request.IsInstance;
            var matchSource = request.MatchInstanceSource?.Trim();
            if (!string.IsNullOrEmpty(matchSource))
            {
                // IsNullOrEmpty does not narrow nullable on net48: explicit !.
                var sourceParameter = FindByName(manager, matchSource!);
                if (sourceParameter is null)
                {
                    plan.Entries.Add(new AddFamilyPlanEntry
                    {
                        Name = name,
                        Action = "skip",
                        Reason = "matchInstanceSource: no parameter named '" + matchSource + "' in this " +
                                 "family, so the scope could not be inherited. [Action: check the " +
                                 "source name with get_family_parameters, or set isInstance explicitly]"
                    });
                    continue;
                }

                isInstance = sourceParameter.IsInstance;
            }

            var existing = FindByName(manager, name);
            if (existing is not null)
            {
                // Live v18 wave 8: family parameter NAMES ARE UNIQUE in Revit
                // (FamilyManager.AddParameter throws "name is already in use"),
                // so a same-name instance duplicate next to a type one (or vice
                // versa) cannot coexist — the honest skip says so and points to
                // the scope switch instead of silently matching by name alone.
                var wantedScope = isInstance ? "instance" : "type";
                var existingScope = existing.IsInstance ? "instance" : "type";
                plan.Entries.Add(new AddFamilyPlanEntry
                {
                    Name = name,
                    Action = "skip",
                    ExistingScope = existingScope,
                    Reason = existing.IsInstance == isInstance
                        ? "the family already has a parameter named '" + name + "' (" + existingScope + ")"
                        : "the family already has '" + name + "' as " + existingScope +
                          ", and Revit family parameter names are unique — a " + wantedScope +
                          " duplicate cannot coexist. [Action: set_family_parameter_scope switches the " +
                          "existing parameter to " + wantedScope + "; values and formulas survive]"
                });
                continue;
            }

            plan.ChangeCount++;
            var formula = string.IsNullOrWhiteSpace(request.Formula) ? null : request.Formula!.Trim();
            if (formula is not null)
            {
                // Wave 10: brackets instead of rejection. Autodesk documents
                // [name] as THE escape for operator characters in parameter
                // names ("Parameter Name Limitations"), so the reference is
                // wrapped and the parameter IS added — the wave-9 rejection
                // dropped the whole parameter while the unit stayed "done"
                // (live run 5: 39 families silently lost a hyphenated
                // customer duplicate and burned two recovery jobs).
                formula = AgentFormulaRepointer.WrapBracketedReferences(
                    formula!, knownNames, out var wrapped);
                if (wrapped.Count > 0)
                {
                    plan.Warnings.Add(
                        "parameter '" + name + "': formula reference(s) " + string.Join(", ", wrapped) +
                        " auto-wrapped in square brackets — Revit parses operator characters in a " +
                        "name as arithmetic unless the name is bracketed.");
                }
            }

            knownNames.Add(name);

            plan.Entries.Add(new AddFamilyPlanEntry
            {
                Name = name,
                StorageType = request.StorageType,
                Group = request.Group,
                IsInstance = isInstance,
                IsShared = request.IsShared,
                Formula = formula
            });
        }

        return plan;
    }

    private static Autodesk.Revit.DB.FamilyParameter? FindByName(
        RevitFamilyManager manager,
        string name)
    {
        foreach (var parameter in manager.GetParameters())
        {
            if (string.Equals(parameter.Definition.Name, name, StringComparison.OrdinalIgnoreCase))
                return parameter;
        }

        return null;
    }

    private static bool TryResolveFamily(
        Document document,
        string unitKey,
        string? undoJson,
        out RevitFamily? family)
    {
        var plan = Parse<AddFamilyUndoPlan>(undoJson);
        return FamilyJobSelectors.TryResolveFamily(
            document,
            unitKey,
            plan?.NewFamilyUniqueId,
            plan?.FamilyName,
            out family);
    }

    public override JobUnitApply Apply(
        JobActionContext context,
        JobUnit unit,
        JobUnitPreview preview,
        int attempt,
        Action<string>? persistUndo)
    {
        var args = Parse<AddFamilyUnitArgs>(unit.ArgsJson);
        if (args is null)
        {
            return ApplyFail(
                JobErrorCodes.InvalidSpec,
                "Unit arguments are unreadable. [Action: run the preview again]");
        }

        if (args.Error is not null)
        {
            return ApplyFail(FamilyAddInvalid, args.Error!);
        }

        if (preview.Skipped)
        {
            return new JobUnitApply
            {
                Success = true,
                Skipped = true,
                ExpectedJson = preview.ExpectedJson,
                UndoJson = preview.UndoJson
            };
        }

        if (!TryResolveFamily(context.Document, unit.UnitKey, preview.UndoJson, out var family) || family is null)
        {
            return ApplyFail(
                JobErrorCodes.ItemFailed,
                "The family '" + args.FamilyName + "' no longer exists in the project. [Action: run the preview " +
                "again]");
        }

        var outcome = new WriteOutcome();
        AgentFamilySession? session = null;
        try
        {
            var familyId = family.Id.GetValue();
            if (!AgentFamilySession.TryCreateBackup(
                    context.Document,
                    family,
                    outcome,
                    out var backupPath,
                    out var sourceBackupPath,
                    context.RevitContext))
            {
                return ApplyFail(FamilyJobOutcome.CodeOf(outcome), FamilyJobOutcome.Describe(outcome));
            }

            // The backup round-trip may invalidate the Family wrapper; re-resolve by id.
            var familyForEdit = context.Document.GetElement(ElementIdCompat.Create(familyId)) as RevitFamily;
            if (familyForEdit is null)
            {
                return ApplyFail(
                    JobErrorCodes.ItemFailed,
                    "The family disappeared from the project while the backup was being created; nothing was " +
                    "changed. [Action: run the preview again]");
            }

            session = AgentFamilySession.Open(context.Document, familyForEdit, outcome, context.RevitContext);
            if (session is null)
            {
                return ApplyFail(FamilyJobOutcome.CodeOf(outcome), FamilyJobOutcome.Describe(outcome));
            }

            session.SetBackup(backupPath, sourceBackupPath);

            var plan = BuildPlan(session.FamilyDoc.FamilyManager, args.Parameters!);
            // The apply warnings must carry the same project-binding fact as the
            // preview (the report is the durable record).
            WarnProjectBoundGroups(context.Document, session, args.Parameters!, plan.Warnings);
            List<string>? applyFailureWarnings = null;
            if (plan.ChangeCount == 0)
            {
                return new JobUnitApply
                {
                    Success = true,
                    Skipped = true,
                    ExpectedJson = preview.ExpectedJson,
                    UndoJson = preview.UndoJson
                };
            }

            var undo = new AddFamilyUndoPlan
            {
                FamilyName = session.FamilyName,
                BackupPath = backupPath
            };

            // J-04: the crash anchor (backup path) must be durable before the first write.
            persistUndo?.Invoke(Json(undo));

            var removedByFormula = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var transaction = new Transaction(session.FamilyDoc, "SmartCon job: add_family_parameter");
            var started = false;
            try
            {
                transaction.Start();
                started = true;

                var applyError = ApplyAdds(session, plan, removedByFormula, context.CancellationToken);
                if (applyError is not null)
                {
                    if (transaction.HasStarted())
                        transaction.RollBack();

                    started = false;
                    return ApplyFail(applyError.Value.Code, applyError.Value.Detail);
                }

                var remainingCount = plan.Entries.Count(entry =>
                    string.Equals(entry.Action, "add", StringComparison.Ordinal)
                    && !removedByFormula.Contains(entry.Name));
                if (remainingCount == 0 && removedByFormula.Count > 0)
                {
                    if (transaction.HasStarted())
                        transaction.RollBack();

                    started = false;
                    return ApplyFail(
                        FamilyAddInvalid,
                        string.Join(" ", plan.Warnings));
                }

                var commitStatus = transaction.Commit();
                started = false;
                if (commitStatus != TransactionStatus.Committed)
                {
                    return ApplyFail(
                        JobErrorCodes.ItemFailed,
                        "Revit rolled back the family transaction (status " + commitStatus +
                        "); nothing was changed [Action: inspect the family and run the preview again]");
                }
            }
            catch (OperationCanceledException)
            {
                if (started && transaction.HasStarted())
                    transaction.RollBack();

                throw;
            }
            catch (Exception ex)
            {
                if (started && transaction.HasStarted())
                    transaction.RollBack();

                return ApplyFail(
                    "add_failed",
                    "The family transaction was rolled back (" + ex.GetType().Name + ": " + ex.Message +
                    "); nothing was changed. [Action: run the preview again]");
            }

            if (!session.TryLoadBack(outcome))
            {
                return ApplyFail(FamilyJobOutcome.CodeOf(outcome), FamilyJobOutcome.Describe(outcome));
            }

            // Auto-resolved benign failures (system-disconnect prompts) are part
            // of the unit's honest report (live v18).
            applyFailureWarnings = session.FailureWarnings();

            undo.NewFamilyUniqueId = session.LoadedFamilyUniqueId;
            var finalJson = Json(undo);
            try
            {
                persistUndo?.Invoke(finalJson);
            }
            catch (Exception)
            {
                // The change is already loaded back; the family-name fallback keeps undo working.
            }

            // Исключаем параметры, удалённые из-за ошибки формулы, из ExpectedJson,
            // чтобы Verify не переводил успешно добавленные остальные параметры в Mismatch.
            var expectedEntries = plan.Entries
                .Where(entry => string.Equals(entry.Action, "add", StringComparison.Ordinal)
                                && !removedByFormula.Contains(entry.Name))
                .Select(entry => new AddFamilyEntryState
                {
                    Name = entry.Name,
                    Scope = entry.IsInstance ? "instance" : "type",
                    Formula = entry.Formula
                })
                .ToList();
            var effectiveExpectedJson = removedByFormula.Count > 0
                ? Json(expectedEntries)
                : preview.ExpectedJson;

            return new JobUnitApply
            {
                Success = true,
                ExpectedJson = effectiveExpectedJson,
                UndoJson = finalJson,
                // plan.Warnings plus the benign failures auto-resolved on the
                // write path (live v18).
                Warnings = plan.Warnings.Concat(applyFailureWarnings ?? new List<string>()).ToList()
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ApplyFail(
                JobErrorCodes.ItemFailed,
                "The family edit failed (" + ex.GetType().Name + ": " + ex.Message +
                "); the family document was closed. [Action: inspect the family and run the preview again]");
        }
        finally
        {
            session?.Dispose();
        }
    }

    private static (string Code, string Detail)? ApplyAdds(
        AgentFamilySession session,
        AddFamilyPlan plan,
        HashSet<string> removedByFormula,
        CancellationToken ct)
    {
        var manager = session.FamilyDoc.FamilyManager;
        foreach (var entry in plan.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.Equals(entry.Action, "add", StringComparison.Ordinal))
                continue;

            var request = new AddFamilyParameterRequest
            {
                Name = entry.Name,
                StorageType = entry.StorageType,
                Group = entry.Group,
                IsInstance = entry.IsInstance,
                IsShared = entry.IsShared
            };

            var name = entry.Name;
            try
            {
                if (!AgentFamilySpecs.TryResolveSpec(
                        entry.StorageType,
                        out var spec,
                        out _,
                        out var specMessage))
                {
                    return (FamilyAddInvalid,
                        "parameter '" + name + "': " + (specMessage ?? "Unknown storageType."));
                }

                if (!AgentFamilySpecs.TryResolveGroup(entry.Group, out var group, out var groupMessage))
                {
                    return (FamilyAddInvalid,
                        "parameter '" + name + "': " + (groupMessage ?? "Unknown parameter group."));
                }

                Autodesk.Revit.DB.FamilyParameter created;
                if (entry.IsShared)
                {
                    var definition = FindSharedDefinition(session, name);
                    if (definition is null)
                    {
                        return (FamilyAddInvalid,
                            "parameter '" + name + "': the shared definition does not exist in the active shared " +
                            "parameter file. [Action: create it once with add_family_parameter" +
                            "(createDefinition=true) or list_shared_parameters to pick the exact name]");
                    }

                    if (!definition.GetDataType().Equals(spec!))
                    {
                        return (FamilyAddInvalid,
                            "parameter '" + name + "': the shared definition exists with a different data type. " +
                            "[Action: match storageType to the definition or use another name]");
                    }

                    created = manager.AddParameter(definition, group!, entry.IsInstance);
                }
                else
                {
                    created = manager.AddParameter(name, group!, spec!, entry.IsInstance);
                }

                if (!string.IsNullOrEmpty(entry.Formula))
                {
                    if (!AgentFamilyReader.TryFindMissingLookupTables(
                            session.FamilyDoc,
                            entry.Formula!,
                            out var missingTables))
                    {
                        return (FamilyAddInvalid,
                            "parameter '" + name + "': the formula references lookup table(s) that are not " +
                            "present in the family: " + string.Join(", ", missingTables) + ".");
                    }

                    try
                    {
                        manager.SetFormula(created, entry.Formula!);
                    }
                    catch (Exception formulaEx)
                    {
                        // Per-item isolation, as documented ("in a batch the
                        // other items stand"): remove THIS item's parameter and
                        // keep the rest of the family transaction (live v18 —
                        // one bad formula rolled back the whole family).
                        try
                        {
                            manager.RemoveParameter(created);
                        }
                        catch (Exception removeEx)
                        {
                            return (FamilyAddInvalid,
                                "parameter '" + name + "': Revit rejected the formula (" +
                                formulaEx.Message + ") and the compensating removal failed (" +
                                removeEx.Message + "). [Action: run the preview again]");
                        }

                        removedByFormula.Add(name);
                        plan.Warnings.Add(
                            "parameter '" + name + "': Revit rejected the formula — '" +
                            formulaEx.Message + "'. The created parameter was removed; the other " +
                            "parameters of this family are kept. [Action: transfer the value with " +
                            "map_family_parameters mode=values instead]");
                        continue;
                    }
                }
            }
            catch (Exception ex)
            {
                return (FamilyAddInvalid,
                    "Revit refused to add the parameter '" + name + "': " + ex.Message +
                    " [Action: check the name, group, storage type and formula]");
            }
        }

        return null;
    }

    /// <summary>
    /// A shared definition that is ALSO bound as a project parameter owns the
    /// properties-palette presentation (the group among it): the family-side
    /// group applies only inside the Family Editor. Live v18 wave 11: the
    /// requested group silently "changed" for project-bound GUIDs and neither
    /// the preview nor the report said a word.
    /// </summary>
    private static void WarnProjectBoundGroups(
        Document projectDoc,
        AgentFamilySession session,
        IReadOnlyList<AddFamilyParameterRequest> parameters,
        List<string> warnings)
    {
        HashSet<string>? boundGuids = null;
        foreach (var request in parameters)
        {
            if (!request.IsShared || string.IsNullOrWhiteSpace(request.Name))
                continue;

            boundGuids ??= LoadProjectBoundGuids(projectDoc);
            var definition = FindSharedDefinition(session, request.Name!.Trim());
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

    private static HashSet<string> LoadProjectBoundGuids(Document projectDoc)
    {
        var guids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var iterator = projectDoc.ParameterBindings.ForwardIterator();
            while (iterator.MoveNext())
            {
                if (iterator.Key is ExternalDefinition external && external.GUID != Guid.Empty)
                {
                    guids.Add(external.GUID.ToString("D"));
                }
            }
        }
        catch (Exception)
        {
            // A binding map that cannot be read simply yields no warnings.
        }

        return guids;
    }

    /// <summary>
    /// Shared definitions must already exist in the active shared parameter file
    /// (a job must not pollute the customer's external ФОП file); the single
    /// add_family_parameter(createDefinition=true) creates a missing definition
    /// exactly once.
    /// </summary>
    private static ExternalDefinition? FindSharedDefinition(
        AgentFamilySession session,
        string name)
    {
        try
        {
            var file = session.ProjectDoc.Application.OpenSharedParameterFile();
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
}
