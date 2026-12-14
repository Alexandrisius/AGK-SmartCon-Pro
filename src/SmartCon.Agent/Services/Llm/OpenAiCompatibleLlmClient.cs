using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces.Agent;

namespace SmartCon.Agent.Services.Llm;

public sealed partial class OpenAiCompatibleLlmClient : IAgentLlmClient, IDisposable
{
    private const int MaxAttempts = 3;

    /// <summary>Upper bound of graceful degradation steps per request.</summary>
    private const int MaxDegradations = 6;

    private readonly AgentLlmSettings _settings;
    private readonly string _openCodeSession;
    private readonly string _userAgent;
    private readonly HttpClient _http;
    private readonly object _capabilitiesGate = new();
    private readonly object _cacheLogGate = new();
    private AgentProviderCapabilities _capabilities;
    private string _capabilitiesKey;
    private string? _cacheNamespace;

    public OpenAiCompatibleLlmClient(AgentLlmSettings settings, HttpMessageHandler? handler = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        // Общий HttpClient.Timeout отключён: ответы с высоким reasoning могут идти минутами;
        // таймауты контролируются per-attempt через TimedResponse (idle + absolute cap).
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _openCodeSession = "ses_" + Guid.NewGuid().ToString("N");
        _userAgent = "SmartCon-Agent/" +
            (typeof(OpenAiCompatibleLlmClient).Assembly.GetName().Version?.ToString(3) ?? "1.0");
        var snapshot = _settings.CaptureSnapshot();
        _capabilitiesKey = BuildCapabilitiesKey(snapshot);
        _capabilities = new AgentProviderCapabilities(
            snapshot.ReasoningEffort,
            snapshot.EffectiveReasoningFormat);
    }

    public string ProviderName => _settings.CaptureSnapshot().Provider;

    public string Model => _settings.CaptureSnapshot().Model;

    /// <summary>Эффективные параметры reasoning с учётом актуальных настроек и деградаций провайдера.</summary>
    public string EffectiveReasoningDescription
    {
        get
        {
            var capabilities = ResolveCapabilities(_settings.CaptureSnapshot());
            var (effort, format) = capabilities.Snapshot();
            return format switch
            {
                AgentReasoningFormat.ReasoningEffort => "reasoning_effort=" + effort,
                AgentReasoningFormat.ReasoningObject => "reasoning.effort=" + effort,
                _ => "reasoning=none"
            };
        }
    }

    /// <summary>
    /// Возвращает актуальный трекер деградаций для текущего снимка настроек.
    /// При смене провайдера, URL, модели или настроек reasoning создаёт новый экземпляр.
    /// </summary>
    private AgentProviderCapabilities ResolveCapabilities(AgentLlmSnapshot snapshot)
    {
        var key = BuildCapabilitiesKey(snapshot);
        lock (_capabilitiesGate)
        {
            if (!string.Equals(_capabilitiesKey, key, StringComparison.Ordinal))
            {
                _capabilitiesKey = key;
                _capabilities = new AgentProviderCapabilities(
                    snapshot.ReasoningEffort,
                    snapshot.EffectiveReasoningFormat);
            }

            return _capabilities;
        }
    }

    private static string BuildCapabilitiesKey(AgentLlmSnapshot snapshot) =>
        string.Join("|",
            snapshot.Provider ?? string.Empty,
            snapshot.BaseUrl ?? string.Empty,
            snapshot.Model ?? string.Empty,
            snapshot.ReasoningEffort ?? string.Empty,
            snapshot.EffectiveReasoningFormat.ToString());

