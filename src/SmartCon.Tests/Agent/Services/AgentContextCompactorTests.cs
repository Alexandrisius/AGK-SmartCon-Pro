using SmartCon.Agent.Services;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces.Agent;
using Xunit;

namespace SmartCon.Tests.Agent.Services;

public sealed partial class AgentContextCompactorTests
{
    private const int Budget = 10_000;
    private const double Threshold = 0.3;

    private static readonly Guid Session = Guid.Parse(
        "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    [Fact]
    public async Task OutputReserve_LowersTheCompactionTrigger()
    {
        var compactor = new AgentContextCompactor(new FakeSummarizer());
        var messages = new List<AgentMessage>
        {
            AssistantCall("c1", "get_test"),
            AgentMessage.ToolResult("c1", LargeToolPayload(2_500)),
            AssistantCall("c2", "get_test"),
            AgentMessage.ToolResult("c2", LargeToolPayload(50))
        };
        Func<IReadOnlyList<AgentMessage>, int> estimator = _ => 8_500;
        Func<IReadOnlyList<AgentMessage>, int> postEstimator = _ => 5_000;

        var withoutReserve = await compactor.CompactAsync(
            Request(
                messages,
                keepRecentToolResults: 1,
                threshold: 1.0,
                estimator: estimator,
                postEstimator: postEstimator),
            CancellationToken.None);
        var withReserve = await compactor.CompactAsync(
            Request(
                messages,
                keepRecentToolResults: 1,
                outputReserveTokens: 2_000,
                threshold: 1.0,
                estimator: estimator,
                postEstimator: postEstimator),
            CancellationToken.None);

        Assert.False(withoutReserve.Changed); // limit 10000 > 8500
        Assert.True(withReserve.Changed);     // limit 8000 < 8500
    }

    [Fact]
    public async Task BelowThreshold_DoesNothing()
    {
        var summarizer = new FakeSummarizer();
        var compactor = new AgentContextCompactor(summarizer);
        var messages = new List<AgentMessage> { AgentMessage.User("привет") };

        var result = await compactor.CompactAsync(Request(messages), CancellationToken.None);

        Assert.False(result.Changed);
        var message = Assert.Single(result.Messages);
        Assert.Equal("привет", message.Content);
        Assert.Empty(summarizer.Inputs);
    }

    [Fact]
    public async Task OverBudget_MasksOldToolResultsOnly()
    {
        var summarizer = new FakeSummarizer();
        var compactor = new AgentContextCompactor(summarizer);
        var messages = new List<AgentMessage>();
        var large = LargeToolPayload(12_000);
        var small = LargeToolPayload(50);

        for (var index = 0; index < 10; index++)
        {
            messages.Add(AssistantCall("call_" + index, "get_test"));
            messages.Add(AgentMessage.ToolResult(
                "call_" + index, index < 4 ? large : small));
        }

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentToolResults: 6), CancellationToken.None);

