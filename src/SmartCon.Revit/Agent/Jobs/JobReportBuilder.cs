using Autodesk.Revit.DB;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;

namespace SmartCon.Revit.Agent.Jobs;

/// <summary>
/// Builds the operator report from the stored rows and an independent read-back.
/// The report never trusts the intent journal alone (B.1, B.3).
/// </summary>
public sealed class JobReportBuilder
{
    private readonly IJobStore _store;
    private readonly IReadOnlyDictionary<string, IJobAction> _actions;
    private readonly IRevitContext? _revitContext;

    public JobReportBuilder(
        IJobStore store,
        IEnumerable<IJobAction> actions,
        IRevitContext? revitContext = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (actions is null) throw new ArgumentNullException(nameof(actions));
        _revitContext = revitContext;

        var map = new Dictionary<string, IJobAction>(StringComparer.OrdinalIgnoreCase);
        foreach (var action in actions)
        {
            map[action.Name] = action;
        }

        _actions = map;
    }

    public JobReport? Build(
        Document document,
        Guid jobId,
        int offset,
        int limit,
        bool readBack,
        out JobError? error)
    {
        error = null;
        var job = _store.GetAsync(jobId, CancellationToken.None).GetAwaiter().GetResult();
        if (job is null)
        {
            error = new JobError(
                JobErrorCodes.JobNotFound,
                "Job '" + jobId.ToString("D") + "' was not found",
                "call get_job_status to list recent jobs");
            return null;
        }

        var documentId = AgentDocumentIdentity.GetDocumentId(document);
        if (!string.Equals(job.Spec.DocumentId, documentId, StringComparison.Ordinal))
        {
            // Reading (and especially writing mismatch states) for another document's
            // job would corrupt that job with values from the wrong model.
            error = JobErrors.DocumentMismatch(job.Spec.DocumentId, documentId);
            return null;
        }

        var items = _store.LoadAllItemsAsync(jobId, CancellationToken.None).GetAwaiter().GetResult();

        var mismatches = 0;
        IJobAction? action = null;
        // Read-back verifies what was applied. Running it on a preview rewrote
        // Skipped units to Mismatch, and apply never touches Mismatch — a job
        // that was never started could end up CompletedWithFailures forever.
        var actionFound = readBack
                          && job.StartedAt is not null
                          && _actions.TryGetValue(job.Spec.Action, out action);
        if (actionFound && action is not null)
        {
            mismatches = VerifyItems(document, job, action, items);
            if (mismatches > 0)
            {
                items = _store.LoadAllItemsAsync(jobId, CancellationToken.None).GetAwaiter().GetResult();
                // Keep jobs.totals_json in step with the items it summarizes;
                // otherwise get_job_status reports numbers the report contradicts.
                _store.UpdateTotalsAsync(
                        jobId,
                        JobJson.Serialize(JobTotals.FromItems(items)),
                        CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }
        }

        var totals = JobTotals.FromItems(items);
        var isVolatile = job.Spec.Options.SavePolicy == JobSavePolicy.Never;
        // Считаем реально несохранённые применённые юниты по персистентному признаку IsSaved.
        var unsaved = items.Count(item =>
            (item.State is JobItemState.Done or JobItemState.Mismatch) && !item.IsSaved);
        var saved = !isVolatile && unsaved == 0 &&
                    (job.LastSavedCursor > 0 || job.LastSavedAt is not null || (totals.Done == 0 && totals.Mismatch == 0));

        var cancelled = job.CancelRequested;
        var interruptedUnits = cancelled
            ? items.Count(item => item.State is JobItemState.Pending
                or JobItemState.Previewed or JobItemState.Applying)
            : 0;

        var warnings = new List<string>();
        if (cancelled)
        {
            warnings.Add(
                "Job was cancelled; " + interruptedUnits + " unit(s) were not applied" +
                (totals.Undone > 0 ? ", " + totals.Undone + " applied unit(s) were rolled back" : string.Empty));
        }

        if (isVolatile)
        {
            warnings.Add("savePolicy=never: applied changes are in memory only");
        }
        else if (unsaved > 0 && totals.Done > 0)
        {
            warnings.Add(unsaved + " unit(s) are applied but not saved yet");
        }

        if (mismatches > 0)
        {
            warnings.Add(mismatches + " unit(s) no longer match the expected values in the model");
        }

        var (autoResolvedTotal, autoResolvedByKind, autoResolvedWarning) = SummarizeAutoResolved(items);
        if (autoResolvedWarning is not null)
        {
            warnings.Add(autoResolvedWarning);
        }

        if (totals.NotVerifiable > 0)
        {
            // #432: not a failure — these values live in the family document and
            // no project-side read can prove them.
            warnings.Add(
                totals.NotVerifiable + " target value(s) are not verifiable from the project side " +
                "(instance scope / element references); check them in the Family Editor if needed");
        }

        if (job.ErrorCode is not null)
        {
            warnings.Add(job.ErrorCode + ": " + job.ErrorDetail);
        }

        var errors = GroupErrors(items);
        if (errors.Count > 0)
        {
            warnings.Add(
                "Failures by code: " +
                string.Join(", ", errors.OrderByDescending(group => group.Count)
                    .Select(group => group.ErrorCode + " ×" + group.Count)));
        }

        var page = items
            .Skip(Math.Max(offset, 0))
            .Take(limit <= 0 ? 100 : limit)
            .Select(ToReportItem)
            .ToList();

        return new JobReport
        {
            JobId = job.JobId,
            Action = job.Spec.Action,
            DocumentId = job.Spec.DocumentId,
            State = job.State,
            Saved = saved,
            Volatile = isVolatile,
            LastSavedCursor = job.LastSavedCursor,
            LastSavedAt = job.LastSavedAt,
            CreatedAt = job.CreatedAt,
            FinishedAt = job.FinishedAt,
            Totals = totals,
            Items = page,
            Warnings = warnings,
            AutoResolvedFailures = autoResolvedTotal,
            AutoResolvedByKind = autoResolvedByKind,
            ErrorCode = job.ErrorCode,
            ErrorDetail = job.ErrorDetail,
            Truthful = mismatches == 0,
            ReadBack = actionFound,
            Cancelled = cancelled,
            InterruptedUnits = interruptedUnits,
            MismatchCount = mismatches,
            Errors = errors,
            HasMore = offset + page.Count < items.Count,
            NextOffset = offset + page.Count
        };
    }

    /// <summary>Формирует CSV-представление всех строк отчёта джобы.</summary>
    public string ToCsv(JobReport report) => ToCsv(report.Items);

    /// <summary>Формирует CSV-представление переданного списка строк отчёта (включая отфильтрованный).</summary>
    public string ToCsv(IReadOnlyList<JobReportItem> items)
    {
        var builder = new System.Text.StringBuilder();
        builder.AppendLine("seq,unitKey,label,status,expected,actual,verified,errorCode,errorDetail,attempts");

        foreach (var item in items)
        {
            builder.Append(item.Seq).Append(',')
                .Append(Escape(item.UnitKey)).Append(',')
                .Append(Escape(item.Label)).Append(',')
                .Append(Escape(item.Status)).Append(',')
                .Append(Escape(item.Expected)).Append(',')
                .Append(Escape(item.Actual)).Append(',')
                .Append(item.Verified ? "true" : "false").Append(',')
                .Append(Escape(item.ErrorCode)).Append(',')
                .Append(Escape(item.ErrorDetail)).Append(',')
                .Append(item.Attempts)
                .AppendLine();
        }

        return builder.ToString();
    }

    private int VerifyItems(
        Document document,
        JobRecord job,
        IJobAction action,
        IReadOnlyList<JobItem> items)
    {
        var context = new JobActionContext
        {
            Document = document,
            DocumentId = job.Spec.DocumentId,
            JobId = job.JobId,
            DryRun = true,
            SpecJson = job.Spec.SpecJson,
            RevitContext = _revitContext
        };

        var updates = new List<JobItemUpdate>();
        var mismatches = 0;

        foreach (var item in items.Where(item => item.State is JobItemState.Done))
        {
            var preview = JobJson.Deserialize<JobUnitPreview>(item.PreviewJson);
            if (preview is null)
            {
                continue;
            }

            JobUnitVerification verification;
            try
            {
                verification = action.Verify(
                    context,
                    new JobUnit
                    {
                        Seq = item.Seq,
                        UnitKey = item.UnitKey,
                        ArgsJson = item.ArgsJson,
                        Label = item.Label
                    },
                    preview);
            }
            catch (Exception ex)
            {
                verification = new JobUnitVerification
                {
                    Verified = false,
                    MismatchReason = ex.GetType().Name + ": " + ex.Message
                };
            }

            if (verification.Verified)
            {
                continue;
            }

            mismatches++;
            updates.Add(new JobItemUpdate
            {
                Seq = item.Seq,
                State = JobItemState.Mismatch,
                ActualJson = verification.ActualJson,
                ErrorCode = JobErrorCodes.Mismatch,
                ErrorDetail = verification.MismatchReason ?? "read-back mismatch in the report"
            });
        }

        if (updates.Count > 0)
        {
            _store.UpdateItemsAsync(job.JobId, updates, CancellationToken.None).GetAwaiter().GetResult();
            _store.AppendEventAsync(
                job.JobId,
                "mismatch_detected",
                "{\"count\":" + updates.Count + "}",
                CancellationToken.None).GetAwaiter().GetResult();
        }

        return mismatches;
    }

    private static IReadOnlyList<JobErrorGroup> GroupErrors(IReadOnlyList<JobItem> items)
    {
        var groups = new List<JobErrorGroup>();
        foreach (var group in items
                     .Where(item => item.State is JobItemState.Failed or JobItemState.Mismatch
                         or JobItemState.UndoFailed)
                     .GroupBy(item => item.ErrorCode ?? JobErrorCodes.ItemFailed)
                     .OrderByDescending(group => group.Count()))
        {
            var ordered = group.OrderBy(item => item.Seq).ToList();
            groups.Add(new JobErrorGroup
            {
                ErrorCode = group.Key,
                Count = ordered.Count,
                ExampleDetail = ordered.FirstOrDefault(item =>
                    !string.IsNullOrWhiteSpace(item.ErrorDetail))?.ErrorDetail,
                FirstSeq = ordered[0].Seq,
                LastSeq = ordered[ordered.Count - 1].Seq
            });
        }

        return groups;
    }

    private static JobReportItem ToReportItem(JobItem item)
    {
        var preview = JobJson.Deserialize<JobUnitPreview>(item.PreviewJson);
        return new JobReportItem
        {
            Seq = item.Seq,
            UnitKey = item.UnitKey,
            Label = item.Label,
            Status = item.State.ToString(),
            Expected = preview?.ExpectedJson,
            Actual = item.ActualJson ?? preview?.ActualJson,
            Undo = item.UndoJson,
            ErrorCode = item.ErrorCode,
            ErrorDetail = item.ErrorDetail,
            // Wave 10: skipped preview units carry their reason on the item —
            // the model no longer needs per-family probes to diagnose a
            // 41-unit skip.
            SkipReason = preview?.SkipReason,
            Verified = item.State is JobItemState.Done or JobItemState.Skipped,
            Attempts = item.Attempts,
            ApplyWarnings = ApplyWarningsOf(item),
            // Wave 10: the per-mapping preview reasons ("No parameter named
            // X") ride on the item — run 5 needed two single-family probes to
            // recover what the preview had already stored.
            PreviewWarnings = preview?.Warnings ?? new List<string>()
        };
    }

    /// <summary>Marker of the suppressor's warning lines (AgentFamilyFailuresSuppressor.WarningLines).</summary>
    private const string AutoResolvedMarker = "Revit failure auto-resolved";

    /// <summary>
    /// Группирует все авто-разрешённые отказы Revit по типу (сортировка по убыванию частоты)
    /// и формирует сводное предупреждение со всеми типами отказов, чтобы в отчёте не терялась
    /// доминирующая причина за одним первым примером.
    /// </summary>
    internal static (int Total, IReadOnlyDictionary<string, int>? ByKind, string? Warning) SummarizeAutoResolved(
        IReadOnlyList<JobItem> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        foreach (var item in items)
        {
            foreach (var warning in ApplyWarningsOf(item))
            {
                if (warning.IndexOf(AutoResolvedMarker, StringComparison.Ordinal) < 0)
                {
                    continue;
                }

                total++;
                var kind = ExtractAutoResolvedKind(warning);
                counts[kind] = counts.TryGetValue(kind, out var existing) ? existing + 1 : 1;
            }
        }

        if (total == 0)
        {
            return (0, null, null);
        }

        var ordered = counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .ToList();
        var byKind = ordered.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var breakdown = string.Join(", ", ordered.Select(pair => pair.Key + " ×" + pair.Value));
        var summary =
            total + " Revit failure prompt(s) were AUTO-RESOLVED while editing families: " +
            breakdown +
            " — the units completed anyway. [Action: review the affected families in the Family Editor " +
            "if system membership or geometry joins matter]";
        return (total, byKind, summary);
    }

    /// <summary>
    /// Извлекает короткий тип авто-разрешённого отказа Revit из строки предупреждения
    /// (например, <c>FamilyDoesntMatchSystemProperties</c>, <c>UnstableConstraintInFamily</c>,
    /// <c>CannotJoinElementsWarn</c> или <c>Dialog_Revit_DocWarnDialog</c>) для группировки в отчёте.
    /// </summary>
    internal static string ExtractAutoResolvedKind(string warning)
    {
        if (string.IsNullOrWhiteSpace(warning))
            return "unknown";

        var markerIdx = warning.IndexOf(AutoResolvedMarker, StringComparison.Ordinal);
        var tail = markerIdx >= 0 ? warning.Substring(markerIdx + AutoResolvedMarker.Length) : warning;
        var colonIdx = tail.IndexOf(':');
        if (colonIdx >= 0 && colonIdx + 1 < tail.Length)
            tail = tail.Substring(colonIdx + 1).Trim();

        // Ограничиваем поиск имени частью до длинного тире '—', чтобы апостроф в описании не перебил имя отказа.
        var dashIdx = tail.IndexOf('—');
        var head = dashIdx > 0 ? tail.Substring(0, dashIdx).Trim() : tail;

        // Основной формат: '...Name...' или dialog 'Dialog_Id' (...).
        var q1 = head.IndexOf('\'');
        if (q1 >= 0)
        {
            var q2 = head.IndexOf('\'', q1 + 1);
            if (q2 > q1 + 1)
            {
                var extracted = head.Substring(q1 + 1, q2 - q1 - 1).Trim();
                return extracted.Length > 0 ? extracted : "unknown";
            }
        }

        return head.Length <= 64 ? (head.Length == 0 ? "unknown" : head) : head.Substring(0, 64).Trim();
    }

    private static IReadOnlyList<string> ApplyWarningsOf(JobItem item)
    {
        if (string.IsNullOrEmpty(item.ApplyWarningsJson))
        {
            return Array.Empty<string>();
        }

        return JobJson.Deserialize<List<string>>(item.ApplyWarningsJson) ?? new List<string>();
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var text = value!;

        // CSV formula injection (CWE-1236): a view name like =HYPERLINK(...)
        // would execute when the report is opened in Excel. Prefix with a quote
        // so the cell stays text.
        var first = text[0];
        if (first is '=' or '+' or '-' or '@' or '\t' or '\r')
            text = "'" + text;

        text = text.Replace("\"", "\"\"");
        return text.IndexOf(',') >= 0 || text.IndexOf('"') >= 0 || text.IndexOf('\n') >= 0
            ? "\"" + text + "\""
            : text;
    }
}