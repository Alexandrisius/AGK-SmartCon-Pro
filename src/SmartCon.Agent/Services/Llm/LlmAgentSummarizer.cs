using System.Text;
using SmartCon.Agent.Services.Llm;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces.Agent;

namespace SmartCon.Agent.Services.Llm;

/// <summary>
/// Production summarizer: calls the configured LLM (cheap model when
/// <see cref="AgentLlmSettings.SummaryModel"/> is set) and returns the
/// nine-section checkpoint required by runbook H1-16.
/// </summary>
public sealed class LlmAgentSummarizer : IAgentSummarizer
{
    /// <summary>Минимальный бюджет max_tokens для API, чтобы max reasoning и 9-секционный чекпоинт свободно помещались.</summary>
    private const int MinApiOutputTokens = 32_768;

    /// <summary>Минимальное число букв в валидном резюме для непустого входа (>= 500 символов), защита от огрызков вида «1» / «#».</summary>
    private const int MinMeaningfulSummaryLetters = 30;

    private const string InstructionsTemplate =
@"You compress the earlier part of a Revit assistant conversation into a checkpoint.
Preserve exactly: ElementIds, UniqueIds, view and level names, parameter names, file paths, jobIds (with action and final totals), changeSetIds, planDigest values, user constraints and decisions, tool error codes, open questions.
If the user introduced a new task or changed constraints in later messages, sections 1 and 2 MUST reflect the latest active task and latest constraints; record earlier finished tasks and completed jobs in section 3 (Done) so they are never repeated.
Never invent ids or names. Keep the user's original wording for constraints.
Return only the checkpoint, no preamble, keeping the checkpoint text within roughly {0} tokens, using these nine sections:
1. Goal
2. Constraints and decisions
3. Done
4. In progress
5. Pending
6. Key facts and IDs
7. Tool results and artifacts (keep resultHandle values)
8. Errors and risks
9. Next step";

    private readonly IAgentLlmClient _llm;
    private readonly AgentLlmSettings _settings;

    public LlmAgentSummarizer(IAgentLlmClient llm, AgentLlmSettings settings)
    {
        _llm = llm ?? throw new ArgumentNullException(nameof(llm));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public async Task<string> SummarizeAsync(
        string input,
        int maxOutputTokens,
        CancellationToken ct)
    {
        var targetTokens = Math.Max(256, maxOutputTokens);
        // Reasoning-модели (в частности Z.ai GLM-5.3 на max) делят общий лимит max_tokens между
        // скрытым размышлением и итоговым текстом: берём бюджет из настроек (минимум 32k),
        // а компактный объём самого текста чекпоинта задаём в системной инструкции.
        var configuredMax = _settings.MaxOutputTokens;
        var apiOutputTokens = AgentLlmSettings.ClampMaxOutputTokens(
            Math.Max(MinApiOutputTokens, Math.Max(configuredMax, targetTokens * 8)));
        var instructions = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            InstructionsTemplate,
            targetTokens);

        var request = new AgentChatRequest
        {
            Model = string.IsNullOrWhiteSpace(_settings.SummaryModel)
                ? _settings.Model
                : _settings.SummaryModel,
            Messages = new[]
            {
                AgentMessage.System(instructions),
                AgentMessage.User(input)
            },
            Temperature = 0.1,
            MaxOutputTokens = apiOutputTokens,
            // Сохраняем настроенный пользователем уровень reasoning (max), чтобы суммаризатор не
            // галлюцинировал ID, пути и ограничения при сжатии длинной сессии.
            DisableReasoning = false
        };

        var builder = new StringBuilder();
        AgentChatResponse? completed = null;
        await foreach (var streamEvent in _llm.StreamAsync(request, ct).ConfigureAwait(false))
        {
            switch (streamEvent.Kind)
            {
                case LlmStreamEventKind.TextDelta:
                    builder.Append(streamEvent.Text);
                    break;

                case LlmStreamEventKind.Error:
                    throw new AgentLlmException(
                        streamEvent.Error ?? "Summary stream error.");

                case LlmStreamEventKind.Completed:
                    completed = streamEvent.Completion;
                    var completedText = completed?.Message?.Content;
                    if (builder.Length == 0 && !string.IsNullOrWhiteSpace(completedText))
                        builder.Append(completedText);
                    break;
            }
        }

        var summary = builder.ToString().Trim();
        ValidateSummary(summary, input?.Length ?? 0, completed);
        return summary;
    }

    /// <summary>
    /// Проверяет, что резюме не пустое, не является дегенеративным огрызком («1», «#») и не оборвалось
    /// по лимиту <c>max_tokens</c> (например, когда скрытый reasoning съел весь бюджет).
    /// </summary>
    internal static void ValidateSummary(string summary, int inputLength, AgentChatResponse? completed)
    {
        if (string.IsNullOrWhiteSpace(summary))
            throw new AgentLlmException("The summary model returned an empty summary.");

        var letterCount = CountLetters(summary);
        if (letterCount == 0)
        {
            throw new AgentLlmException(
                "The summary model returned a degenerate summary without text (" + summary.Length + " char(s)).");
        }

        var isTruncated = completed is not null
            && (completed.Truncated
                || string.Equals(completed.FinishReason, "length", StringComparison.OrdinalIgnoreCase));

        if (isTruncated && letterCount < 200)
        {
            throw new AgentLlmException(
                "The summary model hit max_tokens before producing a usable checkpoint " +
                "(finishReason=" + (completed?.FinishReason ?? "length") +
                ", reasoning=" + (completed?.Usage.ReasoningTokens ?? 0) +
                ", letters=" + letterCount + ").");
        }

        if (inputLength >= 500 && letterCount < MinMeaningfulSummaryLetters)
        {
            throw new AgentLlmException(
                "The summary model returned a suspiciously short summary (" +
                letterCount + " letter(s) for " + inputLength + " input chars).");
        }
    }

    /// <summary>Подсчитывает количество букв (Unicode) в строке для отсечения пунктуационного/числового мусора.</summary>
    private static int CountLetters(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsLetter(text[i]))
                count++;
        }

        return count;
    }
}
