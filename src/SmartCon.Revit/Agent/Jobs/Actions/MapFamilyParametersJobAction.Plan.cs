using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;
using RevitFamilyManager = Autodesk.Revit.DB.FamilyManager;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Agent;
using SmartCon.Revit.Agent.Tools.Families;
using SmartCon.Revit.Agent.Tools.Write;

namespace SmartCon.Revit.Agent.Jobs.Actions;

public sealed partial class MapFamilyParametersJobAction
{
    private static FamilyMapPlan? BuildPlan(
        Document familyDoc,
        RevitFamilyManager manager,
        IReadOnlyList<MapFamilyMappingSpec>? mappings,
        CancellationToken ct,
        out string? error)
    {
        error = null;
        if (mappings is null || mappings.Count == 0)
        {
            error = "mappings[] is required and must not be empty. [Action: add at least one mapping]";
            return null;
        }

        if (mappings.Count > MaxMappings)
        {
            error = "Too many mappings: " + mappings.Count + " (maximum " + MaxMappings +
                    "). [Action: split the mappings into several jobs]";
            return null;
        }

        var allTypes = AgentFamilyReader.GetTypes(manager);
        if (allTypes.Count == 0)
        {
            error = "The family has no types, so there is no per-type value to map. [Action: create a type in " +
                    "the Family Editor first]";
            return null;
        }

        // formula_repointed rewrites source references to the TARGET names of
        // the whole mapping list, so the pairs are collected once up front.
        // formulaProtect (live v18 wave 9) keeps a mapping's source name out
        // of the rewrite list: the hybrid workflow leaves the duplicates
        // reading the original source (e.g. a size_lookup key) until the
        // removal stage.
        var repointPairs = mappings
            .Where(mapping => mapping.Source?.Name is not null && mapping.Target?.Name is not null
                && !mapping.FormulaProtect)
            .Select(mapping => new KeyValuePair<string, string>(
                mapping.Source!.Name!.Trim(), mapping.Target!.Name!.Trim()))
            .ToList();
        var protectedSources = mappings
            .Where(mapping => mapping.FormulaProtect && mapping.Source?.Name is not null)
            .Select(mapping => mapping.Source!.Name!.Trim())
            .ToList();

        var plan = new FamilyMapPlan();
        var expectedByType = new Dictionary<string, List<FamilyMapValueState>>(StringComparer.Ordinal);
        var actualByType = new Dictionary<string, List<FamilyMapValueState>>(StringComparer.Ordinal);
        var familyParameterNames = manager.GetParameters()
            .Cast<FamilyParameter>()
            .Select(parameter => parameter.Definition.Name)
            .ToList();

        for (var index = 0; index < mappings.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var mapping = mappings[index];
            var label = "mapping " + (index + 1) + ": ";

            var sourceRef = mapping.Source;
            var targetRef = mapping.Target;
            if (sourceRef is null || targetRef is null)
            {
                error = label + "source and target are both required. [Action: add the missing side]";
                return null;
            }

            var source = FindParameter(manager, sourceRef, out var sourceMessage, out var sourceErrorCode);
            if (source is null)
            {
                if (mapping.SkipIfSourceMissing)
                {
                    // One universal mapping list must survive families with
                    // different parameter signatures: the missing source is a
                    // reported skip, not a unit failure. The verbatim reason
                    // matters: "no parameter named X" and "X is an instance
                    // parameter, but scope='type' was requested" need different
                    // follow-ups (live v18 — instance-table sources were
                    // silently lost behind a wrong "no source" wording).
                    var reason = sourceMessage
                        ?? "this family has no source parameter '" +
                           (sourceRef.Name ?? sourceRef.SharedParameterGuid) + "'";
                    if (string.Equals(sourceErrorCode, "scope_mismatch", StringComparison.Ordinal))
                    {
                        reason += " [Action: add a mapping with scope:instance (or scope:type) to cover it]";
                    }

                    plan.Warnings.Add("mapping " + (index + 1) + " skipped: " + reason);
                    plan.SkippedMappings++;
                    continue;
                }

                error = label + "source: " + (sourceMessage ?? "parameter not found") +
                        " [Action: check the parameter name/scope with get_family_parameters, or pass " +
                        "skipIfSourceMissing=true when the mapping list is intentionally wider than one " +
                        "family's signature]";
                return null;
            }

            var mode = string.IsNullOrWhiteSpace(mapping.Mode)
                ? "values"
                : mapping.Mode!.Trim().ToLowerInvariant();
            if (mode != "values" && mode != "formula" && mode != "formula_repointed")
            {
                error = label + "mode must be 'values', 'formula' or 'formula_repointed'. [Action: fix the mode]";
                return null;
            }

            // Live migration run (wave 6 follow-up): the model planned a
            // values snapshot for formula-driven pairs because the flag it
            // trusted was unreliable. The job no longer depends on the model
            // getting mode right: a formula-driven source auto-escalates to
            // formula_repointed unless the caller asked for an intentional
            // snapshot (formulaSnapshot:true). Detection uses
            // AgentFamilyReader.IsFormulaDriven (IsDeterminedByFormula OR the
            // formula string) — the raw string alone missed parameters whose
            // formula Revit does not expose.
            var sourceFormulaDriven = AgentFamilyReader.IsFormulaDriven(source);
            if (mode == "values" && sourceFormulaDriven && !mapping.FormulaSnapshot)
            {
                plan.Warnings.Add(
                    label + "source '" + source.Definition.Name +
                    "' is FORMULA-DRIVEN — mode=values auto-escalated to formula_repointed so the " +
                    "duplicate recalculates (a static snapshot is an intentional exception: pass " +
                    "formulaSnapshot:true to keep it).");
                mode = "formula_repointed";
            }

            if (sourceFormulaDriven)
            {
                // The structural aggregate (independent of the capped warning
                // list): the model builds its formula pass from this list.
                plan.FormulaDrivenSources.Add(source.Definition.Name);
            }

            var target = FindParameter(manager, targetRef, out var targetMessage);
            if (target is null)
            {
                if (mapping.SkipIfSourceMissing && !mapping.CreateTarget)
                {
                    // Live v18: a missing TARGET is the same "this pair does not
                    // apply to this family" case as a missing source — with the
                    // skip flag it becomes a reported skip instead of failing
                    // the whole unit (11 units lost copying over one missing
                    // target parameter).
                    plan.Warnings.Add(
                        "mapping " + (index + 1) + " skipped: " +
                        (targetMessage ?? "the target parameter '" + (targetRef.Name ?? targetRef.SharedParameterGuid) +
                         "' was not found"));
                    plan.SkippedMappings++;
                    continue;
                }

                if (!mapping.CreateTarget)
                {
                    error = label + "target: " + (targetMessage ?? "parameter not found") +
                            " [Action: pass createTarget=true in the mapping to create it from the shared " +
                            "parameter file, use add_family_parameter, or fix its name]";
                    return null;
                }

                error = PlanCreateTarget(
                    mapping,
                    familyDoc,
                    source,
                    manager,
                    allTypes,
                    label,
                    plan,
                    repointPairs,
                    protectedSources,
                    familyParameterNames,
                    expectedByType,
                    actualByType,
                    ct);
                if (error is not null)
                {
                    if (mapping.SkipIfSourceMissing)
                    {
                        // PlanCreateTarget checks everything before mutating the
                        // plan, so skipping here leaves no half state behind.
                        plan.Warnings.Add("mapping " + (index + 1) + " skipped: " + error);
                        plan.SkippedMappings++;
                        continue;
                    }

                    return null;
                }

                continue;
            }

            if (source.IsInstance != target.IsInstance)
            {
                error = label + "source '" + source.Definition.Name + "' is " + ParameterScope(source) +
                        ", target '" + target.Definition.Name + "' is " + ParameterScope(target) +
                        ". [Action: map to a target parameter of the same scope]";
                return null;
            }

            var types = ResolveTypes(manager, allTypes, mapping.TypeNames, out var typeError);
            if (types is null)
            {
                error = label + typeError + " [Action: list the family types and fix typeNames]";
                return null;
            }

            if (mode == "values")
            {
                // Reaching this branch with a formula-driven source means the
                // mapping asked for an intentional snapshot explicitly.
                if (AgentFamilyReader.IsFormulaDriven(source))
                {
                    plan.Warnings.Add(FormulaSnapshotWarning(label, source.Definition.Name));
                }

                if (!AgentFamilySpecs.SameSpec(source.Definition, target.Definition))
                {
                    error = SpecMismatchError(label, source, target);
                    return null;
                }

                if (target.IsReadOnly)
                {
                    error = label + "target '" + target.Definition.Name +
                            "' is read-only. [Action: pick a writable target parameter]";
                    return null;
                }

                var storage = AgentFamilySpecs.StorageTypeName(target.StorageType);
                var clearFormula = AgentFamilyReader.IsFormulaDriven(target);
                if (clearFormula)
                {
                    plan.ChangeCount++;
                    plan.UndoOps.Add(new FamilyUndoOperation
                    {
                        Kind = "formula",
                        Parameter = target.Definition.Name,
                        Scope = ParameterScope(target),
                        Formula = target.Formula,
                        ExpectedFormula = string.Empty
                    });
                }

                plan.Entries.Add(new MapPlanEntry
                {
                    Source = sourceRef,
                    Target = targetRef,
                    SourceName = source.Definition.Name,
                    TargetName = target.Definition.Name,
                    Scope = ParameterScope(target),
                    Storage = storage,
                    Mode = "values",
                    TypeNames = TypeNameSet(types),
                    ClearTargetFormula = clearFormula
                });

                foreach (var type in types)
                {
                    var sourceValue = FamilyValueSnapshot.ReadFamilyType(type, source);
                    var targetValue = FamilyValueSnapshot.ReadFamilyType(type, target);
                    AddState(expectedByType, type.Name, target, storage, sourceValue.ToRaw());
                    AddState(actualByType, type.Name, target, storage, targetValue.ToRaw());

                    if (AgentFamilyValues.RawEquals(targetValue, sourceValue))
                    {
                        continue;
                    }

                    plan.ChangeCount++;
                    plan.UndoOps.Add(new FamilyUndoOperation
                    {
                        Kind = "value",
                        Parameter = target.Definition.Name,
                        Scope = ParameterScope(target),
                        TypeName = type.Name,
                        Storage = AgentFamilySpecs.StorageTypeName(targetValue.StorageType),
                        Value = targetValue.ToRaw(),
                        ExpectedValue = sourceValue.ToRaw()
                    });
                }

                continue;
            }

            var formula = source.Formula;
            if (string.IsNullOrWhiteSpace(formula))
            {
                if (sourceFormulaDriven && !mapping.FormulaSnapshot)
                {
                    // IsDeterminedByFormula=true, but the API exposes no formula
                    // string: a silent values snapshot here is exactly the live
                    // failure this wave fixes, so the unit fails instead and
                    // the model decides (re-save the family or accept a snapshot).
                    error = label + "source '" + source.Definition.Name + "' is formula-driven " +
                            "(IsDeterminedByFormula=true), but Revit does not expose its formula string " +
                            "via the API. [Action: re-save the family in the Family Editor and run the " +
                            "preview again, or pass formulaSnapshot:true on this mapping to keep an " +
                            "intentional values snapshot]";
                    return null;
                }

                if (mode == "formula_repointed")
                {
                    // Honest instead of silent: the source value is manual, so
                    // there is no formula to re-author over the target name.
                    plan.Warnings.Add(
                        "mapping " + (index + 1) + " skipped: source '" + source.Definition.Name +
                        "' has no formula — nothing to repoint (its manual values carry the data; " +
                        "use mode=values for them)");
                    plan.SkippedMappings++;
                }

                // Nothing to copy: the current target values are both expected and actual.
                var currentStorage = AgentFamilySpecs.StorageTypeName(target.StorageType);
                foreach (var type in types)
                {
                    var current = FamilyValueSnapshot.ReadFamilyType(type, target).ToRaw();
                    AddState(expectedByType, type.Name, target, currentStorage, current);
                    AddState(actualByType, type.Name, target, currentStorage, current);
                }

                continue;
            }

            if (mode == "formula_repointed")
            {
                var buildError = BuildRepointedFormula(
                    label, mapping, source, target, repointPairs, protectedSources,
                    familyParameterNames, plan.Warnings, out formula);
                if (buildError is not null)
                {
                    error = buildError;
                    return null;
                }
            }

            var gateError = ValidateFormulaWritability(label, manager, source, target.Definition, formula!);
            if (gateError is not null)
            {
                error = gateError;
                return null;
            }

            if (!AgentFamilySpecs.SameSpec(source.Definition, target.Definition))
            {
                error = SpecMismatchError(label, source, target);
                return null;
            }

            if (!target.CanAssignFormula)
            {
                error = label + "target '" + target.Definition.Name +
                        "' cannot be driven by a formula. [Action: pick another target parameter]";
                return null;
            }

            if (!AgentFamilyReader.TryFindMissingLookupTables(familyDoc, formula, out var missing))
            {
                error = label + "the source formula references lookup table(s) missing from the family: " +
                        string.Join(", ", missing) + ". [Action: load the lookup tables or map values instead]";
                return null;
            }

            var formulaStorage = AgentFamilySpecs.StorageTypeName(target.StorageType);
            if (!string.Equals(target.Formula, formula, StringComparison.Ordinal))
            {
                plan.ChangeCount++;
                plan.UndoOps.Add(new FamilyUndoOperation
                {
                    Kind = "formula",
                    Parameter = target.Definition.Name,
                    Scope = ParameterScope(target),
                    Formula = target.Formula,
                    ExpectedFormula = formula ?? string.Empty
                });
            }

            plan.Entries.Add(new MapPlanEntry
            {
                Source = sourceRef,
                Target = targetRef,
                SourceName = source.Definition.Name,
                TargetName = target.Definition.Name,
                Scope = ParameterScope(target),
                Storage = formulaStorage,
                Mode = "formula",
                TypeNames = TypeNameSet(types),
                FormulaToApply = formula
            });

            foreach (var type in types)
            {
                // Once the formula is copied, the target evaluates exactly like the source.
                var expected = FamilyValueSnapshot.ReadFamilyType(type, source).ToRaw();
                var current = FamilyValueSnapshot.ReadFamilyType(type, target).ToRaw();
                AddState(expectedByType, type.Name, target, formulaStorage, expected);
                AddState(actualByType, type.Name, target, formulaStorage, current);
            }
        }

        // Live v18: one unit = one family = types × mappings value writes; a
        // 273-type family with 15 mappings froze the UI for 44 minutes with no
        // warning. The preview names the weight up front and points at the
        // split lever (typeNames) instead of leaving the model to guess why
        // the job "hung".
        var heavyWeight = allTypes.Count * mappings.Count;
        if (heavyWeight > 500)
        {
            plan.Warnings.Add(
                "Heavy family: " + allTypes.Count + " types × " + mappings.Count + " mapping(s) ≈ " +
                heavyWeight + " value writes — Revit is single-threaded and the UI is frozen for " +
                "the whole unit. [Action: split this family into several jobs by typeNames, or " +
                "accept the long freeze knowingly]");
        }

        plan.Expected = BuildState(expectedByType);
        plan.Actual = BuildState(actualByType);
        if (plan.Creates.Count > 0)
        {
            plan.Expected.WouldCreateTargets = plan.Creates.ToList();
        }

        // The verify turns these into FormulaTransferred (the report-level
        // proof the formula actually moved) — derived from the applied entries.
        var formulaTargets = plan.Entries
            .Where(entry => string.Equals(entry.Mode, "formula", StringComparison.Ordinal))
            .Select(entry => entry.TargetName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        plan.Expected.FormulaTargets = formulaTargets.Count > 0 ? formulaTargets : null;
        plan.FormulaDrivenSources = plan.FormulaDrivenSources
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return plan;
    }

    /// <summary>
    /// Plans a createTarget mapping (#431): the target parameter does not exist, so
    /// the apply will create it from a shared definition with the source spec/group
    /// and then map the per-type values or copy the source formula (#431: the
    /// formula mode is planned together with the creation instead of being
    /// rejected, so one job does both). Nothing is written here — the preview
    /// stays read-only and never touches the shared parameter file.
    /// </summary>
    private static string? PlanCreateTarget(
        MapFamilyMappingSpec mapping,
        Document familyDoc,
        FamilyParameter source,
        RevitFamilyManager manager,
        IReadOnlyList<FamilyType> allTypes,
        string label,
        FamilyMapPlan plan,
        IReadOnlyList<KeyValuePair<string, string>> repointPairs,
        IReadOnlyList<string> protectedSources,
        IReadOnlyList<string> familyParameterNames,
        Dictionary<string, List<FamilyMapValueState>> expectedByType,
        Dictionary<string, List<FamilyMapValueState>> actualByType,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var mode = string.IsNullOrWhiteSpace(mapping.Mode)
            ? "values"
            : mapping.Mode!.Trim().ToLowerInvariant();

        // Same auto-escalation as the regular path: a formula-driven source
        // never lands as a silent values snapshot.
        var sourceFormulaDriven = AgentFamilyReader.IsFormulaDriven(source);
        if (mode == "values" && sourceFormulaDriven && !mapping.FormulaSnapshot)
        {
            plan.Warnings.Add(
                label + "source '" + source.Definition.Name +
                "' is FORMULA-DRIVEN — mode=values auto-escalated to formula_repointed so the " +
                "created duplicate recalculates (pass formulaSnapshot:true to keep an intentional " +
                "snapshot).");
            mode = "formula_repointed";
        }

        if (sourceFormulaDriven)
        {
            plan.FormulaDrivenSources.Add(source.Definition.Name);
        }

        var formula = mode is "formula" or "formula_repointed" ? source.Formula : null;
        if (mode is "formula" or "formula_repointed")
        {
            if (string.IsNullOrWhiteSpace(formula))
            {
                if (sourceFormulaDriven && !mapping.FormulaSnapshot)
                {
                    return label + "source '" + source.Definition.Name + "' is formula-driven " +
                           "(IsDeterminedByFormula=true), but Revit does not expose its formula string " +
                           "via the API. [Action: re-save the family in the Family Editor and run the " +
                           "preview again, or pass formulaSnapshot:true on this mapping to keep an " +
                           "intentional values snapshot]";
                }

                return label + "the source parameter has no formula, so mode=" + mode + " has nothing " +
                       "to copy. [Action: use mode=values to transfer the per-type values instead]";
            }

            if (mode == "formula_repointed")
            {
                // The created target inherits the source spec, so there is no
                // mismatch to wrap — only the reference rewrite.
                var buildError = BuildRepointedFormula(
                    label, mapping, source, null, repointPairs, protectedSources,
                    familyParameterNames, plan.Warnings, out formula);
                if (buildError is not null)
                {
                    return buildError;
                }
            }

            var ctGateError = ValidateFormulaWritability(label, manager, source, null, formula!);
            if (ctGateError is not null)
            {
                return ctGateError;
            }

            if (!AgentFamilyReader.TryFindMissingLookupTables(familyDoc, formula, out var missing))
            {
                return label + "the formula references lookup table(s) missing from the " +
                       "family: " + string.Join(", ", missing) +
                       ". [Action: load the lookup tables or map values instead]";
            }
        }

        var targetRef = mapping.Target!;
        var targetName = targetRef.Name!.Trim();
        var targetIsInstance = source.IsInstance;
        if (!string.IsNullOrWhiteSpace(targetRef.Scope))
        {
            var parsed = AgentFamilyReader.ParseScope(targetRef.Scope, out var scopeMessage);
            if (parsed is null)
            {
                return label + "target: " + (scopeMessage ?? "scope must be 'instance' or 'type'.") +
                       " [Action: pass 'instance' or 'type', or omit target.scope to inherit the source scope]";
            }

            if (parsed.Value != source.IsInstance)
            {
                return label + "source '" + source.Definition.Name + "' is " + ParameterScope(source) +
                       ", the target to create would be " + (parsed.Value ? "instance" : "type") +
                       ". [Action: omit target.scope so the created target inherits the source scope]";
            }

            targetIsInstance = parsed.Value;
        }

        if (!string.IsNullOrWhiteSpace(targetRef.SharedParameterGuid)
            && !Guid.TryParse(targetRef.SharedParameterGuid, out _))
        {
            return label + "target: '" + targetRef.SharedParameterGuid + "' is not a valid GUID. " +
                   "[Action: fix the guid or omit it]";
        }

        // targetGroup (live v18 wave 9): an explicit group for the created
        // parameter; without it the target inherits the SOURCE's group (an
        // a vendor text parameter in "Текст" dragged the customer's duplicate
        // there in the live run). Unknown tokens fail the preview, not apply.
        if (!string.IsNullOrWhiteSpace(mapping.TargetGroup)
            && !AgentFamilySpecs.TryResolveGroup(mapping.TargetGroup, out _, out var groupMessage))
        {
            return label + "targetGroup: " + (groupMessage ?? "unknown parameter group '" +
                                              mapping.TargetGroup + "'.") +
                   " [Action: use a group token like PG_DATA, PG_TEXT, PG_GEOMETRY, PG_IDENTITY_DATA]";
        }

        var types = ResolveTypes(manager, allTypes, mapping.TypeNames, out var typeError);
        if (types is null)
        {
            return label + typeError + " [Action: list the family types and fix typeNames]";
        }

        var targetScope = targetIsInstance ? "instance" : "type";
        var storage = AgentFamilySpecs.StorageTypeName(source.StorageType);

        // A family cannot hold two parameters with the same name: when the target
        // name is already taken (any scope — the same-name lookup above missed it
        // because of a guid reference or an explicit other scope), AddParameter
        // would refuse at apply time. Fail the unit already in the preview with
        // the scope-mismatch wording of the regular path (#461).
        foreach (var existing in manager.GetParameters())
        {
            if (!string.Equals(existing.Definition.Name, targetName, StringComparison.OrdinalIgnoreCase))
                continue;

            var existingScope = existing.IsInstance ? "instance" : "type";
            return label + "target: a parameter named '" + targetName + "' already exists in this " +
                   "family with scope '" + existingScope + "' (this mapping would create '" +
                   targetScope + "'), so createTarget cannot proceed — a family cannot hold " +
                   "two parameters with the same name. [Action: map to the existing parameter " +
                   "with scope='" + existingScope + "', or choose another target name]";
        }

        // The snapshot warning rides AFTER every skip-able validation: a
        // mapping that ends up skipped (skipIfSourceMissing) must not also
        // carry a values-snapshot warning for work that will never happen.
        if (mode == "values" && !string.IsNullOrWhiteSpace(source.Formula))
        {
            plan.Warnings.Add(FormulaSnapshotWarning(label, source.Definition.Name));
        }

        // J-04: the add op is recorded before any write; Apply rebuilds this plan
        // before opening the transaction, so the op reaches persistUndo first.
        plan.UndoOps.Add(new FamilyUndoOperation
        {
            Kind = "add",
            Parameter = targetName,
            Scope = targetScope
        });

        if (mode is "formula" or "formula_repointed")
        {
            // The created target starts without a formula: clearing it back to
            // null is the undo of this step, and the formula is one change for
            // every type at once.
            plan.UndoOps.Add(new FamilyUndoOperation
            {
                Kind = "formula",
                Parameter = targetName,
                Scope = targetScope,
                Formula = null,
                ExpectedFormula = formula ?? string.Empty
            });
        }

        plan.Entries.Add(new MapPlanEntry
        {
            Source = mapping.Source!,
            Target = targetRef,
            SourceName = source.Definition.Name,
            TargetName = targetName,
            Scope = targetScope,
            Storage = storage,
            // The apply routes every formula-bearing entry through SetFormula;
            // how the formula was derived (verbatim or repointed) lives in the
            // preview warnings.
            Mode = mode == "formula_repointed" ? "formula" : mode,
            FormulaToApply = formula,
            TypeNames = TypeNameSet(types),
            CreateTarget = true,
            TargetIsInstance = targetIsInstance,
            TargetGroup = mapping.TargetGroup
        });

        plan.Creates.Add(new FamilyMapCreateState
        {
            Name = targetName,
            Scope = targetScope,
            Spec = AgentFamilySpecs.SpecName(source.Definition)
        });

        // Creating the parameter is itself a change, so the unit can never preview
        // as skipped; the per-type writes (values) or the formula are counted on top.
        plan.ChangeCount++;
        if (mode is "formula" or "formula_repointed")
            plan.ChangeCount++;

        foreach (var type in types)
        {
            ct.ThrowIfCancellationRequested();
            var sourceValue = FamilyValueSnapshot.ReadFamilyType(type, source).ToRaw();
            AddState(expectedByType, type.Name, targetName, targetScope, storage, sourceValue);
            AddState(
                actualByType,
                type.Name,
                targetName,
                targetScope,
                storage,
                "target parameter will be created");

            if (mode == "values"
                && (source.StorageType != StorageType.String || !string.IsNullOrEmpty(sourceValue)))
            {
                plan.ChangeCount++;
            }
        }

        return null;
    }

    /// <summary>How a formula result can participate in arithmetic across a
    /// spec mismatch.</summary>
    private enum FormulaArithmetic
    {
        Numeric,
        UnitTyped,
        NonArithmetic
    }

    /// <summary>The honest preview warning for a values-mode mapping whose
    /// source is formula-driven (live migration run: the model chose values for
    /// every computed field calling it "a snapshot for future stages" — the
    /// duplicates never recalculated). The skill prefers formula_repointed for
    /// exactly these pairs: it re-authors the formula over the target names and
    /// works with createTarget in the SAME job; the lookup tables live in the
    /// family document and are never touched by the mapping.</summary>
    private static string FormulaSnapshotWarning(string label, string sourceName) =>
        label + "source '" + sourceName + "' is FORMULA-DRIVEN — mode=values copies a snapshot, so the " +
        "duplicate will NOT recalculate on type changes. [Action: use mode=formula_repointed for this " +
        "pair to carry the formula (it works with createTarget in the same job), or keep values knowingly]";

    /// <summary>
    /// Builds the formula for mode=formula_repointed: the source formula with
    /// every mapped source name rewritten to its target name (live v18 — the
    /// migration duplicates must be driven by the SAME formulas, not chained
    /// to the sources). A spec mismatch is closed with the Autodesk ×1/÷1
    /// unit trick via mapping.formulaUnit; anything the trick cannot do is an
    /// honest refusal with the next action. Self-references are left as-is:
    /// replacing them would make the target circular, and following the old
    /// parameter is hybrid-safe.
    /// </summary>
    private static string? BuildRepointedFormula(
        string label,
        MapFamilyMappingSpec mapping,
        FamilyParameter source,
        FamilyParameter? target,
        IReadOnlyList<KeyValuePair<string, string>> repointPairs,
        IReadOnlyList<string> protectedSources,
        IReadOnlyList<string> familyParameterNames,
        List<string> warnings,
        out string formula)
    {
        formula = source.Formula ?? string.Empty;

        // The mapping's own source→target pair must not be rewritten: a
        // formula referencing its own parameter would become self-circular.
        var ownName = source.Definition.Name;
        var targetName = target?.Definition.Name ?? mapping.Target!.Name!.Trim();
        var pairsForThis = repointPairs
            .Where(pair => !string.Equals(pair.Key, ownName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        formula = AgentFormulaRepointer.Repoint(formula, pairsForThis, out var replaced);
        if (replaced.Count > 0)
        {
            var replacements = pairsForThis
                .Where(pair => replaced.Contains(pair.Key, StringComparer.Ordinal))
                .Select(pair => pair.Key + "→" + pair.Value);
            warnings.Add(label + "formula repointed: " + string.Join(", ", replacements) + ".");
        }
        else
        {
            warnings.Add(label + "formula kept as-is: no mapped source references inside.");
        }

        // Wave 10: the repointed formula may introduce bracket-requiring names
        // (a hyphenated target) or carry bare operator-character references —
        // wrap them instead of letting Revit reject the string ([name] is
        // Autodesk's documented escape; the wave-9 rejection forced the live
        // model to split lookup-key jobs by hand).
        formula = AgentFormulaRepointer.WrapBracketedReferences(
            formula, familyParameterNames, out var bracketWrapped);
        if (bracketWrapped.Count > 0)
        {
            warnings.Add(
                label + "formula reference(s) " + string.Join(", ", bracketWrapped) +
                " auto-wrapped in square brackets — Revit parses operator characters in a name " +
                "as arithmetic unless the name is bracketed.");
        }

        // The bridge to the future source removal: every family parameter the
        // final formula still references is a live dependency the operator
        // must know about (live feedback: the report carried no per-unit
        // "target depends on source X" line). formulaProtect references are
        // INTENTIONAL bridges (wave 9) and get their own honest wording.
        var finalFormula = formula;
        var bridged = familyParameterNames
            .Where(name => !string.Equals(name, ownName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase)
                && AgentFormulaRepointer.ReferencesParameter(finalFormula, name))
            .Take(4)
            .ToList();
        var bridgedProtectedSet = new HashSet<string>(protectedSources, StringComparer.OrdinalIgnoreCase);
        var bridgedProtected = bridged
            .Where(bridgedProtectedSet.Contains)
            .ToList();
        var bridgedOther = bridged
            .Where(name => !bridgedProtectedSet.Contains(name))
            .ToList();
        if (bridgedProtected.Count > 0)
        {
            warnings.Add(
                label + "the target formula intentionally keeps reading the protected source(s): " +
                string.Join(", ", bridgedProtected) + " (formulaProtect — the hybrid duplicate " +
                "follows the original until the removal stage; deleting that source later removes " +
                "the formula with it, so the removal stage must re-author these formulas).");
        }

        if (bridgedOther.Count > 0)
        {
            warnings.Add(
                label + "the target formula still references unmapped parameter(s): " +
                string.Join(", ", bridgedOther) + " — the duplicate follows them until they are " +
                "removed (keep the sources or remap them before deleting).");
        }

        if (AgentFormulaRepointer.ReferencesParameter(formula, ownName))
        {
            warnings.Add(
                label + "the formula still references its own source '" + ownName +
                "' — left as-is to keep it valid (the value follows the old parameter until " +
                "it is removed; Revit then keeps the last computed value).");
        }

        if (target is not null && !AgentFamilySpecs.SameSpec(source.Definition, target.Definition))
        {
            var sourceKind = ClassifySpec(AgentFamilySpecs.SpecName(source.Definition));
            var targetKind = ClassifySpec(AgentFamilySpecs.SpecName(target.Definition));
            if (sourceKind == FormulaArithmetic.NonArithmetic || targetKind == FormulaArithmetic.NonArithmetic)
            {
                return label + "the target spec differs from the source (text/boolean/material take " +
                       "no arithmetic), so the formula cannot be re-authored automatically. " +
                       "[Action: use mode=values to transfer the computed values instead]";
            }

            if (sourceKind == FormulaArithmetic.UnitTyped && targetKind == FormulaArithmetic.Numeric)
            {
                var stripError = WrapByUnit(label, mapping, formula, addUnits: false, warnings, out var stripped);
                if (stripError is not null)
                {
                    return stripError;
                }

                formula = stripped;
            }
            else if (sourceKind == FormulaArithmetic.Numeric && targetKind == FormulaArithmetic.UnitTyped)
            {
                var addError = WrapByUnit(label, mapping, formula, addUnits: true, warnings, out var added);
                if (addError is not null)
                {
                    return addError;
                }

                formula = added;
            }
            else
            {
                return label + "the target spec differs from the source in dimension (e.g. Length → " +
                       "Area); one ×1/÷1 wrap cannot convert that. [Action: pick a same-spec target, " +
                       "or use mode=values]";
            }
        }

        return null;
    }

    /// <summary>
    /// The Autodesk unit trick with an explicit constant (a bare 1 makes Revit
    /// guess the units — developer guide "Formulas and Constants"): a
    /// dimensioned formula wrapped as "(F) / 1 mm" yields a bare number of
    /// millimetres; a bare number wrapped as "(F) * 1 mm" yields a length.
    /// </summary>
    private static string? WrapByUnit(
        string label,
        MapFamilyMappingSpec mapping,
        string formula,
        bool addUnits,
        List<string> warnings,
        out string wrapped)
    {
        var unit = mapping.FormulaUnit?.Trim() ?? string.Empty;
        if (unit.Length == 0)
        {
            wrapped = formula;
            return label + "the target spec differs from the source: the formula needs a unit wrap. " +
                   "[Action: pass formulaUnit on this mapping — e.g. formulaUnit:\"mm\" wraps the " +
                   "formula as '(F) / 1 mm' (a number of millimetres) or '(F) * 1 mm' (a length)]";
        }

        if (!AgentFormulaRepointer.IsValidUnitToken(unit))
        {
            wrapped = formula;
            return label + "formulaUnit '" + unit + "' is not a usable unit constant. " +
                   "[Action: use a Revit unit symbol like mm, m, m2, kg, MPa, °C]";
        }

        wrapped = AgentFormulaRepointer.WrapWithUnit(formula, unit, addUnits);
        warnings.Add(
            label + "unit wrap applied: the formula is now '" + wrapped + "' — check that the " +
            "numeric meaning of the unit (" + unit + ") matches the customer's intent.");
        return null;
    }

    private static FormulaArithmetic ClassifySpec(string specName) =>
        specName is "number" or "integer"
            ? FormulaArithmetic.Numeric
            : specName is "text" or "yesno" or "material" or "unknown"
                ? FormulaArithmetic.NonArithmetic
                : FormulaArithmetic.UnitTyped;

    /// <summary>
    /// Shared pre-gate for every formula-bearing mapping (live v18: Revit
    /// refused a vendor-parameter reference as a formula at APPLY time — 34
    /// previewed units failed for nothing). Formula-hostile specs
    /// (material/yesno/integer — Autodesk documents that material parameters
    /// take no formulas) fail with the values action before any apply cycle.
    /// Operator-character references no longer fail here: wave 10 wraps them
    /// in square brackets upstream (BuildRepointedFormula), Autodesk's
    /// documented escape, so a hyphenated name is a working reference — the
    /// manual 3a/3b job split of live run 4 stays dead.
    /// </summary>
    private static string? ValidateFormulaWritability(
        string label,
        RevitFamilyManager manager,
        FamilyParameter source,
        Autodesk.Revit.DB.Definition? targetDefinition,
        string formula)
    {
        var hostSpec = AgentFamilySpecs.SpecName(targetDefinition ?? source.Definition);
        if (hostSpec is "material" or "yesno" or "integer")
        {
            return label + "the parameter spec '" + hostSpec + "' takes no formulas. " +
                   "[Action: use mode=values for this mapping]";
        }

        return null;
    }
}
