using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using SmartCon.Agent.Services.Tools;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces.Agent;

namespace SmartCon.Agent.Services.Decisions;

/// <summary>
/// HTTP-клиент для decision-моделей System One (TypeSafe /v1/systemone,
/// OpenRouter /api/alpha/decisions, Perplexity /v1/decisions). Управляет таймаутом
/// на каждый запрос через <see cref="CancellationTokenSource"/> без мутации внешнего <see cref="HttpClient"/>.
/// Сохраняет стоимость каждого ответа (если переданы <see cref="IAgentUsageStore"/> и <see cref="AgentSessionContext"/>)
/// в таблицу <c>token_usage</c> с привязкой к текущей сессии чата.
/// </summary>
public sealed class HttpDecisionClient : IAgentDecisionClient, IDisposable
{
    private readonly AgentDecisionsSettings _settings;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly DecisionCostTracker? _costTracker;
    private readonly IAgentUsageStore? _usageStore;
    private readonly AgentSessionContext? _sessionContext;

    /// <summary>Создаёт HTTP-клиент для decision-запросов с опциональной записью стоимости в SQLite по сессии.</summary>
    public HttpDecisionClient(
        AgentDecisionsSettings settings,
        HttpClient? http = null,
        DecisionCostTracker? costTracker = null,
        IAgentUsageStore? usageStore = null,
        AgentSessionContext? sessionContext = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _http = http ?? new HttpClient();
        _ownsHttpClient = http is null;
        _costTracker = costTracker;
        _usageStore = usageStore;
        _sessionContext = sessionContext;
        // Общий HttpClient из DI/тестов не мутируем; лимиты задаются per-request через CTS.
        if (_ownsHttpClient)
            _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    public string ProviderName => _settings.Provider;

    public string Model => _settings.Model;

    public bool IsEnabled => _settings.IsAvailable;

    public async Task<IReadOnlyDictionary<string, AgentDecisionAnswer>> AskAsync(
        string state,
        IReadOnlyDictionary<string, AgentDecisionQuestion> questions,
        CancellationToken ct)
    {
        if (!IsEnabled)
            return new Dictionary<string, AgentDecisionAnswer>(StringComparer.Ordinal);

        if (questions.Count == 0)
            return new Dictionary<string, AgentDecisionAnswer>(StringComparer.Ordinal);

        var questionPayload = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in questions)
        {
            var question = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["type"] = pair.Value.Type,
                ["instructions"] = pair.Value.Instructions
            };
            if (pair.Value.Criteria is { Count: > 0 })
                question["criteria"] = pair.Value.Criteria;

            questionPayload[pair.Key] = question;
        }

        var body = JsonSerializer.Serialize(new
        {
            model = _settings.Model,
            state,
            questions = questionPayload
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, _settings.Endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _settings.ApiKey);

        var sessionId = _sessionContext?.ConversationId ?? Guid.Empty;
        // Таймаут задаётся индивидуально на запрос, чтобы безопаснее работать со внешним HttpClient.
        var timeoutMs = Math.Max(100, _settings.TimeoutMilliseconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

        using var response = await _http.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
#if NET8_0_OR_GREATER
        var text = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
#else
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
#endif
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                "Decision model HTTP " + (int)response.StatusCode + ": " +
                (text.Length <= 200 ? text : text.Substring(0, 200)));
        }

        var answers = Parse(text, out var costUsd, _costTracker);
        await RecordSessionUsageCostAsync(sessionId, costUsd).ConfigureAwait(false);
        return answers;
    }

    /// <summary>Сохраняет стоимость decision-вызова в <c>token_usage</c> для активной сессии без прерывания ответа при сбое БД.</summary>
    private async Task RecordSessionUsageCostAsync(
        Guid sessionId,
        decimal costUsd)
    {
        if (costUsd <= 0m || _usageStore is null || sessionId == Guid.Empty)
            return;

        try
        {
            // HTTP-ответ уже получен и учтён в UI; не отменяем запись в БД по пользовательскому ct.
            await _usageStore.RecordAsync(
                new AgentUsageRecord
                {
                    SessionId = sessionId.ToString("D"),
                    Provider = _settings.Provider,
                    Model = _settings.Model,
                    Status = "decision",
                    Usage = new AgentUsage { CostUsd = costUsd }
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "Failed to record decision model usage cost for session '" + sessionId + "': " +
                ex.Message + " [Action: check agent database availability]");
        }
    }

    internal static IReadOnlyDictionary<string, AgentDecisionAnswer> Parse(string json)
    {
        return Parse(json, out _, null);
    }

    internal static IReadOnlyDictionary<string, AgentDecisionAnswer> Parse(
        string json,
        out decimal costUsd,
        DecisionCostTracker? costTracker = null)
    {
        costUsd = 0m;
        var answers = new Dictionary<string, AgentDecisionAnswer>(StringComparer.Ordinal);

        using var document = JsonDocument.Parse(json);

        if (document.RootElement.TryGetProperty("usage", out var usageElement)
            && usageElement.ValueKind == JsonValueKind.Object)
        {
            costUsd = ReadCost(usageElement);
            if (costUsd > 0m)
                costTracker?.Add(costUsd);
        }

        if (!document.RootElement.TryGetProperty("answers", out var answersElement)
            || answersElement.ValueKind != JsonValueKind.Object)
        {
            return answers;
        }

        foreach (var property in answersElement.EnumerateObject())
        {
            var value = property.Value;
            var type = value.TryGetProperty("type", out var typeElement)
                       && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()!
                : string.Empty;

            if (type == "refusal")
            {
                answers[property.Name] = new AgentDecisionAnswer
                {
                    Type = "refusal",
                    Error = "refusal"
                };
                continue;
            }

            double? noul = null;
            if (value.TryGetProperty("noul", out var noulElement)
                && noulElement.ValueKind == JsonValueKind.Number)
            {
                noul = noulElement.GetDouble();
            }

            string? choice = null;
            if (value.TryGetProperty("choice", out var choiceElement)
                && choiceElement.ValueKind == JsonValueKind.String)
            {
                choice = choiceElement.GetString();
            }

            Dictionary<string, double>? probabilities = null;
            if (value.TryGetProperty("probabilities", out var probabilitiesElement)
                && probabilitiesElement.ValueKind == JsonValueKind.Object)
            {
                probabilities = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var entry in probabilitiesElement.EnumerateObject())
                {
                    if (entry.Value.ValueKind == JsonValueKind.Number)
                        probabilities[entry.Name] = entry.Value.GetDouble();
                }
            }

            double? confidence = null;
            if (value.TryGetProperty("confidence", out var confidenceElement)
                && confidenceElement.ValueKind == JsonValueKind.Number)
            {
                confidence = confidenceElement.GetDouble();
            }

            answers[property.Name] = new AgentDecisionAnswer
            {
                Type = type,
                Noul = noul,
                Choice = choice,
                Probabilities = probabilities,
                Confidence = confidence
            };
        }

        return answers;
    }

    private static decimal ReadCost(JsonElement usage)
    {
        if (!usage.TryGetProperty("cost", out var costElement))
            return 0m;

        if (costElement.ValueKind == JsonValueKind.Number)
        {
            if (costElement.TryGetDecimal(out var exact))
                return exact;

            if (costElement.TryGetDouble(out var d)
                && !double.IsNaN(d)
                && !double.IsInfinity(d)
                && d >= (double)decimal.MinValue
                && d <= (double)decimal.MaxValue)
            {
                return (decimal)d;
            }

            return 0m;
        }

        if (costElement.ValueKind == JsonValueKind.String
            && decimal.TryParse(costElement.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0m;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }
}
