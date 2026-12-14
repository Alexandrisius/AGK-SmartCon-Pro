using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent;

namespace SmartCon.Agent.Services.Llm;

public sealed partial class OpenAiCompatibleLlmClient
{
    /// <summary>
    /// A successful HTTP response together with its per-attempt cancellation
    /// plumbing. The read loop re-arms the idle deadline
    /// (<see cref="ArmIdle"/>) after every chunk; the absolute cap keeps its own
    /// linked source so a slow trickle can never outlive <c>MaxRequestSeconds</c>.
    /// </summary>
    private sealed class TimedResponse : IDisposable
    {
        private readonly CancellationTokenSource _attemptCts;
        private readonly CancellationTokenSource _capCts;
        private readonly TimeSpan _idle;

        public TimedResponse(TimeSpan idle, TimeSpan cap, CancellationToken ct)
        {
            _idle = idle;
            _capCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _capCts.CancelAfter(cap);
            _attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _capCts.Token);
            _attemptCts.CancelAfter(idle);
        }

        public HttpResponseMessage? HttpResponse { get; private set; }

        public bool Accepted { get; private set; }

        public CancellationToken ReadToken => _attemptCts.Token;

        /// <summary>Re-arms the idle deadline; the cap deadline stays linked.</summary>
        public void ArmIdle()
        {
            try
            {
                _attemptCts.CancelAfter(_idle);
            }
            catch (ObjectDisposedException)
            {
                // The token fired between two chunks; the pending read observes it.
            }
        }

        public void Accept(HttpResponseMessage response)
        {
            HttpResponse = response;
            Accepted = true;
        }

