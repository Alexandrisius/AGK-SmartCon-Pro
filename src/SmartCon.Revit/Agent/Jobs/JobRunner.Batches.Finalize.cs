using System.Diagnostics;
using Autodesk.Revit.DB;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Interfaces.Agent;

namespace SmartCon.Revit.Agent.Jobs;

/// <summary>Финализация и пошаговая read-back верификация результатов фоновой задачи.</summary>
public sealed partial class JobRunner
{
    private const double MinFinalizeBudgetMs = 5_000.0;

    /// <summary>
    /// Выполняет финальную read-back верификацию выполненных юнитов с учётом временного бюджета тика
    /// и переводит задачу в итоговое состояние после проверки всех юнитов.
    /// </summary>
    private JobSliceResult FinalizeJob(
        JobRecord job,
        Document document,
        IJobAction action,
        int processed,
        TimeSpan budget,
        long sliceStarted)
    {
        var context = CreateContext(document, job.Spec.DocumentId, job.JobId, job.Spec, dryRun: false);
        var items = Sync(_store.LoadAllItemsAsync(job.JobId, CancellationToken.None));
        var verifyBudget = TimeSpan.FromMilliseconds(Math.Max(budget.TotalMilliseconds, MinFinalizeBudgetMs));
        var verifiedSeqs = GetOrCreateFinalVerifiedSeqs(job.JobId);

        // Защита от ложного завершения: каждый Done/Skipped юнит без ошибки перечитывается
        // повторно перед финализацией, но с ограничением по времени тика (H-22), чтобы UI Revit не подвисал.
        var corrections = new List<JobItemUpdate>();
        var verifiedThisSlice = 0;
        var hitBudget = false;
        var cancelRequested = false;
        foreach (var item in items.Where(item =>
                     item.State is JobItemState.Done or JobItemState.Skipped
                     && string.IsNullOrEmpty(item.ErrorDetail)))
        {
            if (verifiedSeqs.Contains(item.Seq))
                continue;

            if (verifiedThisSlice > 0 && IsOverBudget(sliceStarted, verifyBudget))
            {
                hitBudget = true;
                break;
            }

            if (verifiedThisSlice > 0 && verifiedThisSlice % 16 == 0)
            {
                var latestState = Sync(_store.GetAsync(job.JobId, CancellationToken.None));
                if (latestState?.CancelRequested == true)
                {
                    cancelRequested = true;
                    break;
                }
            }

            var preview = JobJson.Deserialize<JobUnitPreview>(item.PreviewJson);
            if (preview is null)
            {
                verifiedSeqs.Add(item.Seq);
                continue;
            }

            JobUnitVerification verification;
            try
            {
                verification = action.Verify(context, ToUnit(item), preview);
            }
            catch (Exception ex)
            {
                verification = new JobUnitVerification
                {
                    Verified = false,
                    MismatchReason = ex.GetType().Name + ": " + ex.Message
                };
            }

            verifiedSeqs.Add(item.Seq);
            verifiedThisSlice++;

            if (verification.Verified)
            {
                // #432: keep the stored not-verifiable count in step with the final
                // read-back; the state itself stays Done/Skipped.
                if (verification.NotVerifiable != item.NotVerifiable)
                {
                    corrections.Add(new JobItemUpdate
                    {
                        Seq = item.Seq,
                        State = item.State,
                        NotVerifiable = verification.NotVerifiable,
                        ActualJson = verification.ActualJson
                    });
                }
                else if (verification.ActualJson is not null
                         && verification.ActualJson.IndexOf(
                             "formulaTransferred", StringComparison.Ordinal) >= 0)
                {
                    // The formula-transfer proof must reach the report (live v18
                    // wave 7: verified units never persisted the verification
                    // ActualJson, so the formulaTransferred list was invisible;
                    // JobJson is camelCase). NotVerifiable MUST ride along:
                    // JobItemUpdate defaults it to 0 and the update would wipe
                    // the stored count (Completed instead of CompletedUnverified).
                    corrections.Add(new JobItemUpdate
                    {
                        Seq = item.Seq,
                        State = item.State,
                        NotVerifiable = item.NotVerifiable,
                        ActualJson = verification.ActualJson
                    });
                }

                continue;
            }

            corrections.Add(new JobItemUpdate
            {
                Seq = item.Seq,
                State = JobItemState.Mismatch,
                ActualJson = verification.ActualJson,
                ErrorCode = JobErrorCodes.Mismatch,
                ErrorDetail = verification.MismatchReason ?? "final read-back mismatch"
            });
        }

        if (corrections.Count > 0)
        {
            Sync(_store.UpdateItemsAsync(job.JobId, corrections, CancellationToken.None));
            if (!hitBudget && !cancelRequested)
                items = Sync(_store.LoadAllItemsAsync(job.JobId, CancellationToken.None));
        }

        if (hitBudget || cancelRequested)
        {
            if (cancelRequested)
                ClearFinalVerifiedSeqs(job.JobId);
            else
                // Обновляем updated_at задачи, чтобы WarnWhenStalled не срабатывал на длинной верификации.
                Sync(_store.RenewLeaseAsync(job.JobId, DateTime.UtcNow.AddSeconds(60), CancellationToken.None));

            var currentJob = Sync(_store.GetAsync(job.JobId, CancellationToken.None));
            if (currentJob?.CancelRequested == true)
                ClearFinalVerifiedSeqs(job.JobId);

            return new JobSliceResult
            {
                JobId = job.JobId,
                State = cancelRequested || currentJob?.CancelRequested == true
                    ? JobState.Cancelling
                    : JobState.Running,
                HasMoreWork = true,
                ProcessedThisSlice = processed + verifiedThisSlice
            };
        }

        ClearFinalVerifiedSeqs(job.JobId);

        var changed = items.Any(item => item.State is JobItemState.Done or JobItemState.Mismatch);
        if (changed)
        {
            var saveError = SaveNow(job, document, LastSeqOf(job));
            if (saveError is not null)
            {
                _wantsPump = false;
                TryFail(job, saveError.Code, saveError.ToMessage());
                return new JobSliceResult
                {
                    JobId = job.JobId,
                    State = JobState.Failed,
                    ProcessedThisSlice = processed,
                    Error = saveError
                };
            }
        }

        var totals = JobTotals.FromItems(items);
        Sync(_store.UpdateTotalsAsync(job.JobId, JobJson.Serialize(totals), CancellationToken.None));

        var finalState = JobFinalStateDecider.Decide(totals);

        var transition = Sync(_store.TransitionAsync(
            job.JobId,
            JobState.Running,
            finalState,
            finalState == JobState.CompletedWithFailures ? JobErrorCodes.ItemFailed : null,
            finalState == JobState.CompletedWithFailures
                ? "failed=" + totals.Failed + ", mismatch=" + totals.Mismatch +
                  ", incomplete=" + totals.Incomplete
                : null,
            CancellationToken.None));

        if (transition is not null)
        {
            var latest = Sync(_store.GetAsync(job.JobId, CancellationToken.None));
            if (latest is not null && latest.State == JobState.Cancelling)
            {
                return new JobSliceResult
                {
                    JobId = job.JobId,
                    State = JobState.Cancelling,
                    HasMoreWork = true,
                    ProcessedThisSlice = processed
                };
            }

            if (latest is not null && JobStateMachine.IsTerminal(latest.State))
            {
                return new JobSliceResult
                {
                    JobId = job.JobId,
                    State = latest.State,
                    HasMoreWork = false,
                    ProcessedThisSlice = processed
                };
            }

            TryFail(job, transition.Code, transition.Message);
            return new JobSliceResult
            {
                JobId = job.JobId,
                State = JobState.Failed,
                ProcessedThisSlice = processed,
                Error = transition
            };
        }

        Sync(_store.MarkFinishedAsync(
            job.JobId,
            finalState,
            finalState == JobState.CompletedWithFailures ? JobErrorCodes.ItemFailed : null,
            finalState == JobState.CompletedWithFailures
                ? "failed=" + totals.Failed + ", mismatch=" + totals.Mismatch
                : null,
            CancellationToken.None));

        Sync(_store.AppendEventAsync(
            job.JobId,
            finalState == JobState.Completed
                ? JobEventTypes.Completed
                : finalState == JobState.CompletedUnverified
                    ? JobEventTypes.CompletedUnverified
                    : JobEventTypes.CompletedWithFailures,
            "{\"done\":" + totals.Done + ",\"skipped\":" + totals.Skipped +
            ",\"failed\":" + totals.Failed + ",\"mismatch\":" + totals.Mismatch +
            ",\"notVerifiable\":" + totals.NotVerifiable + "}",
            CancellationToken.None));

        _wantsPump = false;
        return new JobSliceResult
        {
            JobId = job.JobId,
            State = finalState,
            HasMoreWork = false,
            ProcessedThisSlice = processed
        };
    }

    /// <summary>Возвращает или создаёт набор номеров юнитов, уже прошедших финальную верификацию.</summary>
    private HashSet<int> GetOrCreateFinalVerifiedSeqs(Guid jobId)
    {
        lock (_gate)
        {
            if (!_finalVerifiedSeqs.TryGetValue(jobId, out var set))
            {
                set = new HashSet<int>();
                _finalVerifiedSeqs[jobId] = set;
            }

            return set;
        }
    }

    /// <summary>Удаляет кэш номеров финальной верификации и таймера stalled-предупреждений после завершения или отмены задачи.</summary>
    private void ClearFinalVerifiedSeqs(Guid jobId)
    {
        lock (_gate)
        {
            _finalVerifiedSeqs.Remove(jobId);
            _lastStalledWarnUtc.Remove(jobId);
        }
    }
}
