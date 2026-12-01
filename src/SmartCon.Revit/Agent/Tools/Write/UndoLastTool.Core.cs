using System.Globalization;
using System.Text.Json;
using Autodesk.Revit.DB;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.Core.Threading;

namespace SmartCon.Revit.Agent.Tools.Write;

/// <summary>
/// Базовые помощники для всех зон отката: безопасная обёртка реверта, фабрика отчётов,
/// резолв элемента (сначала UniqueId, затем ElementId) и восстановление instance/type параметров.
/// </summary>
public sealed partial class UndoLastTool
{
    /// <summary>
    /// Выполняет предпросмотр (dry-run) одного сэта в общей транзакции отката <c>undo_until</c>
    /// с использованием предзагруженных деталей, без обращений к БД на потоке Revit.
    /// </summary>
    internal void ApplyChainSetForDryRun(
        Document doc,
        ChangeSetDetails details,
        WriteOutcome outcome,
        bool force,
        CancellationToken ct,
        AgentWorksharingScope worksharing)
    {
        var args = AgentJson.Serialize(new
        {
            changeSetId = details.Header.Id.ToString("D"),
            force,
            dryRun = true
        });

        _chainDetails = details;
        try
        {
            UseWorksharingScope(worksharing);
            Apply(doc, args, outcome, dryRun: true, ct);
            // Для сэтов семейств откат и его dry-run план формируются в AfterTransaction.
            AfterTransaction(doc, args, dryRun: true, outcome, ct);
        }
        finally
        {
            _chainDetails = null;
            UseWorksharingScope(AgentWorksharingScope.None);
        }
    }

    /// <summary>
    /// Выполняет откат одного сэта цепочки <c>undo_until</c> на потоке Revit в собственной транзакции
    /// без вложенного вызова тестового seam и синхронной блокировки сохранения.
    /// </summary>
    internal (WriteOutcome Outcome, ToolResult Result) ExecuteChainSetOnRevitThread(
        Document document,
        string expectedDocumentId,
        ChangeSetDetails details,
        bool force,
        AgentWorksharingScope worksharing,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(expectedDocumentId)
            && !string.Equals(
                AgentDocumentIdentity.GetDocumentId(document),
                expectedDocumentId,
                StringComparison.Ordinal))
        {
            var mismatch = WriteOutcome.Fail(
                "document_changed",
                "The active document changed while the request was running. " +
                "Start a new request in the current document.");
            return (mismatch, BuildResult(mismatch, dryRun: false));
        }

        if (document.IsReadOnly)
        {
            var readOnly = WriteOutcome.Fail(
                "document_read_only",
                "The active document is read-only and cannot be modified.");
            return (readOnly, BuildResult(readOnly, dryRun: false));
        }

        var args = AgentJson.Serialize(new
        {
            changeSetId = details.Header.Id.ToString("D"),
            force,
            dryRun = false
        });

        var outcome = new WriteOutcome
        {
            DocumentPath = document.PathName,
            RevitVersion = document.Application.VersionNumber,
            DocumentVersion = AgentDocumentState.Capture(document)
        };