        public void Dispose()
        {
            _attemptCts.Dispose();
            _capCts.Dispose();
            HttpResponse?.Dispose();
        }
    }

    /// <summary>
    /// Вычисляет параметры reasoning/thinking для конкретного запроса с учётом <see cref="AgentChatRequest.DisableReasoning"/>.
    /// Для forced-thinking моделей Z.ai (GLM-5.3/5.4/4.7) API запрещает отключение thinking и при отсутствии
    /// <c>reasoning_effort</c> включает максимум — поэтому задаётся минимальный уровень <c>low</c>.
    /// Для остальных thinking-моделей Z.ai (GLM-4.5/4.6/5/5.1/5.2) явно передаётся <c>thinking.type=disabled</c>.
    /// </summary>
    internal static (AgentReasoningOptions? Reasoning, bool DisableThinking) ResolveRequestReasoning(
        AgentChatRequest request,
        AgentLlmSnapshot snapshot,
        AgentProviderCapabilities capabilities)
    {
        if (!request.DisableReasoning)
            return (capabilities.ReasoningOptions(), false);

        if (AgentLlmSettings.IsZaiProvider(snapshot.Provider))
        {
            if (IsZaiForcedThinkingModel(request.Model))
            {
                return (new AgentReasoningOptions(AgentReasoningFormat.ReasoningEffort, "low"), false);
            }

            if (IsZaiOptionalThinkingModel(request.Model))
            {
                return (null, true);
            }
        }

        return (null, false);
    }

    /// <summary>Форматирует фактические параметры reasoning конкретного запроса для структурированного лога.</summary>
    internal static string DescribeRequestReasoning(AgentReasoningOptions? reasoning, bool disableThinking)
    {
        if (reasoning is not null)
        {
            return reasoning.Format switch
            {
                AgentReasoningFormat.ReasoningEffort => "reasoning_effort=" + reasoning.Effort,
                AgentReasoningFormat.ReasoningObject => "reasoning.effort=" + reasoning.Effort,
                _ => "reasoning=none"
            };
        }

        return disableThinking ? "thinking=disabled" : "reasoning=none";
    }

    /// <summary>Модели Z.ai с принудительным мышлением: thinking.type=disabled вызывает ошибку API, дефолт без effort = max.</summary>
    private static bool IsZaiForcedThinkingModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return false;

        var m = model!.Trim().ToLowerInvariant();
        return m.StartsWith("glm-5.3", StringComparison.Ordinal)
            || m.StartsWith("glm-5.4", StringComparison.Ordinal)
            || m.StartsWith("glm-4.7", StringComparison.Ordinal);
    }

    /// <summary>Модели Z.ai с отключаемым по умолчанию мышлением (поддерживают thinking.type=disabled).</summary>
    private static bool IsZaiOptionalThinkingModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return false;

        var m = model!.Trim().ToLowerInvariant();
        return m.StartsWith("glm-4.5", StringComparison.Ordinal)
            || m.StartsWith("glm-4.6", StringComparison.Ordinal)
            || m.Equals("glm-5", StringComparison.Ordinal)
            || m.StartsWith("glm-5-", StringComparison.Ordinal)
            || m.StartsWith("glm-5.1", StringComparison.Ordinal)
            || m.StartsWith("glm-5.2", StringComparison.Ordinal);
    }

    private static string BuildPayloadJson(
        AgentChatRequest request,
        AgentLlmSnapshot snapshot,
        AgentProviderCapabilities capabilities,
        AgentCachePlan cachePlan)
    {
        var (reasoning, disableThinking) = ResolveRequestReasoning(request, snapshot, capabilities);
        var (budget, omit) = capabilities.EffectiveBudget(request.MaxOutputTokens);
        return JsonSerializer.Serialize(
            LlmPayloadBuilder.Build(request, cachePlan, reasoning, budget, omit, disableThinking));
    }

    private static string BuildEndpoint(AgentLlmSnapshot snapshot) =>
        snapshot.BaseUrl.TrimEnd('/') + "/chat/completions";

    private async Task<TimedResponse> SendWithRetryAsync(
        AgentChatRequest request,
        AgentLlmSnapshot snapshot,
        AgentProviderCapabilities capabilities,
        AgentCachePlan cachePlan,
        CancellationToken ct)
    {
        var endpoint = BuildEndpoint(snapshot);
        var idleTimeout = TimeSpan.FromSeconds(Math.Max(1, snapshot.TimeoutSeconds));
        var capTimeout = TimeSpan.FromSeconds(Math.Max(60, snapshot.MaxRequestSeconds));
        var apiKey = SanitizeHeaderToken(snapshot.ApiKey);
        var http = _http;
        var attempt = 0;
        var degradations = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var payloadJson = BuildPayloadJson(request, snapshot, capabilities, cachePlan);
            var timed = new TimedResponse(idleTimeout, capTimeout, ct);
            HttpResponseMessage? response = null;
            try
            {
                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
                httpRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
                httpRequest.Headers.TryAddWithoutValidation("X-Title", "SmartCon");
                httpRequest.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
                if (snapshot.IsOpenCodeGo)
                {
                    httpRequest.Headers.TryAddWithoutValidation(
                        "x-opencode-session",
                        cachePlan.OpenCodeSession ?? _openCodeSession);
                }
                httpRequest.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

                response = await http
                    .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timed.ReadToken)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    timed.Accept(response);
                    return timed;
                }

                var statusCode = response.StatusCode;
                var status = (int)statusCode;
                var body = await SafeReadBodyAsync(response, timed.ReadToken).ConfigureAwait(false);
                var retryAfter = GetRetryAfter(response);

                if (status == 400 && degradations < MaxDegradations)
                {
                    var change = capabilities.TryDegrade(
                        body,
                        request.MaxOutputTokens,
                        allowReasoningDegrade: !request.DisableReasoning);
                    if (change is not null)
                    {
                        degradations++;
                        SmartConLogger.Warn(
                            "Agent provider rejected a request parameter: " + change +
                            " [Action: the value is lowered for this provider until settings change; " +
                            "pick the reasoning format explicitly in the agent settings if this is wrong]");
                        continue;
                    }
                }

                var contextExceeded = status == 400 && IsContextLengthExceededBody(body);
                var message = "LLM request failed: HTTP " + status + ": " + Truncate(body, 800) +
                    BuildFailureHint(status, body, snapshot.Provider, contextExceeded);
                if (!IsTransient(statusCode) || attempt == MaxAttempts - 1)
                    throw new AgentLlmException(message, status, isContextLengthExceeded: contextExceeded);

                attempt++;
                await DelayBeforeRetryAsync(attempt, retryAfter, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                if (attempt == MaxAttempts - 1)
                {
                    throw new AgentLlmException(
                        "LLM transport error: " + ex.Message +
                        ". Проверьте, что Revit разрешён в брандмауэре; при необходимости " +
                        "настройте системный прокси (переменная HTTP_PROXY).",
                        null,
                        ex);
                }

                attempt++;
                await DelayBeforeRetryAsync(attempt, null, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // Истечение idle-таймаута или общего лимита попытки — повторяем с задержкой.
                if (attempt == MaxAttempts - 1)
                    throw new AgentLlmException("LLM request timed out.", null);

                attempt++;
                await DelayBeforeRetryAsync(attempt, null, ct).ConfigureAwait(false);
            }
            finally
            {
                if (!timed.Accepted)
                {
                    response?.Dispose();
                    timed.Dispose();
                }
            }
        }
    }

    private static string BuildFailureHint(
        int status,
        string body,
        string provider,
        bool contextExceeded)
    {
        if (contextExceeded)
        {
            return " [Action: превышено контекстное окно модели — сократите или пересоздайте диалог]";
        }

        if (status == 400 && body.IndexOf("MissingSessionID", StringComparison.Ordinal) >= 0)
        {
            return " [Action: OpenCode Go требует заголовок x-opencode-session — " +
                "перезапустите Revit, чтобы клиент пересоздал сессию]";
        }

        if (status == 401 || status == 403)
            return " [Action: проверьте API-ключ провайдера " + provider + "]";

        return string.Empty;
    }

    private static bool IsContextLengthExceededBody(string body)
    {
        if (string.IsNullOrEmpty(body))
            return false;

        return body.IndexOf("context_length_exceeded", StringComparison.OrdinalIgnoreCase) >= 0
            || body.IndexOf("maximum context length", StringComparison.OrdinalIgnoreCase) >= 0
            || body.IndexOf("context window", StringComparison.OrdinalIgnoreCase) >= 0
            || body.IndexOf("too many tokens", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string SanitizeHeaderToken(string? apiKey) =>
        string.IsNullOrEmpty(apiKey)
            ? string.Empty
            : apiKey!.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        var status = (int)statusCode;
        return status == 408 || status == 409 || status == 429 || status >= 500;
    }

    /// <summary>Backoff before the given (1-based) upcoming attempt.</summary>
    private static async Task DelayBeforeRetryAsync(
        int upcomingAttempt,
        TimeSpan? retryAfter,
        CancellationToken ct)
    {
        var delay = retryAfter ?? TimeSpan.FromSeconds(1 << Math.Max(0, upcomingAttempt - 1));
        if (delay > TimeSpan.FromSeconds(30))
            delay = TimeSpan.FromSeconds(30);

        SmartConLogger.Warn(
            "LLM retry " + upcomingAttempt + "/" + MaxAttempts +
            " in " + delay.TotalSeconds.ToString("F0") + "s " +
            "[Action: check provider status and API limits]");
        await Task.Delay(delay, ct).ConfigureAwait(false);
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
            return delta;
        if (retryAfter?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                return wait;
        }

        return null;
    }

    private static async Task<string> SafeReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        const int maxChars = 65_536;
        try
        {
#if NET8_0_OR_GREATER
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
#else
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[4096];
            var builder = new StringBuilder();
            while (builder.Length < maxChars)
            {
                ct.ThrowIfCancellationRequested();
                var read = await reader.ReadAsync(buffer, 0, Math.Min(buffer.Length, maxChars - builder.Length))
                    .ConfigureAwait(false);
                if (read == 0)
                    break;
                builder.Append(buffer, 0, read);
            }

            return builder.ToString();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value.Remove(maxLength) + "…";
}
