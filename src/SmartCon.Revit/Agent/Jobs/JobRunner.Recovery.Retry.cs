using System.Diagnostics;
using Autodesk.Revit.DB;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;

namespace SmartCon.Revit.Agent.Jobs;

/// <summary>
/// Повторное выполнение неудачных юнитов фоновой задачи (#260).
/// Вынесено из <see cref="JobRunner"/> для соблюдения ограничения размера файла.
/// </summary>
public sealed partial class JobRunner
{
    private const double RetryPreviewBudgetMs = 15_000.0;
    /// <summary>Повторно перепроверяет и ставит в очередь только упавшие юниты задачи.</summary>
    public JobRetryResult RetryFailed(Document document, Guid jobId)
    {
        var job = Sync(_store.GetAsync(jobId, CancellationToken.None));
        if (job is null)
        {
            return new JobRetryResult
            {
                JobId = jobId,
                ErrorCode = JobErrorCodes.JobNotFound,
                ErrorDetail = "The job was not found"
            };
        }

        var items = Sync(_store.LoadAllItemsAsync(jobId, CancellationToken.None));
        var documentId = AgentDocumentIdentity.GetDocumentId(document);
        if (!string.Equals(job.Spec.DocumentId, documentId, StringComparison.Ordinal))
        {
            return new JobRetryResult
            {
                JobId = jobId,
                ErrorCode = JobErrorCodes.DocumentMismatch,
                ErrorDetail = JobErrors.DocumentMismatch(job.Spec.DocumentId, documentId).ToMessage(),
                State = job.State,
                Totals = JobTotals.FromItems(items)
            };
        }

        if (job.State is not (JobState.CompletedWithFailures or JobState.Failed))
        {
            return new JobRetryResult
            {
                JobId = jobId,
                ErrorCode = JobErrorCodes.InvalidState,
                ErrorDetail = JobErrors.InvalidState(
                    "retry requires a job in CompletedWithFailures or Failed, but it is '" + job.State + "'",
                    "call get_job_status; only jobs with failed units can be retried").ToMessage(),
                State = job.State,
                Totals = JobTotals.FromItems(items)
            };
        }

        if (!_actions.TryGetValue(job.Spec.Action, out var action))
        {
            return new JobRetryResult
            {
                JobId = jobId,
                ErrorCode = JobErrorCodes.ActionUnknown,
                ErrorDetail = JobErrors.ActionUnknown(job.Spec.Action).ToMessage(),
                State = job.State,
                Totals = JobTotals.FromItems(items)
            };
        }

        var failed = items.Where(item => item.State == JobItemState.Failed).ToList();

        if (failed.Count == 0)
        {
            return new JobRetryResult
            {
                JobId = jobId,
                TotalFailed = 0,
                State = job.State,
                Totals = JobTotals.FromItems(items),
                ErrorCode = JobErrorCodes.ItemFailed,
                ErrorDetail = "There are no failed units to retry [Action: run get_job_report to inspect the result]"
            };
        }

        var saveError = PreflightSaveable(document, job.Spec.Options);
        if (saveError is not null)
        {
            return new JobRetryResult
            {
                JobId = jobId,
                TotalFailed = failed.Count,
                Attempted = 0,
                State = job.State,
                Totals = JobTotals.FromItems(items),
                ErrorCode = saveError.Code,
                ErrorDetail = saveError.ToMessage()
            };
        }

        var largeGuard = ValidateLargeJob(failed.Count, job.Spec.Options);
        if (largeGuard is not null)
        {
            return new JobRetryResult
            {
                JobId = jobId,
                TotalFailed = failed.Count,
                Attempted = 0,
                State = job.State,
                Totals = JobTotals.FromItems(items),
                ErrorCode = largeGuard.Code,
                ErrorDetail = largeGuard.ToMessage()
            };
        }

        var orderedFailed = failed.OrderBy(item => item.Seq).ToList();
        var resumeAfterSeq = GetRetryCursor(jobId);
        var batchToRetry = orderedFailed.Where(item => item.Seq > resumeAfterSeq).ToList();
        if (batchToRetry.Count == 0)
        {
            // Курсор дошёл до конца или не был задан — начинаем новый проход сначала.
            batchToRetry = orderedFailed;
            ClearRetryCursor(jobId);
        }

        var context = CreateContext(document, job.Spec.DocumentId, jobId, job.Spec, dryRun: true);
        var updates = new List<JobItemUpdate>(batchToRetry.Count);
        var reset = 0;
        var stillFailed = 0;
        var attemptedCount = 0;
        var truncatedByBudget = false;
        var lastAttemptedSeq = resumeAfterSeq;
        var retryStarted = Stopwatch.GetTimestamp();
        var retryBudget = TimeSpan.FromMilliseconds(RetryPreviewBudgetMs);

        foreach (var item in batchToRetry)
        {
            // Ограничиваем цикл повторного предпросмотра 15 секундами (H-22),
            // запоминаем курсор Seq, чтобы следующий вызов продолжил с хвоста без голодания.
            if (attemptedCount > 0 && IsOverBudget(retryStarted, retryBudget))
            {
                truncatedByBudget = true;
                break;
            }

            attemptedCount++;
            lastAttemptedSeq = item.Seq;
            JobUnitPreview preview;
            try
            {
                preview = action.Preview(context, ToUnit(item)) ?? new JobUnitPreview
                {
                    ErrorCode = item.ErrorCode ?? JobErrorCodes.ItemFailed,
                    ErrorDetail = item.ErrorDetail ?? "The action returned no preview"
                };
            }
            catch (Exception ex)
            {
                preview = new JobUnitPreview
                {
                    ErrorCode = item.ErrorCode ?? JobErrorCodes.ItemFailed,
                    ErrorDetail = (item.ErrorDetail ?? "Preview failed") +
                                  " (" + ex.GetType().Name + ": " + ex.Message + ")"
                };
            }

            var state = !preview.Success
                ? JobItemState.Failed
                : preview.Skipped
                    ? JobItemState.Skipped
                    : JobItemState.Previewed;
            if (state == JobItemState.Previewed)
            {
                reset++;
            }
            else if (state == JobItemState.Failed)
            {
                stillFailed++;
            }

            updates.Add(new JobItemUpdate
            {
                Seq = item.Seq,
                State = state,
                PreviewJson = JobJson.Serialize(preview),
                ExpectedJson = preview.ExpectedJson,
                ActualJson = preview.ActualJson,
                UndoJson = preview.UndoJson,
                ErrorCode = preview.ErrorCode,
                ErrorDetail = preview.ErrorDetail,
                IncrementAttempts = true
            });
        }

        if (truncatedByBudget)
            SetRetryCursor(jobId, lastAttemptedSeq);
        else
            ClearRetryCursor(jobId);

        if (updates.Count > 0)
            Sync(_store.UpdateItemsAsync(jobId, updates, CancellationToken.None));
        var refreshed = Sync(_store.LoadAllItemsAsync(jobId, CancellationToken.None));
        var totals = JobTotals.FromItems(refreshed);
        Sync(_store.UpdateTotalsAsync(jobId, JobJson.Serialize(totals), CancellationToken.None));
        // После возможного среза по тайм-бюджету учитываем все оставшиеся Failed-юниты, а не только проверенные.
        var totalStillFailed = totals.Failed;
        JobLog.Info("RetryFailed",
            "Job " + jobId.ToString("D") + ": attempted=" + attemptedCount +
            ", totalFailed=" + failed.Count + ", reset=" + reset +
            ", stillFailed=" + totalStillFailed +
            (truncatedByBudget ? ", truncatedByBudget=true" : string.Empty));

        var firstFailure = refreshed.FirstOrDefault(item => item.State == JobItemState.Failed);
        if (reset == 0 && totalStillFailed == 0)
        {
            // Сначала законный переход из CompletedWithFailures/Failed в Running по JobStateMachine,
            // затем финализация в целевое состояние (Completed / CompletedUnverified / CompletedWithFailures).
            var enterRunning = Sync(_store.TransitionAsync(
                jobId,
                job.State,
                JobState.Running,
                null,
                null,
                CancellationToken.None));
            if (enterRunning is not null)
            {
                return new JobRetryResult
                {
                    JobId = jobId,
                    Reset = 0,
                    TotalFailed = failed.Count,
                    StillFailed = 0,
                    Attempted = attemptedCount,
                    State = job.State,
                    Totals = totals,
                    TruncatedByBudget = truncatedByBudget,
                    ErrorCode = enterRunning.Code,
                    ErrorDetail = enterRunning.ToMessage()
                };
            }

            var targetState = JobFinalStateDecider.Decide(totals);
            var settleErrorCode = targetState == JobState.CompletedWithFailures
                ? JobErrorCodes.ItemFailed
                : null;
            var settleErrorDetail = targetState == JobState.CompletedWithFailures
                ? "failed=" + totals.Failed + ", mismatch=" + totals.Mismatch +
                  ", incomplete=" + totals.Incomplete
                : null;
            var settleError = Sync(_store.TransitionAsync(
                jobId,
                JobState.Running,
                targetState,
                settleErrorCode,
                settleErrorDetail,
                CancellationToken.None));
            if (settleError is not null)
            {
                return new JobRetryResult
                {
                    JobId = jobId,
                    Reset = 0,
                    TotalFailed = failed.Count,
                    StillFailed = 0,
                    Attempted = attemptedCount,
                    State = JobState.Running,
                    Totals = totals,
                    TruncatedByBudget = truncatedByBudget,
                    ErrorCode = settleError.Code,
                    ErrorDetail = settleError.ToMessage()
                };
            }

            Sync(_store.MarkFinishedAsync(
                jobId, targetState, settleErrorCode, settleErrorDetail, CancellationToken.None));
            Sync(_store.AppendEventAsync(
                jobId,
                targetState == JobState.CompletedUnverified
                    ? JobEventTypes.CompletedUnverified
                    : targetState == JobState.CompletedWithFailures
                        ? JobEventTypes.CompletedWithFailures
                        : JobEventTypes.Completed,
                "{\"done\":" + totals.Done + ",\"skipped\":" + totals.Skipped + "}",
                CancellationToken.None));

            return new JobRetryResult
            {
                JobId = jobId,
                Reset = 0,
                TotalFailed = failed.Count,
                StillFailed = 0,
                Attempted = attemptedCount,
                State = targetState,
                Totals = totals,
                TruncatedByBudget = truncatedByBudget
            };
        }

        if (reset == 0)
        {
            return new JobRetryResult
            {
                JobId = jobId,
                Reset = 0,
                TotalFailed = failed.Count,
                StillFailed = totalStillFailed,
                Attempted = attemptedCount,
                State = job.State,
                Totals = totals,
                TruncatedByBudget = truncatedByBudget,
                ErrorCode = truncatedByBudget
                    ? null
                    : firstFailure?.ErrorCode ?? JobErrorCodes.ItemFailed,
                ErrorDetail = truncatedByBudget
                    ? null
                    : firstFailure?.ErrorDetail ??
                      "All failed units failed the fresh preview again"
            };
        }

        var transition = Sync(_store.TransitionAsync(
            jobId,
            job.State,
            JobState.Running,
            null,
            null,
            CancellationToken.None));

        if (transition is not null)
        {
            return new JobRetryResult
            {
                JobId = jobId,
                Reset = 0,
                TotalFailed = failed.Count,
                StillFailed = totalStillFailed,
                Attempted = attemptedCount,
                State = job.State,
                Totals = totals,
                TruncatedByBudget = truncatedByBudget,
                ErrorCode = transition.Code,
                ErrorDetail = transition.ToMessage()
            };
        }

        Sync(_store.SetCancelRequestedAsync(jobId, false, CancellationToken.None));
        Sync(_store.AppendEventAsync(
            jobId,
            JobEventTypes.Resumed,
            "{\"retryFailed\":" + attemptedCount + ",\"requeued\":" + reset + "}",
            CancellationToken.None));
        Sync(_store.MarkStartedAsync(jobId, DateTime.UtcNow, CancellationToken.None));

        ClearFinalVerifiedSeqs(jobId);
        _activeJobId = jobId;
        _wantsPump = true;
        RunSlice(document, TimeSpan.FromMilliseconds(job.Spec.Options.SliceBudgetMs));

        var updated = Sync(_store.GetAsync(jobId, CancellationToken.None));
        _wantsPump = updated is not null && JobStateMachine.NeedsPump(updated.State);
        var finalTotals = Sync(_store.GetTotalsAsync(jobId, CancellationToken.None));

        return new JobRetryResult
        {
            JobId = jobId,
            Reset = reset,
            TotalFailed = failed.Count,
            StillFailed = finalTotals.Failed,
            Attempted = attemptedCount,
            State = updated?.State ?? JobState.Running,
            Totals = finalTotals,
            TruncatedByBudget = truncatedByBudget
        };
    }

    /// <summary>Возвращает последний обработанный курсор Seq для повторного прохода упавших юнитов.</summary>
    private int GetRetryCursor(Guid jobId)
    {
        lock (_gate)
        {
            return _retryCursorSeqs.TryGetValue(jobId, out var seq) ? seq : 0;
        }
    }

    /// <summary>Сохраняет курсор Seq, на котором цикл повторного предпросмотра прервался по лимиту 15 с.</summary>
    private void SetRetryCursor(Guid jobId, int seq)
    {
        lock (_gate)
        {
            _retryCursorSeqs[jobId] = seq;
        }
    }

    /// <summary>Сбрасывает курсор повторного предпросмотра после завершения обхода или сброса задачи.</summary>
    private void ClearRetryCursor(Guid jobId)
    {
        lock (_gate)
        {
            _retryCursorSeqs.Remove(jobId);
        }
    }
}
