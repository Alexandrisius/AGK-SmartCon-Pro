using System.Runtime.CompilerServices;
using System.Text.Json;
using Autodesk.Revit.DB;
using SmartCon.Core.Models.Agent;
using SmartCon.Revit.Agent.Tools.Families;

namespace SmartCon.Revit.Agent.Tools.Write;

/// <summary>
/// Часть <c>undo_last</c>, отвечающая за откат изменений семейств. Инструменты редактирования семейств
/// записывают один <c>ChangeItem</c> (<c>ParameterName = "family"</c>) с JSON-планом в <c>OldValue</c>
/// и именем семейства в <c>NewValue</c>. Откат выполняется в транзакции редактора семейств после проектной
/// транзакции (так как <c>EditFamily</c>/<c>LoadFamily</c> запрещены внутри открытой транзакции проекта),
/// с фолбэком на резервный <c>.rfa</c> для устаревших записей.
/// </summary>
public sealed partial class UndoLastTool
{
    private static readonly ConditionalWeakTable<WriteOutcome, List<FamilyRestore>> PendingFamilyRestores =
        new();

    /// <summary>Возвращает <c>true</c>, если для данного исхода отката накоплены операции над семействами.</summary>
    internal static bool HasPendingFamilyRestores(WriteOutcome outcome) =>
        PendingFamilyRestores.TryGetValue(outcome, out var list) && list.Count > 0;

    /// <summary>Ставит запись семейства в очередь отложенного восстановления после проектной транзакции.</summary>
    private static void RegisterFamilyRestore(WriteOutcome outcome, ChangeItem item)
    {
        var list = PendingFamilyRestores.GetOrCreateValue(outcome);
        list.Add(new FamilyRestore
        {
            Payload = item.OldValue,
            FamilyName = item.NewValue
        });
    }

    /// <summary>
    /// Выполняет предпросмотр и фактический откат накопленных изменений семейств
    /// после проектной транзакции с учётом флага <c>force</c>.
    /// </summary>
    protected override void AfterTransaction(
        Document document,
        JsonElement args,
        bool dryRun,
        WriteOutcome outcome,
        CancellationToken ct)
    {
        if (!PendingFamilyRestores.TryGetValue(outcome, out var restores) || restores.Count == 0)
            return;

        PendingFamilyRestores.Remove(outcome);
        var force = AgentJson.GetBool(args, "force", false);

        foreach (var restore in restores)
        {
            ct.ThrowIfCancellationRequested();

            var plan = FamilyUndoPlan.Parse(restore.Payload);
            var report = new WriteItemReport
            {
                Name = restore.FamilyName,
                OldValue = plan?.BackupPath ?? restore.Payload
            };

            if (plan is not null && plan.Ops.Count > 0)
            {
                if (dryRun)
                {
                    PreviewPlan(document, plan, force, outcome, report, ct);
                    continue;
                }

                ApplyPlan(document, plan, force, outcome, report, ct);
                continue;
            }

            RestoreFromBackup(document, restore, outcome, report, dryRun);
        }

        if (dryRun)
        {
            outcome.AffectedCount = outcome.Batch.Changed.Count;
            outcome.ModelChanged = false;
            if (outcome.Batch.Failed.Count > 0)
            {
                FinalizeFailedFamilySet(outcome);
                return;
            }

            if (outcome.AffectedCount == 0)
            {
                outcome.RollBackChangeSetId = null;
                outcome.Success = false;
                outcome.ErrorCode ??= "nothing_to_undo";
                outcome.Message ??=
                    "Nothing would be reverted; the model already matches the recorded " +
                    "previous state. The change set stays applied (dry run).";
            }

            return;
        }

        // При любом количестве неудачных элементов сэт не закрываем, чтобы остался доступным для повторного отката.
        if (outcome.Batch.Failed.Count > 0)
        {
            FinalizeFailedFamilySet(outcome);
            return;
        }

        // Если ни проектные, ни семейные операции ничего не изменили — закрываем пустой сэт с кодом nothing_to_undo.
        if (outcome.AffectedCount == 0 && outcome.Batch.Changed.Count == 0)
        {
            outcome.Success = false;
            outcome.ErrorCode ??= "nothing_to_undo";
            outcome.Message ??=
                "Nothing was reverted; the model already matches the recorded " +
                "previous state. The change set was closed.";
        }
    }

