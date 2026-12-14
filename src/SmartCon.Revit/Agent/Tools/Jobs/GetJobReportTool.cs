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
        InputSchemaJson = @"{""type"":""object"",""properties"":{""jobId"":{""type"":""string""},""format"":{""type"":""string"",""enum"":[""json"",""csv""]},""offset"":{""type"":""integer"",""minimum"":0},""limit"":{""type"":""integer"",""minimum"":1,""maximum"":5000},""readBack"":{""type"":""boolean"",""default"":true},""includeItems"":{""type"":""boolean"",""default"":true,""description"":""Set false for totals + errors only (no per-item page).""},""compact"":{""type"":""boolean"",""default"":false,""description"":""When true, return compact item rows (seq, label, status, errorCode, errorDetail) without heavy expected/actual JSON so 100+ units fit in one call.""}},""additionalProperties"":false}"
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

        JobReport? report;
        JobError? buildError = null;
        try
        {
            report = await context.Revit.RaiseAsync(
                _ => _builder.Build(
                    _revitContext.GetDocument(),
                    jobId.Value,
                    format.Equals("csv", StringComparison.OrdinalIgnoreCase) ? 0 : offset,
                    format.Equals("csv", StringComparison.OrdinalIgnoreCase) ? int.MaxValue : limit,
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

        if (format.Equals("csv", StringComparison.OrdinalIgnoreCase))
        {
            var csv = _builder.ToCsv(report);
            var path = WriteCsv(report.JobId, csv);
            return ToolResult.Ok(
                JobToolPayloads.Serialize(new
                {
                    jobId = report.JobId.ToString("D"),
                    csvPath = path,
                    rows = report.Items.Count,
                    state = report.State.ToString()
                }),
                "CSV report written: " + path + " (" + report.Items.Count + " rows)",
                affectedCount: report.Items.Count);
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
            offset = includeItems ? offset : 0,
            limit = includeItems ? limit : 0,
            hasMore = includeItems && report.HasMore,
            nextOffset = includeItems ? report.NextOffset : (int?)null,
            items = !includeItems
                ? null
                : compact
                    ? (object)report.Items.Select(item => new
                    {
                        seq = item.Seq,
                        label = item.Label,
                        status = item.Status,
                        errorCode = item.ErrorCode,
                        errorDetail = item.ErrorDetail
                    }).ToList()
                    : report.Items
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
            affectedCount: includeItems ? report.Items.Count : 0,
            warnings: report.Warnings.Count == 0 ? null : report.Warnings);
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