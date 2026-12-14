using System.Globalization;
using System.IO;
using System.Text.Json;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.Revit.Agent.Jobs;

namespace SmartCon.Revit.Agent.Tools.Jobs;

/// <summary>
/// Per-item report with an independent read-back: the operator sees what actually
/// changed, what was skipped, what failed and what no longer matches the model.
/// </summary>
public sealed class GetJobReportTool : IAgentTool
{
    private readonly IJobStore _store;
    private readonly JobReportBuilder _builder;
    private readonly IRevitContext _revitContext;

    public GetJobReportTool(IJobStore store, JobReportBuilder builder, IRevitContext revitContext)
    {
        _store = store;
        _builder = builder;
        _revitContext = revitContext;
    }

    public AgentToolDefinition Definition { get; } = new()
    {
        Name = "get_job_report",
        Description =
            "Returns the per-item report of a job: expected/actual/verified per unit, saved state, " +
            "failures grouped by errorCode and mismatches. includeItems=false returns totals + " +
            "errors only. format=csv writes a CSV file and returns its path. " +
            "Omit jobId for the most recent job of the active document.",
        Risk = AgentToolRisk.Read,
        SupportsDryRun = true,
        SupportsBulk = true,
        Category = "jobs",
        Tags = new[] { "job", "report", "diff", "csv", "verified", "mismatch" },
        TimeoutMs = 120000,
        InputSchemaJson = @"{""type"":""object"",""properties"":{""jobId"":{""type"":""string""},""format"":{""type"":""string"",""enum"":[""json"",""csv""]},""offset"":{""type"":""integer"",""minimum"":0},""limit"":{""type"":""integer"",""minimum"":1,""maximum"":5000},""readBack"":{""type"":""boolean"",""default"":true},""includeItems"":{""type"":""boolean"",""default"":true,""description"":""Set false for totals + errors only (no per-item page).""},""compact"":{""type"":""boolean"",""default"":false,""description"":""When true, return compact item rows (seq, label, status, plus unitKey/errorCode/errorDetail on non-Done rows) without heavy expected/actual JSON so 100+ units fit in one call.""},""status"":{""type"":""string"",""enum"":[""all"",""failed"",""skipped"",""done"",""mismatch"",""stale""],""default"":""all"",""description"":""Optional filter over returned items (e.g. 'failed' to inspect only failed units without paging through all done items).""}},""additionalProperties"":false}"
    };