    /// <summary>
    /// Приводит итоговый код и сообщение сэта в согласованное состояние, если после конфликта
    /// первого семейства в том же сэте другое семейство изменило модель или упало с иной ошибкой.
    /// </summary>
    private static void FinalizeFailedFamilySet(WriteOutcome outcome)
    {
        outcome.RollBackChangeSetId = null;
        outcome.Success = false;

        var hasAppliedOrNonConflict = outcome.AffectedCount > 0
                                      || outcome.Batch.Changed.Count > 0
                                      || outcome.Batch.Failed.Any(item =>
                                          !string.Equals(item.ErrorCode, "undo_conflict", StringComparison.Ordinal));
        if (hasAppliedOrNonConflict
            && string.Equals(outcome.ErrorCode, "undo_conflict", StringComparison.Ordinal))
        {
            outcome.ErrorCode = "family_undo_partial";
            outcome.Message = null;
        }
    }

    /// <summary>
    /// Выполняет dry-run предпросмотр плана отката семейства: проверяет наличие семейства в проекте,
    /// а вне открытой проектной транзакции — также конфликты и уже откаченные операции в режиме чтения.
    /// </summary>
    private void PreviewPlan(
        Document projectDoc,
        FamilyUndoPlan plan,
        bool force,
        WriteOutcome outcome,
        WriteItemReport report,
        CancellationToken ct)
    {
        report.Detail = DescribeOps(plan.Ops);
        var family = ResolveFamilyByName(projectDoc, plan.FamilyName);
        if (family is null)
        {
            report.ErrorCode = "family_not_found";
            report.Reason = "The family '" + plan.FamilyName +
                            "' is no longer loaded, so its operations cannot be reverted.";
            outcome.Batch.Failed.Add(report);
            outcome.Success = false;
            outcome.ErrorCode ??= "family_not_found";
            return;
        }

        // Внутри undo_until(dryRun:true) открыта откатываемая проектная транзакция (IsModifiable == true),
        // в которой Revit API запрещает вызывать EditFamily. В undo_last(dryRun:true) транзакция уже откачена.
        if (projectDoc.IsModifiable)
        {
            report.NewValue = "would revert " + plan.Ops.Count + " family operation(s)";
            report.Sections = plan.Ops.Select(op => new SectionReport
            {
                Section = (op.Kind ?? "operation") + ":" + (op.Parameter ?? string.Empty),
                Status = "would_revert"
            }).ToList();
            outcome.Batch.Changed.Add(report);
            return;
        }

        Document? familyDoc = null;
        var wouldRevert = 0;
        var conflicts = 0;
        var problems = new List<string>();
        var sections = new List<SectionReport>(plan.Ops.Count);

        try
        {
            using (AgentFamilyDialogSuppressor.BeginSafe(Context))
            {
                familyDoc = projectDoc.EditFamily(family);
            }

            if (familyDoc is null)
                throw new InvalidOperationException("Revit did not return a family document.");

            var manager = familyDoc.FamilyManager;
            for (var index = plan.Ops.Count - 1; index >= 0; index--)
            {
                ct.ThrowIfCancellationRequested();
                var op = plan.Ops[index];
                var ok = TryProcessFamilyOperation(
                    manager,
                    op,
                    dryRun: true,
                    force,
                    out var willChange,
                    out var isConflict,
                    out var problem);
                sections.Add(new SectionReport
                {
                    Section = (op.Kind ?? "operation") + ":" + (op.Parameter ?? string.Empty),
                    Status = !ok
                        ? (isConflict ? "conflict" : "failed")
                        : willChange ? "would_revert" : "already_restored"
                });
                if (ok)
                {
                    if (willChange)
                        wouldRevert++;
                }
                else if (!string.IsNullOrEmpty(problem))
                {
                    problems.Add(problem!);
                    if (isConflict)
                        conflicts++;
                }
            }
        }
        catch (Exception ex)
        {
            report.ErrorCode = "family_restore_failed";
            report.Reason = "The family preview failed: " + ex.GetType().Name + ": " + ex.Message;
            outcome.Batch.Failed.Add(report);
            outcome.Success = false;
            outcome.ErrorCode ??= "family_restore_failed";
            return;
        }
        finally
        {
            if (familyDoc is not null && familyDoc.IsValidObject)
                AgentFamilyDocCloser.Close(familyDoc);
        }

        report.Sections = sections;
        if (problems.Count > 0)
        {
            RecordPlanProblems(report, problems, wouldRevert, conflicts, outcome);
            return;
        }

        if (wouldRevert == 0)
        {
            report.ErrorCode = "nothing_to_undo";
            report.Reason = "The family already matches the recorded previous state.";
            outcome.Batch.Skipped.Add(report);
            return;
        }

        report.NewValue = "would revert " + wouldRevert + " family operation(s)";
        outcome.Batch.Changed.Add(report);
    }

