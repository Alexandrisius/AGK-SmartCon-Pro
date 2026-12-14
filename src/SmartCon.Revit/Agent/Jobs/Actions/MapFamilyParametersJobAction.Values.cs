using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;
using RevitFamilyManager = Autodesk.Revit.DB.FamilyManager;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Revit.Agent.Tools.Families;
using SmartCon.Revit.Agent.Tools.Write;

namespace SmartCon.Revit.Agent.Jobs.Actions;

/// <summary>
/// Value-mapping half of the family job action: the read-only preview, the
/// family-document transaction and the type-major apply.
/// </summary>
public sealed partial class MapFamilyParametersJobAction
{
    public override JobUnitPreview Preview(JobActionContext context, JobUnit unit)
    {
        var args = Parse<MapFamilyUnitArgs>(unit.ArgsJson);
        if (args is null)
        {
            return Fail(JobErrorCodes.InvalidSpec, "Unit arguments are unreadable. [Action: run the preview again]");
        }

        if (args.Error is not null)
        {
            return Fail(FamilyMappingInvalid, args.Error!);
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

            var plan = BuildPlan(
                session.FamilyDoc,
                session.FamilyDoc.FamilyManager,
                args.Mappings,
                context.CancellationToken,
                out var error);
            if (plan is null)
            {
                return Fail(FamilyMappingInvalid, error!);
            }

            // Read-only проверка createTarget против активного ФОП уже на этапе Preview, чтобы коллизия
            // типа данных или GUID не откладывалась до Apply.
            var createTargetConflict = ValidateCreateTargetDefinitions(
                session.FamilyDoc.FamilyManager,
                context.Document,
                plan);
            if (createTargetConflict is not null)
            {
                return Fail(createTargetConflict.Code, createTargetConflict.Detail);
            }

            // Пробная проверка формул в откатываемой транзакции документа семейства (I-03b),
            // чтобы синтаксические/единичные ошибки Revit (Invalid formula string) обнаруживались уже на Preview с именем параметра и формулой.
            var formulaProbeError = ProbeFormulasInRollbackTransaction(
                session.FamilyDoc,
                context.Document,
                plan,
                context.CancellationToken);
            if (formulaProbeError is not null)
            {
                return Fail(FamilyMappingInvalid, formulaProbeError);
            }

            var previewWarnings = new List<string>(plan.Warnings);
            // Предупреждаем на Preview, если createTarget перезапишет проектные значения или вызовет конфликт scope.
            var previewCreateSpecs = BuildCreateTargetPreservedSpecs(context.Document, plan);
            if (previewCreateSpecs.Count > 0)
            {
                var snap = FamilyProjectValuePreserver.Capture(context.Document, family, previewCreateSpecs);
                foreach (var warn in snap.OverwriteWarnings.Concat(snap.ScopeConflictWarnings).Distinct(StringComparer.Ordinal))
                    previewWarnings.Add(warn);
            }

            if (plan.Entries.Any(entry => entry.Scope == "instance"))
            {
                previewWarnings.Add(
                    "Instance-scope targets become family-type defaults and are not verifiable from the " +
                    "project after load-back.");
            }

            return new JobUnitPreview
            {
                Skipped = plan.ChangeCount == 0,
                // skippedByReason must not fall back to "already_matches" when
                // the real cause is a mapping skip (live v18 wave 9 — the
                // honest reason lived only in the warnings). Wave 10: the
                // wording covers ALL four skip paths (missing source, missing
                // target, createTarget failure, nothing to repoint) — run 5's
                // "source missing" text lied for a missing TARGET.
                SkipReason = plan.ChangeCount == 0
                    ? plan.SkippedMappings > 0
                        ? plan.SkippedMappings +
                          " mapping(s) skipped in this family — see the unit warnings for the per-mapping " +
                          "reason (missing source/target or nothing to repoint)"
                        : "already at the target values"
                    : null,
                ExpectedJson = Json(plan.Expected),
                ActualJson = Json(plan.Actual),
                UndoJson = Json(new FamilyMapUndoPlan
                {
                    FamilyName = session.FamilyName,
                    BackupPath = null,
                    Ops = plan.UndoOps
                }),
                Label = session.FamilyName,
                Warnings = previewWarnings,
                FormulaDrivenSources = plan.FormulaDrivenSources
            };
        }
        finally
        {
            session?.Dispose();
        }
    }