    public async Task<ToolResult> ExecuteAsync(
        AgentToolContext context,
        JsonElement args,
        CancellationToken ct)
    {
        var (jobId, resolveError) = await JobToolResolution
            .ResolveAsync(_store, args, context.DocumentId, ct)
            .ConfigureAwait(false);
        if (resolveError is not null)
        {
            return resolveError;
        }

        if (jobId is null)
        {
            return ToolResult.Fail(
                JobErrorCodes.JobNotFound,
                "No job found for this document. [Action: call get_job_status to list recent jobs]");
        }

        var format = AgentJson.GetString(args, "format") ?? "json";
        var offset = AgentJson.GetInt(args, "offset", 0);
        var limit = Math.Min(Math.Max(AgentJson.GetInt(args, "limit", 100), 1), 5000);
        var readBack = AgentJson.GetBool(args, "readBack", true);
        var includeItems = AgentJson.GetBool(args, "includeItems", true);
        var compact = AgentJson.GetBool(args, "compact", false);
        var statusFilter = (AgentJson.GetString(args, "status") ?? "all").Trim();
        var filterByStatus = !string.IsNullOrEmpty(statusFilter)
                             && !statusFilter.Equals("all", StringComparison.OrdinalIgnoreCase);

        // При фильтрации по статусу или экспорте в CSV загружаем все юниты и применяем фильтр до пагинации/экспорта.
        var normalizedOffset = Math.Max(offset, 0);
        var fetchAll = format.Equals("csv", StringComparison.OrdinalIgnoreCase) || filterByStatus;

        JobReport? report;
        JobError? buildError = null;
        try
        {
            report = await context.Revit.RaiseAsync(
                _ => _builder.Build(
                    _revitContext.GetDocument(),
                    jobId.Value,
                    fetchAll ? 0 : normalizedOffset,
                    fetchAll ? int.MaxValue : limit,
                    readBack,
                    out buildError),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return ToolResult.Fail(
                "job_report_failed",
                ex.GetType().Name + ": " + ex.Message +
                " [Action: make sure the job's document is open, then retry]");
        }

        if (report is null)
        {
            return ToolResult.Fail(
                buildError?.Code ?? JobErrorCodes.JobNotFound,
                buildError?.ToMessage() ?? "Job '" + jobId.Value.ToString("D") + "' was not found");
        }

        // Фильтрацию по статусу применяем до ветки CSV и до пагинации JSON, чтобы оба формата вели себя одинаково.
        IReadOnlyList<JobReportItem> matchedItems = filterByStatus
            ? report.Items.Where(item => MatchesStatusFilter(item, statusFilter)).ToList()
            : report.Items;

        if (format.Equals("csv", StringComparison.OrdinalIgnoreCase))
        {
            var csv = _builder.ToCsv(matchedItems);
            var path = WriteCsv(report.JobId, csv);
            return ToolResult.Ok(
                JobToolPayloads.Serialize(new
                {
                    jobId = report.JobId.ToString("D"),
                    csvPath = path,
                    rows = matchedItems.Count,
                    statusFilter = filterByStatus ? statusFilter : null,
                    state = report.State.ToString()
                }),
                "CSV report written: " + path + " (" + matchedItems.Count + " rows)",
                affectedCount: matchedItems.Count);
        }

        IReadOnlyList<JobReportItem> visibleItems = matchedItems;
        var hasMore = report.HasMore;
        int? nextOffset = report.NextOffset;
        if (filterByStatus)
        {
            visibleItems = matchedItems.Skip(normalizedOffset).Take(limit).ToList();
            hasMore = normalizedOffset + visibleItems.Count < matchedItems.Count;
            nextOffset = hasMore ? normalizedOffset + visibleItems.Count : (int?)null;
        }

        var payload = new
        {
            jobId = report.JobId.ToString("D"),
            action = report.Action,
            state = report.State.ToString(),
            saved = report.Saved,
            volatileJob = report.Volatile,
            lastSavedCursor = report.LastSavedCursor,
            lastSavedAt = report.LastSavedAt,
            totals = report.Totals,
            readBack = report.ReadBack,
            truthful = report.Truthful,
            mismatchCount = report.MismatchCount,
            stale = report.Totals.Stale,
            appliedBefore = report.Totals.AppliedBefore,
            cancelled = report.Cancelled,
            interruptedUnits = report.InterruptedUnits,
            errors = report.Errors,
            warnings = report.Warnings,
            autoResolvedFailures = report.AutoResolvedFailures,
            autoResolvedByKind = report.AutoResolvedByKind,
            errorCode = report.ErrorCode,
            errorDetail = report.ErrorDetail,
            statusFilter = filterByStatus ? statusFilter : null,
            offset = includeItems ? normalizedOffset : 0,
            limit = includeItems ? limit : 0,
            hasMore = includeItems && hasMore,
            nextOffset = includeItems ? nextOffset : (int?)null,
            items = !includeItems
                ? null
                : compact
                    ? (object)visibleItems.Select(item =>
                    {
                        var isDone = string.Equals(item.Status, "Done", StringComparison.OrdinalIgnoreCase);
                        return new
                        {
                            seq = item.Seq,
                            unitKey = isDone ? null : item.UnitKey,
                            label = item.Label,
                            status = item.Status,
                            errorCode = item.ErrorCode,
                            errorDetail = item.ErrorDetail
                        };
                    }).ToList()
                    : visibleItems
        };

        var errorSummary = report.Errors.Count == 0
            ? string.Empty
            : " [" + string.Join(
                ", ", report.Errors.Select(group => group.ErrorCode + " ×" + group.Count)) + "]";
        var message = "Report: " + report.Totals.Done + " done, " + report.Totals.Skipped +
                      " skipped, " + report.Totals.Failed + " failed, " + report.Totals.Mismatch +
                      " mismatch" +
                      (report.Totals.NotVerifiable > 0
                          ? ", " + report.Totals.NotVerifiable + " not verifiable (instance/element refs)"
                          : string.Empty) +
                      (report.AutoResolvedFailures > 0
                          ? ", " + report.AutoResolvedFailures + " AUTO-RESOLVED Revit dialog(s)" +
                            (report.AutoResolvedByKind is { Count: > 0 }
                                ? " (" + string.Join(", ", report.AutoResolvedByKind.Take(5).Select(p => p.Key + " ×" + p.Value)) +
                                  (report.AutoResolvedByKind.Count > 5 ? ", …" : string.Empty) + ")"
                                : " (see warnings)")
                          : string.Empty) +
                      (report.Saved ? ", saved" : ", NOT saved") +
                      (report.Cancelled ? ", CANCELLED (" + report.InterruptedUnits + " not applied)" : string.Empty) +
                      (report.Totals.Stale > 0 ? ", stale=" + report.Totals.Stale + " (rerun preview)" : string.Empty) +
                      (!report.ReadBack
                          ? ", read-back skipped"
                          : report.Truthful
                              ? ", read-back verified"
                              : ", READ-BACK MISMATCH") +
                      errorSummary;

        return ToolResult.Ok(
            JobToolPayloads.Serialize(payload),
            message,
            affectedCount: includeItems ? visibleItems.Count : 0,
            warnings: report.Warnings.Count == 0 ? null : report.Warnings);
    }

    /// <summary>
    /// Проверяет соответствие строки отчёта фильтру <c>status</c>.
    /// Учитывает, что <c>stale</c>-юниты хранятся со статусом <c>Failed</c> и кодом
    /// <see cref="JobErrorCodes.PreviewStale"/>.
    /// </summary>
    private static bool MatchesStatusFilter(JobReportItem item, string statusFilter)
    {
        if (statusFilter.Equals("stale", StringComparison.OrdinalIgnoreCase))
            return string.Equals(item.ErrorCode, JobErrorCodes.PreviewStale, StringComparison.Ordinal);

        return string.Equals(item.Status, statusFilter, StringComparison.OrdinalIgnoreCase);
    }

    private static string WriteCsv(Guid jobId, string csv)
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SmartCon", "Agent", "reports");
        Directory.CreateDirectory(directory);

        var path = Path.Combine(
            directory,
            jobId.ToString("D") + "-" +
            DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".csv");
        File.WriteAllText(path, csv, System.Text.Encoding.UTF8);
        return path;
    }
}