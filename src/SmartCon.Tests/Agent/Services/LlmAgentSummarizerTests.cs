using System.Runtime.CompilerServices;
using SmartCon.Agent.Services.Llm;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces.Agent;
using Xunit;

namespace SmartCon.Tests.Agent.Services;

/// <summary>
/// Тесты суммаризатора <see cref="LlmAgentSummarizer"/> и выбора параметров reasoning/thinking
/// для провайдера Z.ai в <see cref="OpenAiCompatibleLlmClient"/>.
/// </summary>
public sealed class LlmAgentSummarizerTests
{
    [Fact]
    public async Task SummarizeAsync_PreservesUserReasoningAndUsesLargeApiBudget()
    {
        var fake = new RecordingLlmClient(
            "1. Goal\nMigrate model parameters.\n2. Constraints\nDo not delete.\n3. Done\nBatch finished.",
            finishReason: "stop",
            truncated: false);
        var settings = new AgentLlmSettings
        {
            Provider = "zai-glm",
            Model = "glm-5.3",
            MaxOutputTokens = 64_000,
            ReasoningEffort = "max"
        };
        var summarizer = new LlmAgentSummarizer(fake, settings);

        var summary = await summarizer.SummarizeAsync(new string('a', 800), 1500, CancellationToken.None);

        Assert.Contains("1. Goal", summary);
        Assert.NotNull(fake.LastRequest);
        // Суммаризатор сохраняет пользовательский reasoning (не снижает его до low/none).
        Assert.False(fake.LastRequest!.DisableReasoning);
        // Бюджет max_tokens достаточен для max reasoning + чекпоинта.
        Assert.True(fake.LastRequest.MaxOutputTokens >= 32_768);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1")]
    [InlineData("#")]
    [InlineData("1\n\n---\n\n#\n\n---\n\n#")]
    public async Task SummarizeAsync_RejectsEmptyOrDegenerateSummary(string badText)
    {
        var fake = new RecordingLlmClient(badText, finishReason: "length", truncated: true, reasoningTokens: 1498);
        var summarizer = new LlmAgentSummarizer(fake, new AgentLlmSettings { Model = "glm-5.3" });

        await Assert.ThrowsAsync<AgentLlmException>(() =>
            summarizer.SummarizeAsync(new string('x', 2000), 1500, CancellationToken.None));
    }

    [Fact]
    public async Task SummarizeAsync_RejectsShortTruncatedSummary()
    {
        var fake = new RecordingLlmClient(
            "1. Goal: partial cut off text",
            finishReason: "length",
            truncated: true,
            reasoningTokens: 1450);
        var summarizer = new LlmAgentSummarizer(fake, new AgentLlmSettings { Model = "glm-5.3" });

        var ex = await Assert.ThrowsAsync<AgentLlmException>(() =>
            summarizer.SummarizeAsync(new string('x', 2000), 1500, CancellationToken.None));

        Assert.Contains("max_tokens", ex.Message);
    }

    [Fact]
    public void ResolveRequestReasoning_HandlesZaiForcedAndOptionalThinkingModels()
    {
        var capabilities = new AgentProviderCapabilities("max", AgentReasoningFormat.ReasoningEffort);
        var zaiSnapshot = new AgentLlmSnapshot(
            "zai-glm", "glm-5.3", AgentLlmSettings.DefaultZaiBaseUrl, "k",
            false, 120, 1800, "max", AgentReasoningFormat.ReasoningEffort);

        var activeReq = new AgentChatRequest
        {
            Model = "glm-5.3",
            Messages = Array.Empty<AgentMessage>(),
            DisableReasoning = false
        };
        var (rActive, dActive) = OpenAiCompatibleLlmClient.ResolveRequestReasoning(activeReq, zaiSnapshot, capabilities);
        Assert.NotNull(rActive);
        Assert.Equal("max", rActive!.Effort);
        Assert.False(dActive);
        Assert.Equal("reasoning_effort=max", OpenAiCompatibleLlmClient.DescribeRequestReasoning(rActive, dActive));

        var forcedDisabledReq = new AgentChatRequest
        {
            Model = "glm-5.3",
            Messages = Array.Empty<AgentMessage>(),
            DisableReasoning = true
        };
        var (rForced, dForced) = OpenAiCompatibleLlmClient.ResolveRequestReasoning(forcedDisabledReq, zaiSnapshot, capabilities);
        Assert.NotNull(rForced);
        Assert.Equal("low", rForced!.Effort);
        Assert.False(dForced);
        Assert.Equal("reasoning_effort=low", OpenAiCompatibleLlmClient.DescribeRequestReasoning(rForced, dForced));

        var optionalDisabledReq = new AgentChatRequest
        {
            Model = "glm-5.2",
            Messages = Array.Empty<AgentMessage>(),
            DisableReasoning = true
        };
        var (rOpt, dOpt) = OpenAiCompatibleLlmClient.ResolveRequestReasoning(optionalDisabledReq, zaiSnapshot, capabilities);
        Assert.Null(rOpt);
        Assert.True(dOpt);
        Assert.Equal("thinking=disabled", OpenAiCompatibleLlmClient.DescribeRequestReasoning(rOpt, dOpt));

        var payload = LlmPayloadBuilder.Build(optionalDisabledReq, reasoning: rOpt, disableThinking: dOpt);
        Assert.True(payload.TryGetValue("thinking", out var thinkingObj));
        var thinkingDict = Assert.IsType<Dictionary<string, object?>>(thinkingObj);
        Assert.Equal("disabled", thinkingDict["type"]);
    }

    private sealed class RecordingLlmClient : IAgentLlmClient
    {
        private readonly string _text;
        private readonly string? _finishReason;
        private readonly bool _truncated;
        private readonly int _reasoningTokens;

        public RecordingLlmClient(string text, string? finishReason, bool truncated, int reasoningTokens = 0)
        {
            _text = text;
            _finishReason = finishReason;
            _truncated = truncated;
            _reasoningTokens = reasoningTokens;
        }

        public string ProviderName => "zai-glm";

        public string Model => "glm-5.3";

        public AgentChatRequest? LastRequest { get; private set; }

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
            AgentChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            LastRequest = request;
            await Task.Yield();
            if (_text.Length > 0)
                yield return LlmStreamEvent.TextDelta(_text);

            yield return LlmStreamEvent.Completed(new AgentChatResponse
            {
                Message = AgentMessage.Assistant(_text),
                FinishReason = _finishReason,
                Truncated = _truncated,
                Usage = new AgentUsage { ReasoningTokens = _reasoningTokens }
            });
        }
    }
}