    public override JobUnitApply Apply(
        JobActionContext context,
        JobUnit unit,
        JobUnitPreview preview,
        int attempt,
        Action<string>? persistUndo)
    {
        var args = Parse<MapFamilyUnitArgs>(unit.ArgsJson);
        if (args is null)
        {
            return ApplyFail(
                JobErrorCodes.InvalidSpec,
                "Unit arguments are unreadable. [Action: run the preview again]");
        }

        if (args.Error is not null)
        {
            return ApplyFail(FamilyMappingInvalid, args.Error!);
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

            var plan = BuildPlan(
                session.FamilyDoc,
                session.FamilyDoc.FamilyManager,
                args.Mappings,
                context.CancellationToken,
                out var error);
            if (plan is null)
            {
                return ApplyFail(FamilyMappingInvalid, error!);
            }

            if (plan.ChangeCount == 0)
            {
                return new JobUnitApply
                {
                    Success = true,
                    Skipped = true,
                    ExpectedJson = Json(plan.Expected),
                    UndoJson = preview.UndoJson
                };
            }

            var undo = new FamilyMapUndoPlan
            {
                FamilyName = session.FamilyName,
                BackupPath = backupPath,
                Ops = plan.UndoOps
            };

            // J-04: the crash anchor (backup path + old values) must be durable before the first write.
            persistUndo?.Invoke(Json(undo));

            // Surfaced in the unit result: createTarget definitions are written to the
            // shared parameter file, which the job undo cannot revert. Skipped
            // mappings (skipIfSourceMissing) ride the same list.
            var applyWarnings = new List<string>(plan.Warnings);
            var applyCreateSpecs = BuildCreateTargetPreservedSpecs(context.Document, plan);
            if (applyCreateSpecs.Count > 0)
            {
                var snap = FamilyProjectValuePreserver.Capture(context.Document, familyForEdit, applyCreateSpecs);
                foreach (var warn in snap.OverwriteWarnings.Concat(snap.ScopeConflictWarnings).Distinct(StringComparer.Ordinal))
                    applyWarnings.Add(warn);
            }

            using var transaction = new Transaction(session.FamilyDoc, "SmartCon job: map_family_parameters");
            var started = false;
            try
            {
                transaction.Start();
                started = true;

                var applyError = ApplyPlan(
                    session.FamilyDoc.FamilyManager,
                    context.Document,
                    plan,
                    applyWarnings,
                    context.CancellationToken);
                if (applyError is not null)
                {
                    if (transaction.HasStarted())
                        transaction.RollBack();

                    started = false;
                    return ApplyFail(applyError.Code, applyError.Detail);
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
                    JobErrorCodes.ItemFailed,
                    "The family transaction was rolled back (" + ex.GetType().Name + ": " + ex.Message +
                    "); nothing was changed. [Action: run the preview again]");
            }

            if (!session.TryLoadBack(outcome))
            {
                return ApplyFail(FamilyJobOutcome.CodeOf(outcome), FamilyJobOutcome.Describe(outcome));
            }

            applyWarnings.AddRange(session.FailureWarnings());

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

            return new JobUnitApply
            {
                Success = true,
                ExpectedJson = Json(plan.Expected),
                UndoJson = finalJson,
                Warnings = applyWarnings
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

    private static PlanApplyError? ApplyPlan(
        RevitFamilyManager manager,
        Document projectDoc,
        FamilyMapPlan plan,
        List<string> warnings,
        CancellationToken ct)
    {
        var originalType = manager.CurrentType;
        // Pass 1 — create every createTarget parameter before anything else:
        // a repointed formula may reference a target created by ANOTHER
        // mapping (Наименование краткое = Код изделия), so creation order in
        // the mapping list must not matter (live v18). The per-entry creates
        // below become no-ops after this pass.
        foreach (var entry in plan.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!entry.CreateTarget || FindParameter(manager, entry.Target) is not null)
            {
                continue;
            }

            var createError = EnsureSharedTargetParameter(manager, projectDoc, entry, warnings);
            if (createError is not null)
            {
                return createError;
            }
        }
        try
        {
            foreach (var entry in plan.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Mode == "formula")
                {
                    var formulaTarget = FindParameter(manager, entry.Target);
                    if (formulaTarget is null && entry.CreateTarget)
                    {
                        // createTarget + formula is one job: the parameter is
                        // created here, then the source formula is copied to it.
                        var createError = EnsureSharedTargetParameter(manager, projectDoc, entry, warnings);
                        if (createError is not null)
                            return createError;

                        formulaTarget = FindParameter(manager, entry.Target);
                    }

                    if (formulaTarget is null)
                    {
                        return ItemFailed(MissingTargetError(entry.TargetName));
                    }

                    try
                    {
                        manager.SetFormula(formulaTarget, entry.FormulaToApply);
                    }
                    catch (Exception formulaEx)
                    {
                        return ItemFailed(
                            "Formula rejected for target '" + entry.TargetName + "' (from source '" +
                            entry.SourceName + "'), formula=\"" + (entry.FormulaToApply ?? string.Empty) +
                            "\": " + formulaEx.GetType().Name + ": " + formulaEx.Message +
                            " [Action: fix the formula/unit or pass formulaSnapshot:true ONLY on this mapping]");
                    }

                    continue;
                }

                if (entry.CreateTarget && FindParameter(manager, entry.Target) is null)
                {
                    var createError = EnsureSharedTargetParameter(manager, projectDoc, entry, warnings);
                    if (createError is not null)
                    {
                        return createError;
                    }
                }

                if (!entry.ClearTargetFormula)
                {
                    continue;
                }

                var clearTarget = FindParameter(manager, entry.Target);
                if (clearTarget is null)
                {
                    return ItemFailed(MissingTargetError(entry.TargetName));
                }

                try
                {
                    manager.SetFormula(clearTarget, null);
                }
                catch (Exception clearEx)
                {
                    return ItemFailed(
                        "Could not clear formula on target '" + entry.TargetName + "': " +
                        clearEx.GetType().Name + ": " + clearEx.Message);
                }
            }

            foreach (var type in AgentFamilyReader.GetTypes(manager))
            {
                ct.ThrowIfCancellationRequested();
                var switched = false;
                foreach (var entry in plan.Entries)
                {
                    if (entry.Mode != "values" || !entry.TypeNames.Contains(type.Name))
                    {
                        continue;
                    }

                    var source = FindParameter(manager, entry.Source);
                    var target = FindParameter(manager, entry.Target);
                    if (source is null || target is null)
                    {
                        return ItemFailed(
                            "A mapped parameter disappeared while applying. [Action: run the preview again]");
                    }

                    var sourceValue = FamilyValueSnapshot.ReadFamilyType(type, source);
                    var targetValue = FamilyValueSnapshot.ReadFamilyType(type, target);
                    if (AgentFamilyValues.RawEquals(targetValue, sourceValue))
                    {
                        continue;
                    }

                    if (!switched
                        || manager.CurrentType is null
                        || !string.Equals(manager.CurrentType.Name, type.Name, StringComparison.Ordinal))
                    {
                        manager.CurrentType = type;
                        switched = true;
                    }

                    AgentFamilyValues.Set(manager, target, sourceValue);
                }
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ItemFailed(
                "Revit refused to apply the mapping (" + ex.GetType().Name + ": " + ex.Message +
                "). [Action: check the mapping spec and run the preview again]");
        }
        finally
        {
            if (originalType is not null)
            {
                try
                {
                    manager.CurrentType = originalType;
                }
                catch (Exception)
                {
                    // The original type may have been removed by the operation itself.
                }
            }
        }
    }

    /// <summary>
    /// Проверяет применимость всех формульных маппингов через SetFormula внутри откатываемой транзакции документа семейства (I-03b),
    /// возвращая точную ошибку с именем параметра и формулой до этапа Apply.
    /// </summary>
    private static string? ProbeFormulasInRollbackTransaction(
        Document familyDoc,
        Document projectDoc,
        FamilyMapPlan plan,
        CancellationToken ct)
    {
        var hasFormulas = plan.Entries.Any(entry => entry.Mode == "formula");
        if (!hasFormulas)
            return null;

        var manager = familyDoc.FamilyManager;
        using var tx = new Transaction(familyDoc, "SmartCon: preview formula probe");
        tx.Start();
        try
        {
            // Проход 1: добавляем отсутствующие целевые параметры в откатываемую транзакцию без записи в ФОП на диске.
            foreach (var entry in plan.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.CreateTarget && FindProbeTarget(manager, entry) is null)
                {
                    var createError = EnsureProbeTargetParameter(manager, projectDoc, entry);
                    if (createError is not null)
                        return createError.Detail;
                }
            }

            // Проход 2: проверяем SetFormula для каждой формульной записи.
            foreach (var entry in plan.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Mode != "formula")
                    continue;

                var target = FindProbeTarget(manager, entry);
                if (target is null)
                    return MissingTargetError(entry.TargetName);

                try
                {
                    manager.SetFormula(target, entry.FormulaToApply);
                }
                catch (Exception ex)
                {
                    return "Formula rejected on preview for target '" + entry.TargetName + "' (from source '" +
                           entry.SourceName + "'), formula=\"" + (entry.FormulaToApply ?? string.Empty) +
                           "\": " + ex.GetType().Name + ": " + ex.Message +
                           " [Action: fix the formula/unit or pass formulaSnapshot:true ONLY on this mapping]";
                }
            }

            return null;
        }
        finally
        {
            if (tx.HasStarted() && !tx.HasEnded())
                tx.RollBack();
        }
    }

    /// <summary>
    /// Ищет целевой параметр внутри Preview-зонда формул: при createTarget с заданным GUID
    /// допускает fallback-поиск по имени (для временного не-shared параметра, созданного без записи в ФОП).
    /// </summary>
    private static FamilyParameter? FindProbeTarget(RevitFamilyManager manager, MapPlanEntry entry)
    {
        var exact = FindParameter(manager, entry.Target);
        if (exact is not null || !entry.CreateTarget || string.IsNullOrWhiteSpace(entry.Target.SharedParameterGuid))
            return exact;

        return FindParameter(manager, new MapFamilyParameterRef { Name = entry.TargetName, Scope = entry.Target.Scope });
    }
}