        Assert.True(result.Changed);
        Assert.False(result.Summarized);
        Assert.Empty(summarizer.Inputs);
        Assert.Equal(4, result.MaskedCount);
        var toolMessages = result.Messages.Where(m => m.Role == AgentRole.Tool).ToList();
        Assert.Equal(10, toolMessages.Count);
        Assert.Equal(4, toolMessages.Count(m =>
            m.Content!.Contains("\"compacted\":true", StringComparison.Ordinal)));
        Assert.Equal(6, toolMessages.Count(m =>
            !m.Content!.Contains("\"compacted\":true", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task MaskedDigest_KeepsTheResultHandle()
    {
        var summarizer = new FakeSummarizer();
        var compactor = new AgentContextCompactor(summarizer);
        var messages = new List<AgentMessage>();
        for (var index = 0; index < 4; index++)
        {
            messages.Add(AssistantCall("call_" + index, "get_test"));
            messages.Add(AgentMessage.ToolResult(
                "call_" + index,
                "{\"success\":true,\"affectedCount\":3,\"data\":{\"truncated\":true," +
                "\"resultHandle\":\"call_" + index + "\",\"items\":\"" +
                new string('x', 9000) + "\"}}"));
        }

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentToolResults: 0), CancellationToken.None);

        Assert.Equal(4, result.MaskedCount);
        Assert.Contains("\"resultHandle\":\"call_0\"", result.Messages[1].Content, StringComparison.Ordinal);
        Assert.Contains("read_tool_result", result.Messages[1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProtectedTools_AreNeverMasked()
    {
        var summarizer = new FakeSummarizer();
        var compactor = new AgentContextCompactor(summarizer);
        var large = LargeToolPayload(3000);
        var messages = new List<AgentMessage>
        {
            AssistantCall("plan", "execute_plan"),
            AgentMessage.ToolResult("plan", large),
            AssistantCall("read", "read_tool_result"),
            AgentMessage.ToolResult("read", large)
        };
        for (var index = 0; index < 4; index++)
        {
            messages.Add(AssistantCall("call_" + index, "get_test"));
            messages.Add(AgentMessage.ToolResult("call_" + index, large));
        }

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentToolResults: 0), CancellationToken.None);

        var toolMessages = result.Messages.Where(m => m.Role == AgentRole.Tool).ToList();
        Assert.Contains(toolMessages, m => m.ToolCallId == "plan"
            && m.Content!.Contains("original", StringComparison.Ordinal));
        Assert.Contains(toolMessages, m => m.ToolCallId == "read"
            && m.Content!.Contains("original", StringComparison.Ordinal));
        Assert.Equal(4, result.MaskedCount);
    }

    [Fact]
    public async Task Checkpoint_LosingALoadToolPackSkill_ReportsThePackForResend()
    {
        // #455: a load_tool_pack result is protected from masking, but a checkpoint
        // drops it with the covered prefix anyway. The compaction must report the
        // pack, so the orchestrator unmarks it and the manual is re-sent instead of
        // the model working without the rules for the rest of the chat.
        var summarizer = new FakeSummarizer { Result = "CHECKPOINT" };
        var compactor = new AgentContextCompactor(summarizer);
        var messages = new List<AgentMessage>
        {
            AssistantCall("lp", "load_tool_pack"),
            AgentMessage.ToolResult("lp", LoadToolPackResultWithSkill("filters"))
        };
        for (var index = 0; index < 8; index++)
        {
            messages.Add(AgentMessage.User("шаг " + index + " " + new string('я', 4000)));
            messages.Add(AgentMessage.Assistant("ответ " + index));
        }

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentMessages: 2), CancellationToken.None);

        Assert.True(result.Summarized);
        Assert.Contains("filters", result.SkillPacksToResend);
    }