    /// <summary>Открывает семейство и применяет план отката операций с проверкой конфликтов при <c>!force</c>.</summary>
    private void ApplyPlan(
        Document projectDoc,
        FamilyUndoPlan plan,
        bool force,
        WriteOutcome outcome,
        WriteItemReport report,
        CancellationToken ct)
    {
        report.Detail = DescribeOps(plan.Ops);
        var family = ResolveFamilyByName(projectDoc, plan.FamilyName);
        if (family is null)
        {
            report.ErrorCode = "family_not_found";
            report.Reason = "The family '" + plan.FamilyName +
                            "' is no longer loaded, so its operations cannot be reverted.";
            outcome.Batch.Failed.Add(report);
            outcome.Success = false;
            outcome.ErrorCode ??= "family_not_found";
            return;
        }

        Document? familyDoc = null;
        var applied = 0;
        var conflicts = 0;
        var problems = new List<string>();

        try
        {
            using (var dialogs = AgentFamilyDialogSuppressor.BeginSafe(Context))
            {
                familyDoc = projectDoc.EditFamily(family);
                if (dialogs is not null)
                {
                    foreach (var dialog in dialogs.Suppressed)
                    {
                        outcome.Warnings.Add(
                            "Revit dialog auto-dismissed while opening family for undo: '" +
                            dialog.DialogId + "' (" + dialog.Answer + ").");
                    }
                }
            }

            if (familyDoc is null)
                throw new InvalidOperationException("Revit did not return a family document.");

            using var transaction = new Transaction(familyDoc, "SmartCon undo family");
            var started = false;
            try
            {
                transaction.Start();
                started = true;
                var manager = familyDoc.FamilyManager;
                var originalType = manager.CurrentType;

                for (var index = plan.Ops.Count - 1; index >= 0; index--)
                {
                    ct.ThrowIfCancellationRequested();
                    if (TryProcessFamilyOperation(
                            manager,
                            plan.Ops[index],
                            dryRun: false,
                            force,
                            out var changed,
                            out var isConflict,
                            out var problem))
                    {
                        if (changed)
                            applied++;
                    }
                    else if (!string.IsNullOrEmpty(problem))
                    {
                        problems.Add(problem!);
                        if (isConflict)
                            conflicts++;
                    }
                }

                if (originalType is not null)
                {
                    try
                    {
                        manager.CurrentType = originalType;
                    }
                    catch (Exception)
                    {
                        // Исходный типоразмер мог быть удалён самим откатом.
                    }
                }

                var commitStatus = transaction.Commit();
                started = false;
                if (commitStatus != TransactionStatus.Committed)
                {
                    throw new InvalidOperationException(
                        "Revit did not commit the undo transaction (" + commitStatus +
                        "); the family was not restored.");
                }
            }
            catch (Exception)
            {
                if (started && transaction.HasStarted())
                    transaction.RollBack();
                throw;
            }

            // Перезагружаем семейство только при наличии фактических изменений и с единым подавлением диалогов.
            if (applied > 0)
            {
                AgentFamilyBackupRestorer.LoadEditedFamily(
                    familyDoc, projectDoc, Context, outcome.Warnings);
            }
        }
        catch (Exception ex)
        {
            report.ErrorCode = "family_restore_failed";
            report.Reason = "The family operations could not be reverted: " +
                            ex.GetType().Name + ": " + ex.Message;
            outcome.Batch.Failed.Add(report);
            outcome.Success = false;
            outcome.ErrorCode ??= "family_restore_failed";
            return;
        }
        finally
        {
            if (familyDoc is not null && familyDoc.IsValidObject)
                AgentFamilyDocCloser.Close(familyDoc);
        }

        if (applied > 0)
        {
            report.NewValue = "reverted " + applied + " family operation(s)";
            outcome.Batch.Changed.Add(report);
            outcome.AffectedCount += applied;
            outcome.ModelChanged = true;
        }

        if (problems.Count > 0)
        {
            RecordPlanProblems(
                new WriteItemReport { Name = report.Name },
                problems,
                applied,
                conflicts,
                outcome);
            return;
        }

        if (applied == 0)
        {
            report.ErrorCode = "nothing_to_undo";
            report.Reason = "The family already matches the recorded previous state.";
            outcome.Batch.Skipped.Add(report);
        }
    }

