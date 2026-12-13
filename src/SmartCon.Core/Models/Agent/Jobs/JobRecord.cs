namespace SmartCon.Core.Models.Agent.Jobs;

/// <summary>Persisted per-unit row.</summary>
public sealed class JobItem
{
    public int Seq { get; init; }

    public required string UnitKey { get; init; }

    public string ArgsJson { get; init; } = "{}";

    public string? Label { get; init; }

    public JobItemState State { get; init; }

    /// <summary>
    /// Target values of this unit that no project-side read can verify (family
    /// instance scope / element references). Only meaningful on Done/Skipped rows.
    /// </summary>
    public int NotVerifiable { get; init; }

    /// <summary>
    /// Serialized warning lines produced at APPLY time (auto-resolved Revit
    /// failure prompts among them) — the report aggregates them so a silent
    /// auto-confirm cannot hide (live v18 wave 8).
    /// </summary>
    public string? ApplyWarningsJson { get; init; }

    /// <summary>Serialized <see cref="JobUnitPreview"/> produced by the dry run.</summary>
    public string? PreviewJson { get; init; }

    public string? ExpectedJson { get; init; }

    public string? ActualJson { get; init; }

    /// <summary>Per-item undo payload, written before the model change (J-04).</summary>
    public string? UndoJson { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    public int Attempts { get; init; }

    public int? BatchIndex { get; init; }

    public DateTime? UpdatedAt { get; init; }

    /// <summary>True когда текущее состояние элемента было сохранено в файл .rvt на диске.</summary>
    public bool IsSaved { get; init; }
}

/// <summary>Mutable fields the runner writes back for one item.</summary>
public sealed class JobItemUpdate
{
    public int Seq { get; init; }

    public JobItemState State { get; init; }

    /// <summary>Refreshes the per-unit not-verifiable target count (0 clears it).</summary>
    public int NotVerifiable { get; init; }

    /// <summary>Serialized apply-time warning lines; null keeps the stored value
    /// (corrections from FinalizeJob must not wipe them).</summary>
    public string? ApplyWarningsJson { get; init; }

    public string? PreviewJson { get; init; }

    public string? ExpectedJson { get; init; }

    public string? ActualJson { get; init; }

    public string? UndoJson { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    public bool IncrementAttempts { get; init; }

    public int? BatchIndex { get; init; }
}

/// <summary>Aggregated counters. Rebuilt from items so the report cannot drift from the rows.</summary>
public sealed class JobTotals
{
    public int Total { get; init; }

    public int Previewed { get; init; }

    public int WillChange { get; init; }

    public int Done { get; init; }

    public int Skipped { get; init; }

    public int Failed { get; init; }

    public int Mismatch { get; init; }

    /// <summary>
    /// Target values applied but not verifiable from the project side (family
    /// instance scope / element references). Kept separate from
    /// <see cref="Mismatch"/>: "unknown" is not "wrong" (#432).
    /// </summary>
    public int NotVerifiable { get; init; }

    public int Undone { get; init; }

    public int UndoFailed { get; init; }

    /// <summary>Units that were applied before a rollback/undo pass.</summary>
    public int AppliedBefore { get; init; }

    /// <summary>Failed units whose cause is a stale preview (rerun the preview).</summary>
    public int Stale { get; init; }

    public int Pending { get; init; }

    /// <summary>Units still in flight (Pending/Applying/Undoing): a job with these is not finished.</summary>
    public int Incomplete { get; init; }

    /// <summary>Количество автоматически разрешённых предупреждений/сбоев Revit (из apply_warnings_json).</summary>
    public int AutoResolvedFailures { get; init; }

    /// <summary>Маркер строк авто-разрешённых сбоев Revit (совпадает с AgentFamilyFailuresSuppressor.WarningLines).</summary>
    public const string AutoResolvedFailureMarker = "Revit failure auto-resolved";