    public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(
        AgentChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Снимаем согласованный снимок настроек один раз на запрос (исключает torn read
        // BaseUrl + ApiKey другого провайдера при изменении настроек из UI).
        var snapshot = _settings.CaptureSnapshot();
        if (string.IsNullOrWhiteSpace(snapshot.ApiKey))
        {
            var keyName = snapshot.IsOpenCodeGo
                ? "SMARTCON_OPENCODE_GO_API_KEY"
                : AgentLlmSettings.IsZaiProvider(snapshot.Provider)
                    ? "SMARTCON_ZAI_API_KEY"
                    : "SMARTCON_OPENROUTER_API_KEY";
            throw new AgentLlmException(
                "LLM API key is not configured for provider '" + snapshot.Provider +
                "'. Open the agent settings (gear) and enter the key, or set " + keyName +
                " in %APPDATA%\\AGK\\SmartCon\\Agent\\secrets.env.");
        }

        var capabilities = ResolveCapabilities(snapshot);
        var (requestReasoning, _) =
            ResolveRequestReasoning(request, snapshot, capabilities);
        var (effort, format) = requestReasoning is not null
            ? (requestReasoning.Effort, requestReasoning.Format)
            : (string.Empty, AgentReasoningFormat.None);
        var cachePlan = AgentProviderCachePolicy.Resolve(
            snapshot.Provider,
            request.Model,
            request.Temperature,
            request.ConversationId,
            request.CacheKey,
            effort,
            format);
        LogCachePlan(cachePlan, snapshot.Provider);

        var timed = await SendWithRetryAsync(request, snapshot, capabilities, cachePlan, ct).ConfigureAwait(false);
        using (timed)
        {
            var response = timed.HttpResponse!;
            var readToken = timed.ReadToken;
            var accumulator = new LlmResponseAccumulator();
#if NET8_0_OR_GREATER
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
#else
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
            using var reader = new StreamReader(stream, Encoding.UTF8);

            // На net48 ReadLineAsync не принимает CancellationToken: при отмене или таймауте
            // диспозим response, чтобы разблокировать чтение.
            using var cancelRegistration = readToken.CanBeCanceled
                ? readToken.Register(
                    static state =>
                    {
                        try
                        {
                            ((HttpResponseMessage)state!).Dispose();
                        }
                        catch
                        {
                            // Игнорируем ошибки закрытия при гонке с завершением потока.
                        }
                    },
                    response)
                : default;

            var buffer = new List<LlmStreamEvent>();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                timed.ArmIdle();

                string? line;
                try
                {
#if NET8_0_OR_GREATER
                    line = await reader.ReadLineAsync(readToken).ConfigureAwait(false);
#else
                    line = await reader.ReadLineAsync().ConfigureAwait(false);
#endif
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException ex)
                {
                    throw new AgentLlmException(
                        "LLM stream timed out while waiting for data. " +
                        "[Action: retry; if it repeats, raise the timeout in the agent settings]",
                        null,
                        ex);
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                catch (ObjectDisposedException ex) when (readToken.IsCancellationRequested)
                {
                    // На net48 таймаут (idle/cap) диспозит response, вызывая ObjectDisposedException при readToken.
                    throw new AgentLlmException(
                        "LLM stream timed out while waiting for data. " +
                        "[Action: retry; if it repeats, raise the timeout in the agent settings]",
                        null,
                        ex);
                }
                catch (IOException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                catch (IOException ex) when (readToken.IsCancellationRequested)
                {
                    throw new AgentLlmException(
                        "LLM stream timed out while waiting for data. " +
                        "[Action: retry; if it repeats, raise the timeout in the agent settings]",
                        null,
                        ex);
                }
                catch (IOException ex)
                {
                    throw new AgentLlmException(
                        "LLM stream was interrupted: " + ex.Message +
                        " [Action: retry the turn; the partial answer is kept in the chat]",
                        null,
                        ex);
                }

                if (line is null)
                    break;

                if (line.Length == 0 || line[0] == ':')
                    continue;

                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                var data = line.Substring(5).Trim();
                if (data.Length == 0)
                    continue;
                if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
                    break;

                buffer.Clear();
                try
                {
                    accumulator.Append(data, buffer);
                }
                catch (JsonException ex)
                {
                    SmartConLogger.Warn(
                        "Skipped malformed LLM stream chunk: " + ex.Message +
                        " [Action: check provider compatibility; the turn may lack a tool result]");
                    continue;
                }

                foreach (var streamEvent in buffer)
                    yield return streamEvent;
            }

            var completion = accumulator.Build(snapshot.Provider, request.Model);
            var (finalReasoning, finalDisableThinking) =
                ResolveRequestReasoning(request, snapshot, capabilities);
            SmartConLogger.Info(
                "LLM turn completed: provider=" + snapshot.Provider +
                ", model=" + request.Model +
                ", prompt=" + completion.Usage.PromptTokens +
                ", completion=" + completion.Usage.CompletionTokens +
                ", reasoning=" + completion.Usage.ReasoningTokens +
                ", total=" + completion.Usage.TotalTokens +
                ", toolCalls=" + completion.Message.ToolCalls.Count +
                ", finishReason=" + (completion.FinishReason ?? "(none)") +
                ", truncated=" + (completion.Truncated ? "true" : "false") +
                ", reasoningParams=" + DescribeRequestReasoning(finalReasoning, finalDisableThinking));

            if (completion.Usage != AgentUsage.Empty)
                yield return LlmStreamEvent.UsageReceived(completion.Usage);

            yield return LlmStreamEvent.Completed(completion);
        }
    }

    public void Dispose() => _http?.Dispose();

    private void LogCachePlan(AgentCachePlan plan, string provider)
    {
        if (plan.Kind == AgentCacheKind.None)
        {
            SmartConLogger.Warn(
                "Agent cache policy: provider '" + provider + "' has no cache policy " +
                "[Action: the request is sent without cache hints; add the provider to " +
                "AgentProviderCachePolicy or accept implicit caching]");
        }

        string? namespaceChange;
        lock (_cacheLogGate)
        {
            namespaceChange = AgentProviderCachePolicy.DescribeNamespaceChange(
                _cacheNamespace, plan.Namespace);
            _cacheNamespace = plan.Namespace;
        }
        if (namespaceChange is not null)
            SmartConLogger.Info(namespaceChange);

        var sessionId = plan.ProviderOptions.TryGetValue("session_id", out var session)
            ? session
            : "(none)";
        SmartConLogger.Info(
            "Agent cache plan: namespace=" + plan.Namespace +
            ", kind=" + plan.KindName +
            ", prompt_cache_key=" + (plan.PromptCacheKey ?? "(none)") +
            ", session_id=" + sessionId +
            ", opencode_session=" + (plan.OpenCodeSession ?? "(none)") +
            ", breakpoints=" + (plan.UseAnthropicBreakpoints ? "2" : "0"));
    }
}
