namespace SmartCon.Core.Models.Agent.Jobs;

/// <summary>
/// Operator-facing report. Built from an independent read-back, never from the
/// intent journal: <see cref="Truthful"/> is false when the model disagrees.
/// </summary>
public sealed class JobReport
{
    public Guid JobId { get; init; }

    public required string Action { get; init; }

    public required string DocumentId { get; init; }

    public JobState State { get; init; }

    public bool Saved { get; init; }

    /// <summary>True when the save policy is <c>never</c> or a save failed: progress is in memory only.</summary>
    public bool Volatile { get; init; }

    public int LastSavedCursor { get; init; }

    public DateTime? LastSavedAt { get; init; }

    public DateTime CreatedAt { get; init; }

    public DateTime? FinishedAt { get; init; }

    public JobTotals Totals { get; init; } = new();

    public IReadOnlyList<JobReportItem> Items { get; init; } = Array.Empty<JobReportItem>();

    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    /// <summary>False when the report's read-back found mismatches the job did not record.</summary>
    public bool Truthful { get; init; } = true;

    /// <summary>True when this report performed an independent read-back.</summary>
    public bool ReadBack { get; init; }

    /// <summary>The run was stopped by the user (cancel + optional rollback).</summary>
    public bool Cancelled { get; init; }

    /// <summary>Units that were not applied because the run was cancelled.</summary>
    public int InterruptedUnits { get; init; }

    public int MismatchCount { get; init; }

    /// <summary>
    /// Revit failure prompts auto-resolved on the family write path (the
    /// system-disconnect confirm among them). Surfaced in the message and the
    /// warnings so a silent auto-confirm cannot hide (live v18 wave 8).
    /// </summary>
    public int AutoResolvedFailures { get; init; }

    /// <summary>
    /// Разбивка авто-разрешённых отказов Revit по имени/типу (отсортирована по убыванию частоты),
    /// чтобы в отчёте не терялись доминирующие типы отказов за одним первым примером.
    /// </summary>
    public IReadOnlyDictionary<string, int>? AutoResolvedByKind { get; init; }

    /// <summary>Failures grouped by error code, so 500 units are not a manual scan.</summary>
    public IReadOnlyList<JobErrorGroup> Errors { get; init; } = Array.Empty<JobErrorGroup>();

    public bool HasMore { get; init; }

    public int NextOffset { get; init; }
}

public sealed class JobErrorGroup
{
    public required string ErrorCode { get; init; }

    public int Count { get; init; }

    /// <summary>First non-empty detail, enough to understand the cause without paging.</summary>
    public string? ExampleDetail { get; init; }

    public int FirstSeq { get; init; }

    public int LastSeq { get; init; }
}

public sealed class JobReportItem
{
    public int Seq { get; init; }

    public string? UnitKey { get; init; }

    public string? Label { get; init; }

    public string Status { get; init; } = string.Empty;

    public string? Expected { get; init; }

    public string? Actual { get; init; }

    public string? Undo { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    /// <summary>Why a previewed unit changes nothing (live v18 wave 10: the
    /// reason lived only in the job store, so the model had to probe families
    /// one by one to learn why a preview skipped 41 units).</summary>
    public string? SkipReason { get; init; }

    public bool Verified { get; init; }

    public int Attempts { get; init; }

    /// <summary>Apply-time warning lines of this unit (auto-resolved Revit prompts among them).</summary>
    public IReadOnlyList<string> ApplyWarnings { get; init; } = Array.Empty<string>();

    /// <summary>Preview-time warning lines of this unit — the per-mapping skip
    /// reasons ("No parameter named X") the model needs to diagnose a preview
    /// without probing families one by one (live v18 wave 10).</summary>
    public IReadOnlyList<string> PreviewWarnings { get; init; } = Array.Empty<string>();
}

public sealed class JobRollbackResult
{
    public Guid JobId { get; init; }

    public bool Success { get; init; }

    public bool DryRun { get; init; }

    public int Restored { get; init; }

    public int RestoreFailed { get; init; }

    public int Skipped { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    public JobState State { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

public sealed class JobRetryResult
{
    public Guid JobId { get; init; }

    /// <summary>Units re-previewed successfully and queued for apply.</summary>
    public int Reset { get; init; }

    public int TotalFailed { get; init; }

    /// <summary>Units that failed the fresh preview again and were not queued.</summary>
    public int StillFailed { get; init; }

    /// <summary>Every failed unit that was re-evaluated by this call.</summary>
    public int Attempted { get; init; }

    /// <summary>Cause that still blocks the retry (first still-failing unit).</summary>
    public string? ErrorCode { get; init; }

    public string? ErrorDetail { get; init; }

    public JobTotals Totals { get; init; } = new();

    public JobState State { get; init; }

    /// <summary>Признак остановки повторного предпросмотра по временному бюджету (остались непроверенные юниты).</summary>
    public bool TruncatedByBudget { get; init; }
}