    [Fact]
    public async Task Checkpoint_KeepsTheTailSkill_NoResendReported()
    {
        var summarizer = new FakeSummarizer { Result = "CHECKPOINT" };
        var compactor = new AgentContextCompactor(summarizer);
        var messages = new List<AgentMessage>();
        for (var index = 0; index < 8; index++)
        {
            messages.Add(AgentMessage.User("шаг " + index + " " + new string('я', 4000)));
            messages.Add(AgentMessage.Assistant("ответ " + index));
        }

        messages.Add(AssistantCall("lp", "load_tool_pack"));
        messages.Add(AgentMessage.ToolResult("lp", LoadToolPackResultWithSkill("filters")));

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentMessages: 2), CancellationToken.None);

        Assert.True(result.Summarized);
        Assert.Empty(result.SkillPacksToResend);
    }

    [Fact]
    public async Task Masking_DigestedWriteSkill_ReportsThePackForResend()
    {
        // #455: the first write of a pack tool carries the manual at the root
        // level. Masking replaces it with a digest (pack name only,
        // skillsDropped=true): the markdown is gone, so the pack must be re-sent.
        var summarizer = new FakeSummarizer();
        var compactor = new AgentContextCompactor(summarizer);
        var messages = new List<AgentMessage>();
        var withSkill = WriteResultWithSkill("views", 12_000);
        var small = LargeToolPayload(50);

        for (var index = 0; index < 10; index++)
        {
            messages.Add(AssistantCall("call_" + index, "rename_views"));
            messages.Add(AgentMessage.ToolResult(
                "call_" + index, index < 4 ? withSkill : small));
        }

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentToolResults: 6), CancellationToken.None);

        Assert.False(result.Summarized);
        Assert.Equal(4, result.MaskedCount);
        Assert.Contains("views", result.SkillPacksToResend);
        var digested = result.Messages.First(message => message.Role == AgentRole.Tool);
        Assert.Contains("\"skillsDropped\":true", digested.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Projection_MaskedWriteSkill_ReportsThePackForResend()
    {
        var compactor = new AgentContextCompactor(new FakeSummarizer());
        var messages = new List<AgentMessage>();
        for (var index = 0; index < 4; index++)
        {
            messages.Add(AssistantCall("call_" + index, "rename_views"));
            messages.Add(AgentMessage.ToolResult(
                "call_" + index, WriteResultWithSkill("views", 12_000)));
        }

        var result = await compactor.ProjectAsync(
            Request(messages, keepRecentToolResults: 0, minMaskSavings: 1),
            CancellationToken.None);

        Assert.Equal(4, result.MaskedCount);
        Assert.Contains("views", result.SkillPacksToResend);
    }

    [Fact]
    public async Task OverBudget_SummarizesAndPinsConstraints()
    {
        var summarizer = new FakeSummarizer { Result = "1. Goal\n2. Constraints" };
        var compactor = new AgentContextCompactor(summarizer);
        var messages = new List<AgentMessage>();
        for (var index = 0; index < 8; index++)
        {
            messages.Add(AgentMessage.User(
                "FACT: fact-" + index + " " + new string('я', 6000)));
            messages.Add(AgentMessage.Assistant("шаг " + index));
        }

        var state = new WorkingState { Goal = "переименовать виды" };
        state.Constraints.Add("не трогать листы");

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentMessages: 2, workingState: state),
            CancellationToken.None);

        Assert.True(result.Summarized);
        Assert.NotNull(result.Summary);
        Assert.Contains("не трогать листы", result.Summary!, StringComparison.Ordinal);
        Assert.Contains("переименовать виды", result.Summary!, StringComparison.Ordinal);
        Assert.Equal(AgentRole.System, result.Messages[0].Role);
        Assert.Contains("<conversation_checkpoint>", result.Messages[0].Content, StringComparison.Ordinal);
        Assert.True(result.Messages.Count <= 3);
        Assert.All(
            summarizer.Inputs,
            input => Assert.Contains("FACT: fact-", input, StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckpointTail_DoesNotStartWithAnOrphanToolResult()
    {
        var summarizer = new FakeSummarizer { Result = "summary" };
        var compactor = new AgentContextCompactor(summarizer);
        var messages = new List<AgentMessage>();
        for (var index = 0; index < 6; index++)
        {
            messages.Add(AgentMessage.User(new string('я', 5000)));
            messages.Add(AssistantCall("call_" + index, "get_test"));
            messages.Add(AgentMessage.ToolResult("call_" + index, LargeToolPayload(100)));
        }

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentMessages: 1, keepRecentToolResults: 0),
            CancellationToken.None);

        Assert.True(result.Summarized);
        Assert.NotEqual(AgentRole.Tool, result.Messages[1].Role);
    }

    [Fact]
    public async Task SummarizerFailure_FallsBackAndOpensTheCircuitBreaker()
    {
        var summarizer = new FakeSummarizer { Failure = new InvalidOperationException("boom") };
        var compactor = new AgentContextCompactor(summarizer);
        var messages = BuildLargeHistory();

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var result = await compactor.CompactAsync(
                Request(messages, keepRecentMessages: 2), CancellationToken.None);
            Assert.True(result.Fallback);
            Assert.False(result.Summarized);
            Assert.NotEmpty(result.Messages);
        }

        Assert.Equal(3, summarizer.Inputs.Count);
    }

    [Fact]
    public async Task LongSummaryInput_IsChunkedUnderTheCap()
    {
        var summarizer = new FakeSummarizer { Result = "part" };
        var settings = new SmartCon.Agent.Services.Llm.AgentLlmSettings
        {
            SummaryMaxInputTokens = 4_000
        };
        var compactor = new AgentContextCompactor(summarizer, settings);
        var messages = new List<AgentMessage>();
        for (var index = 0; index < 20; index++)
            messages.Add(AgentMessage.User("шаг " + index + " " + new string('я', 3000)));
        messages.Add(AgentMessage.User("дальше"));

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentMessages: 1), CancellationToken.None);

        Assert.True(result.Summarized);
        Assert.True(summarizer.Inputs.Count > 1);
        Assert.All(
            summarizer.Inputs,
            input => Assert.True(
                AgentTokenEstimator.EstimateText(input) <= 4_000,
                "chunk tokens=" + AgentTokenEstimator.EstimateText(input)));
    }

    [Fact]
    public async Task Checkpoint_IsPersistedWithTheActualCoveredPrefix()
    {
        var summarizer = new FakeSummarizer { Result = "summary" };
        var store = new InMemoryCompactionStore();
        var compactor = new AgentContextCompactor(summarizer, store: store);

        var messages = BuildLargeHistory();
        var result = await compactor.CompactAsync(
            Request(messages, keepRecentMessages: 2, baseRowId: 10),
            CancellationToken.None);

        Assert.True(result.Summarized);
        var saved = Assert.Single(store.Saved);
        Assert.Equal(24, saved.ToRowId);
        Assert.Equal(11, saved.FromRowId);
        Assert.Equal(Session, saved.SessionId);
        Assert.Equal(result.Summary, saved.Summary);
        Assert.Equal(
            AgentCompactionHash.Compute(messages.Take(14).ToList()),
            saved.SourcePrefixHash);

        var fullHistory = new List<AgentMessage>();
        for (var index = 0; index < 10; index++)
            fullHistory.Add(AgentMessage.User("before-" + index).WithSessionIndex(index + 1));
        fullHistory.AddRange(messages);
        Assert.True(AgentCompactionHash.Validate(saved, fullHistory));
    }

    [Fact]
    public async Task SummaryPath_SkipsSummarizerAfterThreeFailures()
    {
        var summarizer = new FakeSummarizer { Failure = new InvalidOperationException("down") };
        var compactor = new AgentContextCompactor(summarizer);
        var messages = BuildLargeHistory();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await compactor.CompactAsync(
                Request(messages, keepRecentMessages: 2), CancellationToken.None);
        }

        var fourth = await compactor.CompactAsync(
            Request(messages, keepRecentMessages: 2), CancellationToken.None);

        Assert.True(fourth.Fallback);
        Assert.Equal(3, summarizer.Inputs.Count);
    }

    private static AgentCompactionRequest Request(
        IReadOnlyList<AgentMessage> messages,
        int keepRecentToolResults = 6,
        int keepRecentMessages = 8,
        int keepRecentTokens = 0,
        WorkingState? workingState = null,
        int baseRowId = 0,
        int minMaskSavings = 0,
        int reserveTokens = 0,
        int outputReserveTokens = 0,
        double threshold = Threshold,
        IReadOnlyList<AgentMessage>? rawHistory = null,
        Func<IReadOnlyList<AgentMessage>, int>? estimator = null,
        Func<IReadOnlyList<AgentMessage>, int>? postEstimator = null,
        bool allowCheckpoint = true) =>
        new()
        {
            Messages = messages,
            ContextBudgetTokens = Budget,
            Threshold = threshold,
            KeepRecentToolResults = keepRecentToolResults,
            KeepRecentMessages = keepRecentMessages,
            KeepRecentTokens = keepRecentTokens,
            HardShrinkMessages = 2,
            BaseRowId = baseRowId,
            MinMaskSavingsTokens = minMaskSavings,
            ReserveTokens = reserveTokens,
            OutputReserveTokens = outputReserveTokens,
            RawHistory = rawHistory,
            Estimator = estimator,
            PostEstimator = postEstimator,
            AllowCheckpoint = allowCheckpoint,
            SessionId = Session,
            WorkingState = workingState
        };

    private static List<AgentMessage> BuildLargeHistory()
    {
        var messages = new List<AgentMessage>();
        for (var index = 0; index < 8; index++)
        {
            messages.Add(AgentMessage.User(
                "FACT: fact-" + index + " " + new string('я', 6000)));
            messages.Add(AgentMessage.Assistant("шаг " + index));
        }

        for (var index = 0; index < messages.Count; index++)
            messages[index] = messages[index].WithSessionIndex(index + 11);

        return messages;
    }

    private static AgentMessage AssistantCall(string id, string name) =>
        AgentMessage.Assistant(
            null,
            new[] { new AgentToolCall { Id = id, Name = name, ArgumentsJson = "{}" } });

    private static string LargeToolPayload(int padding) =>
        "{\"success\":true,\"message\":\"original\",\"affectedCount\":2,\"data\":{\"items\":\"" +
        new string('x', padding) + "\"}}";

    /// <summary>Payload shape of a load_tool_pack result that delivered a skill.</summary>
    private static string LoadToolPackResultWithSkill(string pack) =>
        "{\"success\":true,\"message\":\"Loaded 4 tool(s) for the next round.\"," +
        "\"affectedCount\":0,\"data\":{\"loaded\":[\"list_filters\"]," +
        "\"skills\":[{\"pack\":\"" + pack + "\",\"markdown\":\"## Пак " + pack +
        "\\n### Карта тулов\\nmanual body\"}],\"appliedTo\":\"next_round\"}}";

    /// <summary>Payload shape of a first write whose pack skill was attached.</summary>
    private static string WriteResultWithSkill(string pack, int padding) =>
        "{\"success\":true,\"message\":\"renamed\",\"affectedCount\":2," +
        "\"data\":{\"changed\":[\"" + new string('x', padding) + "\"]}," +
        "\"skills\":[{\"pack\":\"" + pack + "\",\"markdown\":\"## Пак " + pack +
        " — manual body\"}]}";

    [Fact]
    public async Task Masking_OldLoadToolPackResult_IsMaskedAndSkillPacksAreReportedForResend()
    {
        var summarizer = new FakeSummarizer();
        var compactor = new AgentContextCompactor(summarizer);
        var small = LargeToolPayload(50);
        var messages = new List<AgentMessage>
        {
            AssistantCall("lp", "load_tool_pack"),
            AgentMessage.ToolResult("lp", LoadToolPackResultWithSkill("filters"))
        };
        for (var index = 0; index < 4; index++)
        {
            messages.Add(AssistantCall("call_" + index, "get_test"));
            messages.Add(AgentMessage.ToolResult("call_" + index, LargeToolPayload(3000)));
        }
        messages.Add(AssistantCall("recent", "get_test"));
        messages.Add(AgentMessage.ToolResult("recent", small));

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentToolResults: 1), CancellationToken.None);

        var lpMessage = Assert.Single(result.Messages, m => m.ToolCallId == "lp");
        Assert.DoesNotContain("## Пак filters", lpMessage.Content!, StringComparison.Ordinal);
        Assert.Contains("filters", result.SkillPacksToResend);
    }

    /// <summary>Старый execute_plan (например, dryRun-превью) маскируется при наличии более нового execute_plan.</summary>
    [Fact]
    public async Task EarlierExecutePlan_IsMaskedWhenLaterExecutePlanExists()
    {
        var summarizer = new FakeSummarizer();
        var compactor = new AgentContextCompactor(summarizer);
        var large = LargeToolPayload(3000);
        var messages = new List<AgentMessage>
        {
            AssistantCall("plan_preview", "execute_plan"),
            AgentMessage.ToolResult("plan_preview", large),
            AssistantCall("plan_apply", "execute_plan"),
            AgentMessage.ToolResult("plan_apply", large)
        };
        for (var index = 0; index < 4; index++)
        {
            messages.Add(AssistantCall("call_" + index, "get_test"));
            messages.Add(AgentMessage.ToolResult("call_" + index, large));
        }

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentToolResults: 0, allowCheckpoint: false), CancellationToken.None);

        var toolMessages = result.Messages.Where(m => m.Role == AgentRole.Tool).ToList();
        Assert.Contains(toolMessages, m => m.ToolCallId == "plan_preview"
            && m.Content!.Contains("\"compacted\":true", StringComparison.Ordinal));
        Assert.Contains(toolMessages, m => m.ToolCallId == "plan_apply"
            && m.Content!.Contains("original", StringComparison.Ordinal));
    }

    /// <summary>Если после Шага 1 (маскирования) контекст всё ещё превышает 80% лимита, компактор переходит к Шагу 2.</summary>
    [Fact]
    public async Task MaskingLeavingAboveTargetRatio_EscalatesToCheckpointSummary()
    {
        var summarizer = new FakeSummarizer { Result = "COMPACT_CHECKPOINT" };
        var compactor = new AgentContextCompactor(summarizer);
        var messages = new List<AgentMessage>();
        // Создаём историю с тяжёлыми user-сообщениями и одним маскируемым tool-ответом:
        // маскирование сработает, но оставит >80% лимита -> должен запуститься Шаг 2 (Checkpoint Summary).
        for (var i = 0; i < 6; i++)
        {
            messages.Add(AgentMessage.User("user-block-" + i + " " + new string('я', 1200)).WithSessionIndex(i * 2 + 1));
            messages.Add(AgentMessage.Assistant("ok-" + i).WithSessionIndex(i * 2 + 2));
        }
        messages.Add(AssistantCall("call_0", "get_test").WithSessionIndex(13));
        messages.Add(AgentMessage.ToolResult("call_0", LargeToolPayload(4000)).WithSessionIndex(14));

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentToolResults: 0, keepRecentMessages: 2, allowCheckpoint: true),
            CancellationToken.None);

        Assert.True(result.Summarized);
        Assert.Single(summarizer.Inputs);
    }

    internal sealed class FakeSummarizer : IAgentSummarizer
    {
        public List<string> Inputs { get; } = new();

        public string Result { get; set; } = "summary";

        public Exception? Failure { get; set; }

        public Task<string> SummarizeAsync(
            string input,
            int maxOutputTokens,
            CancellationToken ct)
        {
            Inputs.Add(input);
            if (Failure is not null)
                throw Failure;

            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Result);
        }
    }

    internal sealed class InMemoryCompactionStore : IAgentCompactionStore
    {
        public List<AgentCompactionRecord> Saved { get; } = new();

        public Task SaveAsync(AgentCompactionRecord record, CancellationToken ct)
        {
            Saved.Add(record);
            return Task.CompletedTask;
        }

        public Task<AgentCompactionRecord?> GetLatestAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(Saved.Count == 0 ? null : Saved[^1]);
    }
}
