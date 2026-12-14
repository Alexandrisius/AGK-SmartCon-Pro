using SmartCon.Agent.Services;
using SmartCon.Core.Models.Agent;
using Xunit;

namespace SmartCon.Tests.Agent.Services;

/// <summary>
/// Проверяет сохранение дословных сообщений пользователя при компакции и экстренном усечении,
/// а также защиту коротких справочных ответов инструментов без <c>resultHandle</c> при маскировании.
/// </summary>
public sealed partial class AgentContextCompactorTests
{
    [Fact]
    public async Task Summary_PreservesFirstAndLatestUserMessagesVerbatimAcrossCompactions()
    {
        var summarizer = new FakeSummarizer { Result = "Краткое резюме шагов." };
        var compactor = new AgentContextCompactor(summarizer);

        var firstUserText = "ПЕРВАЯ ПОСТАНОВКА ЗАДАЧИ: " + new string('А', 600) + " — критическое правило #1.";
        var latestUserText = "АКТУАЛЬНОЕ ТЗ ЭТАПА 2: " + new string('Б', 600) + " — критическое правило #2.";

        var rawHistory = new List<AgentMessage>
        {
            AgentMessage.User(firstUserText).WithSessionIndex(1),
            AssistantCall("call_1", "get_test").WithSessionIndex(2),
            AgentMessage.ToolResult("call_1", LargeToolPayload(12_000)).WithSessionIndex(3),
            AgentMessage.User(latestUserText).WithSessionIndex(4),
            AssistantCall("call_2", "get_test").WithSessionIndex(5),
            AgentMessage.ToolResult("call_2", LargeToolPayload(12_000)).WithSessionIndex(6),
            AssistantCall("call_3", "get_test").WithSessionIndex(7),
            AgentMessage.ToolResult("call_3", LargeToolPayload(12_000)).WithSessionIndex(8),
            AssistantCall("call_4", "get_test").WithSessionIndex(9),
            AgentMessage.ToolResult("call_4", LargeToolPayload(12_000)).WithSessionIndex(10)
        };

        var request = new AgentCompactionRequest
        {
            Messages = rawHistory,
            RawHistory = rawHistory,
            ContextBudgetTokens = 10_000,
            Threshold = 0.3,
            KeepRecentToolResults = 1,
            KeepRecentMessages = 2,
            KeepRecentTokens = 500
        };

        var firstCompaction = await compactor.CompactAsync(request, CancellationToken.None);

        Assert.True(firstCompaction.Summarized);
        var checkpoint = firstCompaction.Messages[0].Content!;
        Assert.Contains("<user_messages_preserved>", checkpoint, StringComparison.Ordinal);
        Assert.Contains(firstUserText, checkpoint, StringComparison.Ordinal);
        Assert.Contains(latestUserText, checkpoint, StringComparison.Ordinal);

        // Повторная компакция поверх уже сжатой истории (без RawHistory): блок должен выжить.
        var secondWorking = new List<AgentMessage>(firstCompaction.Messages);
        for (var i = 5; i <= 8; i++)
        {
            secondWorking.Add(AssistantCall("call_" + i, "get_test").WithSessionIndex(10 + i * 2));
            secondWorking.Add(AgentMessage.ToolResult("call_" + i, LargeToolPayload(12_000)).WithSessionIndex(11 + i * 2));
        }

        var secondRequest = new AgentCompactionRequest
        {
            Messages = secondWorking,
            ContextBudgetTokens = 10_000,
            Threshold = 0.3,
            KeepRecentToolResults = 1,
            KeepRecentMessages = 2,
            KeepRecentTokens = 500
        };

        var secondCompaction = await compactor.CompactAsync(secondRequest, CancellationToken.None);

        Assert.True(secondCompaction.Summarized);
        var secondCheckpoint = secondCompaction.Messages[0].Content!;
        Assert.Contains(firstUserText, secondCheckpoint, StringComparison.Ordinal);
        Assert.Contains(latestUserText, secondCheckpoint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HardShrink_WithoutCheckpoint_PreservesFirstUserMessage()
    {
        var summarizer = new FakeSummarizer();
        var compactor = new AgentContextCompactor(summarizer);
        var firstUser = "Исходная цель пользователя, которую нельзя терять при HardShrink.";
        var messages = new List<AgentMessage> { AgentMessage.User(firstUser) };

        for (var i = 0; i < 6; i++)
        {
            // Длинные реплики ассистента не маскируются, поэтому компактор обязан дойти до HardShrink.
            messages.Add(AgentMessage.Assistant("Промежуточный отчёт #" + i + ": " + new string('x', 3_000)));
            messages.Add(AssistantCall("call_" + i, "get_test"));
            messages.Add(AgentMessage.ToolResult("call_" + i, LargeToolPayload(12_000)));
        }

        var request = new AgentCompactionRequest
        {
            Messages = messages,
            ContextBudgetTokens = 4_000,
            Threshold = 0.5,
            AllowCheckpoint = false,
            KeepRecentToolResults = 0,
            HardShrinkMessages = 2
        };

        var result = await compactor.CompactAsync(request, CancellationToken.None);

        Assert.True(result.Fallback);
        Assert.Contains(result.Messages, m => m.Role == AgentRole.User && m.Content == firstUser);
    }

    [Fact]
    public async Task MaskOldToolResults_SkipsShortResultsWithoutHandleAndMasksLargeOnes()
    {
        var summarizer = new FakeSummarizer();
        var compactor = new AgentContextCompactor(summarizer);

        var shortRef = "{\"success\":true,\"data\":{\"entries\":[{\"code\":\"RISVK.07.02\",\"breadcrumb\":\"Детали колодцев\"}]}}";
        var large = LargeToolPayload(12_000);
        var messages = new List<AgentMessage>
        {
            AssistantCall("call_short", "list_classification_entries"),
            AgentMessage.ToolResult("call_short", shortRef),
            AssistantCall("call_large_1", "get_test"),
            AgentMessage.ToolResult("call_large_1", large),
            AssistantCall("call_large_2", "get_test"),
            AgentMessage.ToolResult("call_large_2", large),
            AssistantCall("call_large_3", "get_test"),
            AgentMessage.ToolResult("call_large_3", large),
            AssistantCall("call_tail", "get_test"),
            AgentMessage.ToolResult("call_tail", LargeToolPayload(50))
        };

        var result = await compactor.CompactAsync(
            Request(messages, keepRecentToolResults: 1),
            CancellationToken.None);

        Assert.False(result.Summarized);
        // Короткий справочный ответ без resultHandle сохранён дословно, 3 больших замаскированы.
        Assert.Equal(3, result.MaskedCount);
        var shortMsg = result.Messages.First(m => m.ToolCallId == "call_short");
        Assert.Equal(shortRef, shortMsg.Content);
        Assert.DoesNotContain("\"compacted\":true", shortMsg.Content!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Summary_LongFirstAndExtras_NeverEvictsLatestUserRequest()
    {
        var summarizer = new FakeSummarizer { Result = "Краткое резюме." };
        var compactor = new AgentContextCompactor(summarizer);

        var first = "FIRST-BEGIN-" + new string('A', 7_500) + "-FIRST-END";
        var extra1 = "EXTRA1-" + new string('B', 6_000);
        var extra2 = "EXTRA2-" + new string('C', 6_000);
        var latest = "LATEST-BEGIN-" + new string('D', 7_500) + "-LATEST-END";

        var rawHistory = new List<AgentMessage>
        {
            AgentMessage.User(first).WithSessionIndex(1),
            AssistantCall("call_1", "get_test").WithSessionIndex(2),
            AgentMessage.ToolResult("call_1", LargeToolPayload(12_000)).WithSessionIndex(3),
            AgentMessage.User(extra1).WithSessionIndex(4),
            AgentMessage.User(extra2).WithSessionIndex(5),
            AgentMessage.User(latest).WithSessionIndex(6),
            AssistantCall("call_2", "get_test").WithSessionIndex(7),
            AgentMessage.ToolResult("call_2", LargeToolPayload(12_000)).WithSessionIndex(8),
            AssistantCall("call_3", "get_test").WithSessionIndex(9),
            AgentMessage.ToolResult("call_3", LargeToolPayload(12_000)).WithSessionIndex(10)
        };

        // Маленькое окно бюджета (totalBudget = 2_000 символов): первое и последнее должны поделить бюджет,
        // и последнее задание не имеет права быть вытесненным первым или промежуточными уточнениями.
        var request = new AgentCompactionRequest
        {
            Messages = rawHistory,
            RawHistory = rawHistory,
            ContextBudgetTokens = 6_000,
            Threshold = 0.3,
            KeepRecentToolResults = 1,
            KeepRecentMessages = 2,
            KeepRecentTokens = 400
        };

        var compacted = await compactor.CompactAsync(request, CancellationToken.None);

        Assert.True(compacted.Summarized);
        var checkpoint = compacted.Messages[0].Content!;
        Assert.Contains("[First user message in session]", checkpoint, StringComparison.Ordinal);
        Assert.Contains("FIRST-BEGIN-", checkpoint, StringComparison.Ordinal);
        Assert.Contains("[Latest user request]", checkpoint, StringComparison.Ordinal);
        Assert.Contains("LATEST-BEGIN-", checkpoint, StringComparison.Ordinal);
        Assert.Contains("-LATEST-END", checkpoint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Summary_WithoutRawHistory_KeepsOriginalFirstWhenNewUserArrivesInTailOrBeforeCut()
    {
        var summarizer = new FakeSummarizer { Result = "Резюме." };
        var compactor = new AgentContextCompactor(summarizer);

        var originalFirst = "ИСХОДНОЕ-ПЕРВОЕ-СООБЩЕНИЕ: главное правило всей сессии.";
        var previousCheckpoint = AgentMessage.System(
            "<conversation_checkpoint>\nСтарое резюме.\n\n" +
            "<user_messages_preserved>\n[First user message in session]\n" + originalFirst +
            "\n</user_messages_preserved>\n</conversation_checkpoint>");

        // Сценарий A: новое сообщение пользователя попало в живой хвост (>= cut), RawHistory не передан.
        var newTailUser = "Свежее короткое уточнение в живом хвосте.";
        var scenarioA = new List<AgentMessage>
        {
            previousCheckpoint,
            AssistantCall("call_a1", "get_test"),
            AgentMessage.ToolResult("call_a1", LargeToolPayload(12_000)),
            AssistantCall("call_a2", "get_test"),
            AgentMessage.ToolResult("call_a2", LargeToolPayload(12_000)),
            AssistantCall("call_a3", "get_test"),
            AgentMessage.ToolResult("call_a3", LargeToolPayload(12_000)),
            AgentMessage.User(newTailUser)
        };

        var resultA = await compactor.CompactAsync(new AgentCompactionRequest
        {
            Messages = scenarioA,
            ContextBudgetTokens = 8_000,
            Threshold = 0.3,
            KeepRecentToolResults = 1,
            KeepRecentMessages = 2,
            KeepRecentTokens = 500
        }, CancellationToken.None);

        Assert.True(resultA.Summarized);
        var checkpointA = resultA.Messages[0].Content!;
        Assert.Contains("[First user message in session]\n" + originalFirst, checkpointA, StringComparison.Ordinal);

        // Сценарий B: новое сообщение пользователя попало до cut, RawHistory не передан.
        var newBeforeCut = "Новое ТЗ второго этапа, оказавшееся до cut.";
        var scenarioB = new List<AgentMessage>
        {
            previousCheckpoint,
            AgentMessage.User(newBeforeCut),
            AssistantCall("call_b1", "get_test"),
            AgentMessage.ToolResult("call_b1", LargeToolPayload(12_000)),
            AssistantCall("call_b2", "get_test"),
            AgentMessage.ToolResult("call_b2", LargeToolPayload(12_000)),
            AssistantCall("call_b3", "get_test"),
            AgentMessage.ToolResult("call_b3", LargeToolPayload(12_000))
        };

        var resultB = await compactor.CompactAsync(new AgentCompactionRequest
        {
            Messages = scenarioB,
            ContextBudgetTokens = 8_000,
            Threshold = 0.3,
            KeepRecentToolResults = 1,
            KeepRecentMessages = 2,
            KeepRecentTokens = 500
        }, CancellationToken.None);

        Assert.True(resultB.Summarized);
        var checkpointB = resultB.Messages[0].Content!;
        Assert.Contains("[First user message in session]\n" + originalFirst, checkpointB, StringComparison.Ordinal);
        Assert.Contains("[Latest user request]\n" + newBeforeCut, checkpointB, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Summary_PreservesLargeSingleMultiStagePromptUpTo14kVerbatim()
    {
        var summarizer = new FakeSummarizer { Result = "Резюме первого блока." };
        var compactor = new AgentContextCompactor(summarizer);

        // Крупный единый многоэтапный промпт (~11 КБ) должен выжить 100% дословно без …[clipped]… на большом окне.
        var bigPrompt = "ЭТАП 1: " + new string('А', 5_400) + " — ЭТАП 3 СЕРЕДИНА — " + new string('Б', 5_400) + " :ЭТАП 6 КОНЕЦ";
        var rawHistory = new List<AgentMessage>
        {
            AgentMessage.User(bigPrompt).WithSessionIndex(1),
            AssistantCall("call_1", "get_test").WithSessionIndex(2),
            AgentMessage.ToolResult("call_1", LargeToolPayload(240_000)).WithSessionIndex(3),
            AssistantCall("call_2", "get_test").WithSessionIndex(4),
            AgentMessage.ToolResult("call_2", LargeToolPayload(240_000)).WithSessionIndex(5),
            AssistantCall("call_3", "get_test").WithSessionIndex(6),
            AgentMessage.ToolResult("call_3", LargeToolPayload(240_000)).WithSessionIndex(7)
        };

        var request = new AgentCompactionRequest
        {
            Messages = rawHistory,
            RawHistory = rawHistory,
            ContextBudgetTokens = 200_000,
            Threshold = 0.2,
            KeepRecentToolResults = 1,
            KeepRecentMessages = 2,
            KeepRecentTokens = 500
        };

        var result = await compactor.CompactAsync(request, CancellationToken.None);

        Assert.True(result.Summarized);
        var checkpoint = result.Messages[0].Content!;
        Assert.Contains(bigPrompt, checkpoint, StringComparison.Ordinal);
        Assert.DoesNotContain("…[clipped]…", checkpoint, StringComparison.Ordinal);
    }
}
