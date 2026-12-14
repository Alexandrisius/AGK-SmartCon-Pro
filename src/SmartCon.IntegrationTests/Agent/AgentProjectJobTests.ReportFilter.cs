using System.Text.Json;
using Autodesk.Revit.DB;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.IntegrationTests.Support;
using SmartCon.Revit.Agent.Jobs;
using SmartCon.Revit.Agent.Jobs.Actions;
using SmartCon.Revit.Agent.Tools.Jobs;
using TUnit.Assertions;
using TUnit.Core;

namespace SmartCon.IntegrationTests.Agent;

/// <summary>
/// Интеграционные тесты фильтрации и идентификации упавших юнитов в <see cref="GetJobReportTool"/>
/// и <see cref="SetParametersJobAction"/>.
/// </summary>
public sealed partial class AgentProjectJobTests
{
    [Test]
    public async Task Job_ReportCompactAndStatusFilter_IdentifiesFailedUnitsUnambiguously()
    {
        var failingAction = new FailAtAction(_actions![0], failAtSeq: 2);
        var failingRunner = new JobRunner(Store, new IJobAction[] { failingAction }, _transactions!);
        var specJson =
            "{\"select\":{\"type\":\"FloorPlan\",\"levelIds\":[" + _levelId +
            "]},\"rename\":{\"prefix\":\"FailRep_\"}}";
        var options = new JobOptions
        {
            BatchSize = 50,
            MaxItems = 1000,
            AllowLargeJob = true,
            SliceBudgetMs = 200,
            OnError = JobOnError.Continue,
            SavePolicy = JobSavePolicy.Never
        };

        var preview = failingRunner.Start(
            new JobSpec
            {
                DocumentId = DocumentId,
                Action = "rename_views",
                Mode = JobMode.Preview,
                Goal = "Verify compact report unitKey and status=failed filter",
                SpecJson = specJson,
                Options = options
            },
            Doc);
        await Assert.That(preview.Success).IsTrue();
        failingRunner.RunToCompletion(Doc, TimeSpan.FromMinutes(2));
        var previewRecord = await Store.GetAsync(preview.Job!.JobId, CancellationToken.None);
        var previewData = JobJson.Deserialize<JobPreview>(previewRecord!.PreviewJson)!;

        var apply = failingRunner.Start(
            new JobSpec
            {
                DocumentId = DocumentId,
                Action = "rename_views",
                Mode = JobMode.Apply,
                Goal = "Verify compact report unitKey and status=failed filter",
                SpecJson = specJson,
                Options = options,
                PreviewDigest = previewData.Digest
            },
            Doc);
        await Assert.That(apply.Success).IsTrue();
        failingRunner.RunToCompletion(Doc, TimeSpan.FromMinutes(2));

        var tool = new GetJobReportTool(
            Store,
            new JobReportBuilder(Store, new IJobAction[] { failingAction }),
            new StubRevitContext(Doc));
        var context = new AgentToolContext(
            new InlineAgentAwaitableEvent(),
            DocumentId,
            Guid.Empty);

        // Компактный отчёт с фильтром status=failed возвращает только упавший юнит с явным unitKey.
        using var failedArgs = JsonDocument.Parse(
            "{\"jobId\":\"" + apply.Job!.JobId.ToString("D") +
            "\",\"readBack\":false,\"compact\":true,\"status\":\"failed\"}");
        var failedResult = await tool.ExecuteAsync(context, failedArgs.RootElement, CancellationToken.None);

        await Assert.That(failedResult.Success).IsTrue();
        await Assert.That(failedResult.AffectedCount).IsEqualTo(1);
        var failedItems = failedResult.Data!.Value.GetProperty("items");
        await Assert.That(failedItems.GetArrayLength()).IsEqualTo(1);
        var failedRow = failedItems[0];
        await Assert.That(failedRow.GetProperty("seq").GetInt32()).IsEqualTo(2);
        await Assert.That(failedRow.GetProperty("status").GetString()).IsEqualTo("Failed");
        await Assert.That(failedRow.GetProperty("errorCode").GetString()).IsEqualTo("simulated_failure");
        await Assert.That(string.IsNullOrWhiteSpace(failedRow.GetProperty("unitKey").GetString())).IsFalse();

        // Фильтр status=stale опирается на ErrorCode == job_preview_stale (для обычной ошибки даёт 0 строк).
        using var staleArgs = JsonDocument.Parse(
            "{\"jobId\":\"" + apply.Job!.JobId.ToString("D") +
            "\",\"readBack\":false,\"compact\":true,\"status\":\"stale\"}");
        var staleResult = await tool.ExecuteAsync(context, staleArgs.RootElement, CancellationToken.None);
        await Assert.That(staleResult.Success).IsTrue();
        await Assert.That(staleResult.AffectedCount).IsEqualTo(0);
        await Assert.That(staleResult.Data!.Value.GetProperty("items").GetArrayLength()).IsEqualTo(0);

        // Для Done-строк в compact=true unitKey не сериализуется (null игнорируется ради экономии контекста).
        using var doneArgs = JsonDocument.Parse(
            "{\"jobId\":\"" + apply.Job!.JobId.ToString("D") +
            "\",\"readBack\":false,\"compact\":true,\"status\":\"done\",\"limit\":5}");
        var doneResult = await tool.ExecuteAsync(context, doneArgs.RootElement, CancellationToken.None);

        await Assert.That(doneResult.Success).IsTrue();
        await Assert.That(doneResult.AffectedCount).IsEqualTo(5);
        var doneItems = doneResult.Data!.Value.GetProperty("items");
        await Assert.That(doneItems.GetArrayLength()).IsEqualTo(5);
        await Assert.That(doneItems[0].TryGetProperty("unitKey", out _)).IsFalse();
    }

    [Test]
    public async Task SetParametersJobAction_LabelIncludesElementIdForUnambiguousDiagnosis()
    {
        var wallType = new FilteredElementCollector(Doc)
            .OfClass(typeof(WallType))
            .Cast<WallType>()
            .First();
        var typeId = wallType.Id.GetValue();

        var specJson =
            "{\"select\":{\"typeIds\":[" + typeId + "]}," +
            "\"parameter\":\"ALL_MODEL_MODEL\",\"builtInParameter\":\"ALL_MODEL_MODEL\"," +
            "\"scope\":\"type\",\"value\":\"LabelCheck\"}";
        var action = new SetParametersJobAction();
        var expansion = action.Expand(
            new JobActionContext
            {
                Document = Doc,
                DocumentId = DocumentId,
                JobId = Guid.NewGuid(),
                DryRun = true,
                SpecJson = specJson
            },
            specJson);

        await Assert.That(expansion.Success).IsTrue();
        await Assert.That(expansion.Units.Count).IsEqualTo(1);
        await Assert.That(expansion.Units[0].Label).Contains("#" + typeId);
    }
}