    /// <summary>Регистрирует ошибки или конфликты плана отката семейства в итоговом отчёте сэта.</summary>
    private static void RecordPlanProblems(
        WriteItemReport problemReport,
        List<string> problems,
        int appliedOrWouldRevert,
        int conflicts,
        WriteOutcome outcome)
    {
        var onlyConflictsInFamily = appliedOrWouldRevert == 0 && conflicts == problems.Count;
        var entireSetConflictsOnly = onlyConflictsInFamily
                                     && outcome.AffectedCount == 0
                                     && outcome.Batch.Changed.Count == 0
                                     && outcome.Batch.Failed.Count == 0;
        var itemErrorCode = onlyConflictsInFamily ? "undo_conflict" : "family_undo_partial";

        problemReport.ErrorCode = itemErrorCode;
        problemReport.Reason = string.Join("; ", problems);
        outcome.Batch.Failed.Add(problemReport);
        outcome.Success = false;
        outcome.ErrorCode = entireSetConflictsOnly
            ? (outcome.ErrorCode ?? "undo_conflict")
            : (outcome.AffectedCount > 0 || outcome.Batch.Changed.Count > 0
                ? "family_undo_partial"
                : outcome.ErrorCode ?? itemErrorCode);

        if (entireSetConflictsOnly && string.IsNullOrEmpty(outcome.Message))
        {
            outcome.Message =
                "Nothing could be reverted: the recorded family values or formulas were " +
                "modified after the operation. Pass force=true to restore them anyway.";
        }

        // При частичном откате или конфликте оставляем change set открытым для повторного вызова (или force).
        outcome.RollBackChangeSetId = null;
    }

    /// <summary>Выполняет откат или формирует dry-run отчёт восстановления семейства из резервной <c>.rfa</c>-копии.</summary>
    private void RestoreFromBackup(
        Document document,
        FamilyRestore restore,
        WriteOutcome outcome,
        WriteItemReport report,
        bool dryRun)
    {
        var backupPath = report.OldValue;
        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
        {
            report.ErrorCode = "backup_unavailable";
            report.Reason =
                "Neither an undo plan nor a family backup is available for '" +
                restore.FamilyName + "'.";
            outcome.Batch.Failed.Add(report);
            outcome.Success = false;
            outcome.ErrorCode ??= "backup_unavailable";
            return;
        }

        if (!string.Equals(
                Path.GetExtension(backupPath),
                ".rfa",
                StringComparison.OrdinalIgnoreCase))
        {
            report.ErrorCode = "backup_unavailable";
            report.Reason = "The recorded backup path is not a .rfa family file.";
            outcome.Batch.Failed.Add(report);
            outcome.Success = false;
            outcome.ErrorCode ??= "backup_unavailable";
            return;
        }

        if (dryRun)
        {
            report.NewValue = "would restore from backup";
            outcome.Batch.Changed.Add(report);
            return;
        }

        try
        {
            // Восстанавливаем семейство из резервного .rfa через общий helper с подавлением диалогов и предупреждений.
            AgentFamilyBackupRestorer.RestoreFromBackupFile(
                document,
                backupPath!,
                restore.FamilyName,
                Transactions,
                Context,
                outcome.Warnings);

            report.NewValue = "restored from backup";
            outcome.Batch.Changed.Add(report);
            outcome.AffectedCount++;
            outcome.ModelChanged = true;
        }
        catch (Exception ex)
        {
            report.ErrorCode = "family_restore_failed";
            report.Reason = "The family could not be restored from the backup: " +
                            ex.GetType().Name + ": " + ex.Message;
            outcome.Batch.Failed.Add(report);
            outcome.Success = false;
            outcome.ErrorCode ??= "family_restore_failed";
        }
    }

    /// <summary>Ожидаемая операция восстановления одного семейства из очереди после транзакции.</summary>
    private sealed class FamilyRestore
    {
        public string? Payload { get; init; }

        public string? FamilyName { get; init; }
    }
}