        _chainDetails = details;
        try
        {
            UseWorksharingScope(worksharing);
            outcome.Data["worksharing"] = worksharing.ToPayload();
            ExecuteInTransaction(document, args, dryRun: false, outcome, ct);
            AfterTransaction(document, args, dryRun: false, outcome, ct);
            return (outcome, BuildResult(outcome, dryRun: false));
        }
        finally
        {
            _chainDetails = null;
            UseWorksharingScope(AgentWorksharingScope.None);
        }
    }

    /// <summary>
    /// Возвращает подсказку перенаправления на <c>rollback_job</c>, если последняя запись
    /// в документ выполнена через job-движок (асинхронная проверка до выхода на поток Revit).
    /// </summary>
    internal static async Task<string?> TryGetAppliedJobRedirectAsync(
        IJobStore? jobs,
        string documentId,
        CancellationToken ct,
        DateTime? after = null)
    {
        IReadOnlyList<JobRecord>? recent = null;
        try
        {
            if (jobs is not null)
                recent = await jobs.ListRecentAsync(documentId, 5, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // При недоступности хранилища задач продолжаем обычный путь отката сэтов.
        }

        return FormatJobRedirect(recent, after);
    }

    /// <summary>
    /// Синхронный fallback проверки <c>rollback_job</c> для вызова внутри <c>Apply</c>.
    /// </summary>
    private string? LastAppliedJobRedirect(string documentId, CancellationToken ct, DateTime? after = null)
    {
        IReadOnlyList<JobRecord>? recent = null;
        try
        {
            if (_jobs is not null)
                recent = AsyncBridge.RunSync(() => _jobs.ListRecentAsync(documentId, 5, ct));
        }
        catch (Exception)
        {
            // При недоступности хранилища задач продолжаем обычный путь отката сэтов.
        }

        return FormatJobRedirect(recent, after);
    }

    private static string? FormatJobRedirect(IReadOnlyList<JobRecord>? recent, DateTime? after)
    {
        if (recent is null || recent.Count == 0)
            return null;

        foreach (var job in recent)
        {
            if (job.State is not (JobState.Completed
                or JobState.CompletedWithFailures
                or JobState.CompletedUnverified
                or JobState.Interrupted))
            {
                continue;
            }

            var finished = job.FinishedAt ?? job.UpdatedAt;
            if (after.HasValue && finished <= after.Value)
                continue;

            var totals = JobJson.Deserialize<JobTotals>(job.TotalsJson);
            var applied = (totals?.Done ?? 0) + (totals?.Mismatch ?? 0);
            if (applied <= 0)
                continue;

            return "The last write of this document is the JOB " + job.JobId.ToString("D") +
                   " (" + job.Spec.Action + ", " + applied + " unit(s) applied, finished " + finished +
                   ") - jobs are reverted by the job engine, not by undo_last. [Action: call " +
                   "rollback_job(jobId=\"" + job.JobId.ToString("D") + "\") - or list the recent jobs " +
                   "with get_job_status]";
        }

        return null;
    }

    private static (bool Ok, string? ErrorCode, string? Reason) RevertSafely(
        Document doc,
        Element element,
        ChangeItem item,
        bool force)
    {
        try
        {
            return Revert(doc, element, item, force);
        }
        catch (Exception ex)
        {
            return (false, "revert_failed", ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static WriteItemReport CreateReport(ChangeItem item) => new()
    {
        Id = item.ElementId,
        Name = item.ParameterName,
        OldValue = item.NewValue,
        NewValue = item.OldValue
    };

    private static HashSet<long>? ParseIdSet(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var ids = JsonSerializer.Deserialize<long[]>(json!);
            return ids is null ? null : new HashSet<long>(ids);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (bool, string?, string?) RevertParameter(
        Document doc,
        Element element,
        ChangeItem item,
        bool force)
    {
        var key = item.ParameterName!;
        var typeScope = key.StartsWith("type:", StringComparison.Ordinal);
        var name = key.Substring(key.IndexOf(':') + 1);

        var resolution = AgentParameterWriteHelper.Resolve(
            doc,
            element,
            name,
            null,
            typeScope ? "type" : "instance");

        if (!resolution.Ok)
            return (false, resolution.ErrorCode, resolution.Reason);

        var parameter = resolution.Parameter!;
        var current = AgentParameterWriteHelper.RawValue(parameter);
        if (string.Equals(current, item.OldValue, StringComparison.Ordinal))
            return (false, null, "The parameter already matches the recorded previous value.");

        if (!force && !string.Equals(current, item.NewValue, StringComparison.Ordinal))
        {
            return (false, "undo_conflict",
                "Parameter '" + name + "' has the value '" + current +
                "' instead of '" + item.NewValue + "' — it was changed after the " +
                "operation (conflict).");
        }

        if (!AgentParameterWriteHelper.TrySet(
                parameter, item.OldValue, "raw", out var errorCode, out var reason))
        {
            return (false, errorCode, reason);
        }

        return (true, null, null);
    }

    internal static Element? ResolveElement(Document doc, ChangeItem item)
    {
        if (!string.IsNullOrEmpty(item.UniqueId))
        {
            var byUniqueId = doc.GetElement(item.UniqueId);
            if (byUniqueId is not null)
                return byUniqueId;
        }

        return item.ElementId.HasValue
            ? doc.GetElement(ElementIdCompat.Create(item.ElementId.Value))
            : null;
    }

    private static bool IsWorksharingSkip(string? errorCode) =>
        errorCode is "element_owned_by_other_user" or "element_out_of_date"
            or "element_deleted_in_central" or "element_checkout_denied";

    private static string IdText(ElementId id) => id == ElementId.InvalidElementId
        ? string.Empty
        : id.GetValue().ToString(CultureInfo.InvariantCulture);
}