    public static JobTotals FromItems(IReadOnlyList<JobItem> items)
    {
        var totals = new JobTotals { Total = items.Count };
        var previewed = 0;
        var willChange = 0;
        var done = 0;
        var skipped = 0;
        var failed = 0;
        var mismatch = 0;
        var notVerifiable = 0;
        var undone = 0;
        var undoFailed = 0;
        var appliedBefore = 0;
        var stale = 0;
        var pending = 0;
        var incomplete = 0;
        var autoResolvedFailures = 0;

        foreach (var item in items)
        {
            notVerifiable += item.NotVerifiable;
            autoResolvedFailures += CountAutoResolved(item.ApplyWarningsJson);

            if (item.State is JobItemState.Previewed or JobItemState.Applying or JobItemState.Done
                or JobItemState.Skipped or JobItemState.Failed or JobItemState.Mismatch
                or JobItemState.Undoing or JobItemState.Undone or JobItemState.UndoFailed)
            {
                previewed++;
            }

            switch (item.State)
            {
                case JobItemState.Pending:
                    pending++;
                    incomplete++;
                    break;
                case JobItemState.Previewed:
                    willChange++;
                    break;
                case JobItemState.Applying:
                    willChange++;
                    incomplete++;
                    break;
                case JobItemState.Done:
                    willChange++;
                    done++;
                    break;
                case JobItemState.Skipped:
                    skipped++;
                    break;
                case JobItemState.Failed:
                    failed++;
                    if (string.Equals(item.ErrorCode, JobErrorCodes.PreviewStale, StringComparison.Ordinal))
                    {
                        stale++;
                    }

                    break;
                case JobItemState.Mismatch:
                    mismatch++;
                    break;
                case JobItemState.Undoing:
                    incomplete++;
                    break;
                case JobItemState.Undone:
                    undone++;
                    appliedBefore++;
                    incomplete++;
                    break;
                case JobItemState.UndoFailed:
                    undoFailed++;
                    appliedBefore++;
                    break;
            }
        }

        return new JobTotals
        {
            Total = totals.Total,
            Previewed = previewed,
            WillChange = willChange,
            Done = done,
            Skipped = skipped,
            Failed = failed,
            Mismatch = mismatch,
            NotVerifiable = notVerifiable,
            Undone = undone,
            UndoFailed = undoFailed,
            AppliedBefore = appliedBefore,
            Stale = stale,
            Pending = pending,
            Incomplete = incomplete,
            AutoResolvedFailures = autoResolvedFailures
        };
    }

    /// <summary>Подсчитывает число авто-разрешённых сбоев Revit в сериализованном apply_warnings_json юнита.</summary>
    private static int CountAutoResolved(string? applyWarningsJson)
    {
        if (string.IsNullOrEmpty(applyWarningsJson))
            return 0;

        var count = 0;
        var index = 0;
        while ((index = applyWarningsJson!.IndexOf(AutoResolvedFailureMarker, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += AutoResolvedFailureMarker.Length;
        }

        return count;
    }
}

/// <summary>Persisted job header.</summary>
public sealed class JobRecord
{
    public Guid JobId { get; init; }

    public required JobSpec Spec { get; init; }

    public JobState State { get; init; }

    public bool CancelRequested { get; init; }

    /// <summary>Serialized <see cref="JobPreview"/>; null until preview completes.</summary>
    public string? PreviewJson { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    /// <summary>Highest seq known to be durable (a successful Document.Save happened after it).</summary>
    public int LastSavedCursor { get; init; }

    public DateTime? LastSavedAt { get; init; }

    public DateTime CreatedAt { get; init; }

    public DateTime UpdatedAt { get; init; }

    public DateTime? StartedAt { get; init; }

    public DateTime? FinishedAt { get; init; }

    public string? TotalsJson { get; init; }

    /// <summary>Lease heartbeat. An expired lease means the process died.</summary>
    public DateTime? LeaseUntil { get; init; }
}

public sealed class JobEvent
{
    public long Id { get; init; }

    public Guid JobId { get; init; }

    public DateTime At { get; init; }

    public required string Type { get; init; }

    public string? PayloadJson { get; init; }
}

public static class JobEventTypes
{
    public const string Created = "created";
    public const string ExpansionFailed = "expansion_failed";
    public const string PreviewStarted = "preview_started";
    public const string PreviewCompleted = "preview_completed";
    public const string PreviewSuperseded = "preview_superseded";
    public const string ApplyStarted = "apply_started";
    public const string BatchStarted = "batch_started";
    public const string BatchApplied = "batch_applied";
    public const string BatchCommitted = "batch_committed";
    public const string BatchFailed = "batch_failed";
    public const string Saved = "saved";
    public const string SaveFailed = "save_failed";
    public const string CancelRequested = "cancel_requested";
    public const string Cancelled = "cancelled";
    public const string RollbackStarted = "rollback_started";
    public const string RollbackCompleted = "rollback_completed";
    public const string Interrupted = "interrupted";
    public const string Resumed = "resumed";
    public const string Reconciled = "reconciled";
    public const string Completed = "completed";
    public const string CompletedWithFailures = "completed_with_failures";
    public const string CompletedUnverified = "completed_unverified";
    public const string Failed = "failed";
    public const string DocumentChanged = "document_changed";
}