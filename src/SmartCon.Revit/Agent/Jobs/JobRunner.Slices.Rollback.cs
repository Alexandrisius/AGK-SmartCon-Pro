using System.Diagnostics;
using Autodesk.Revit.DB;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Interfaces.Agent;

namespace SmartCon.Revit.Agent.Jobs;

/// <summary>rollbackOnError: undo applied units after an apply error.</summary>
public sealed partial class JobRunner
{
    /// <summary>
    /// rollbackOnError: a failed/aborted apply undoes everything that was already
    /// applied, so the run never leaves a half-finished model behind.
    /// </summary>
    private JobSliceResult RollbackAfterError(
        JobRecord job,
        Document document,
        JobError cause,
        int processed)
    {
        Sync(_store.AppendEventAsync(
            job.JobId, JobEventTypes.RollbackStarted, null, CancellationToken.None));
        JobLog.Info("RollbackAfterError",
            "Job " + job.JobId.ToString("D") + " applies rollbackOnError after " + cause.Code);

        var outcome = RunUndoBatches(
            job,
            document,
            TimeSpan.FromSeconds(10),
            Stopwatch.GetTimestamp(),
            singleBatchPerSlice: false);

        var hasProblems = outcome.UndoFailed > 0 || outcome.SaveError is not null;
        var target = outcome.HasMoreWork || hasProblems
            ? JobState.RollbackPartial
            : JobState.RolledBack;

        var transition = Sync(_store.TransitionAsync(
            job.JobId,
            JobState.Running,
            target,
            hasProblems ? JobErrorCodes.RollbackFailed : cause.Code,
            hasProblems
                ? outcome.UndoFailed + " unit(s) could not be restored after: " + cause.ToMessage()
                : "onError/rollbackOnError restored " + outcome.Restored + " unit(s) after: " + cause.Message,
            CancellationToken.None));

        if (transition is not null)
        {
            _wantsPump = false;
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
            target,
            hasProblems ? JobErrorCodes.RollbackFailed : cause.Code,
            hasProblems
                ? outcome.UndoFailed + " unit(s) could not be restored"
                : "Rolled back " + outcome.Restored + " unit(s) after " + cause.Code,
            CancellationToken.None));
        Sync(_store.AppendEventAsync(
            job.JobId,
            JobEventTypes.RollbackCompleted,
            "{\"restored\":" + outcome.Restored + ",\"failed\":" + outcome.UndoFailed + "}",
            CancellationToken.None));
        Sync(_store.UpdateTotalsAsync(
            job.JobId,
            JobJson.Serialize(Sync(_store.GetTotalsAsync(job.JobId, CancellationToken.None))),
            CancellationToken.None));

        _wantsPump = false;
        return new JobSliceResult
        {
            JobId = job.JobId,
            State = target,
            HasMoreWork = false,
            ProcessedThisSlice = processed,
            Error = hasProblems
                ? JobErrors.RollbackFailed(
                    outcome.UndoFailed + " unit(s) could not be restored")
                : cause
        };
    }

    /// <summary>Выполняет отмену задачи в режиме тиков насоса (с откатом при <c>RollbackOnError</c>).</summary>
    private JobSliceResult RunCancelSlice(JobRecord job, Document document, TimeSpan budget, long started)
    {
        if (!job.Spec.Options.RollbackOnError)
        {
            ClearFinalVerifiedSeqs(job.JobId);
            ClearRetryCursor(job.JobId);
            var done = Sync(_store.TransitionAsync(
                job.JobId,
                JobState.Cancelling,
                JobState.Cancelled,
                JobErrorCodes.CancelledByUser,
                JobErrors.Cancelled().ToMessage(),
                CancellationToken.None));

            if (done is not null)
            {
                TryFail(job, done.Code, done.Message);
                return new JobSliceResult { JobId = job.JobId, Error = done, State = JobState.Failed };
            }

            Sync(_store.MarkFinishedAsync(
                job.JobId,
                JobState.Cancelled,
                JobErrorCodes.CancelledByUser,
                JobErrors.Cancelled().ToMessage(),
                CancellationToken.None));
            Sync(_store.AppendEventAsync(job.JobId, JobEventTypes.Cancelled, null, CancellationToken.None));
            Sync(_store.UpdateTotalsAsync(
                job.JobId,
                JobJson.Serialize(Sync(_store.GetTotalsAsync(job.JobId, CancellationToken.None))),
                CancellationToken.None));

            _wantsPump = false;
            return new JobSliceResult { JobId = job.JobId, State = JobState.Cancelled, HasMoreWork = false };
        }

        var outcome = RunUndoBatches(job, document, budget, started, singleBatchPerSlice: true);
        if (outcome.HasMoreWork)
        {
            return new JobSliceResult
            {
                JobId = job.JobId,
                State = JobState.Cancelling,
                HasMoreWork = true,
                ProcessedThisSlice = outcome.Processed
            };
        }

        ClearFinalVerifiedSeqs(job.JobId);
        ClearRetryCursor(job.JobId);
        var target = outcome.UndoFailed > 0 || outcome.SaveError is not null
            ? JobState.RollbackPartial
            : JobState.RolledBack;
        var rollbackProblem = outcome.UndoFailed > 0 || outcome.SaveError is not null;
        var transition = Sync(_store.TransitionAsync(
            job.JobId,
            JobState.Cancelling,
            target,
            rollbackProblem ? JobErrorCodes.RollbackFailed : null,
            outcome.UndoFailed > 0
                ? JobErrors.RollbackFailed(outcome.UndoFailed + " units could not be restored").ToMessage()
                : outcome.SaveError?.ToMessage(),
            CancellationToken.None));

        if (transition is not null)
        {
            TryFail(job, transition.Code, transition.Message);
            return new JobSliceResult { JobId = job.JobId, Error = transition, State = JobState.Failed };
        }

        Sync(_store.MarkFinishedAsync(
            job.JobId,
            target,
            rollbackProblem ? JobErrorCodes.RollbackFailed : null,
            outcome.UndoFailed > 0
                ? outcome.UndoFailed + " units could not be restored"
                : outcome.SaveError?.Message,
            CancellationToken.None));
        Sync(_store.AppendEventAsync(
            job.JobId,
            JobEventTypes.RollbackCompleted,
            "{\"restored\":" + outcome.Restored + ",\"failed\":" + outcome.UndoFailed + "}",
            CancellationToken.None));
        Sync(_store.UpdateTotalsAsync(
            job.JobId,
            JobJson.Serialize(JobTotals.FromItems(
                Sync(_store.LoadAllItemsAsync(job.JobId, CancellationToken.None)))),
            CancellationToken.None));

        _wantsPump = false;
        return new JobSliceResult
        {
            JobId = job.JobId,
            State = target,
            HasMoreWork = false,
            ProcessedThisSlice = outcome.Processed
        };
    }
}
