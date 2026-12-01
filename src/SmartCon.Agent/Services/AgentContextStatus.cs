using System.Text;
using SmartCon.Core.Models.Agent;

namespace SmartCon.Agent.Services;

/// <summary>
/// Эфемерный блок статуса контекста, добавляемый в конец запроса только на лету:
/// сообщает модели текущий раунд, расход контекстного окна и выполненную компакцию.
/// Не сохраняется в историю диалога и передаётся с ролью <c>user</c>, чтобы не ломать KV-кэш провайдеров.
/// </summary>
public static class AgentContextStatus
{
    /// <summary>Оценочный резерв токенов на сериализацию блока статуса.</summary>
    public const int EstimatedTokens = 96;

    /// <summary>
    /// Напоминание о лимите вывода, добавляемое после тега, когда предыдущий ответ раунда
    /// был отброшен из-за обрыва по <c>max_tokens</c>.
    /// </summary>
    private const string OutputCutReminder =
        "Your previous reply was cut off by the output token limit before it was complete " +
        "(reasoning tokens count toward the limit). Send it again: at most 3 tool calls, " +
        "compact arguments, do not restate tool results.";

    /// <summary>Формирует текстовое содержимое XML-тега <c>&lt;context_status ... /&gt;</c>.</summary>
    public static string Build(
        int round,
        int elapsedMinutes,
        int contextTokens,
        int contextLimit,
        AgentCompactionResult? compaction,
        int outputCut = 0)
    {
        var builder = new StringBuilder(256);
        builder.Append("<context_status round=\"")
            .Append(round)
            .Append("\" elapsed_minutes=\"")
            .Append(elapsedMinutes)
            .Append("\" context_tokens=\"")
            .Append(contextTokens)
            .Append("\" context_limit=\"")
            .Append(contextLimit)
            .Append('"');

        if (compaction is not null && compaction.Changed)
        {
            var kind = compaction.Summarized
                ? "summary"
                : compaction.Fallback && compaction.DroppedCount > 0
                    ? "hard_shrink"
                    : "masking";
            builder.Append(" compacted=\"")
                .Append(kind)
                .Append("\" masked=\"")
                .Append(compaction.MaskedCount)
                .Append("\" dropped=\"")
                .Append(compaction.DroppedCount)
                .Append("\" tokens_before=\"")
                .Append(compaction.TokensBefore)
                .Append("\" tokens_after=\"")
                .Append(compaction.TokensAfter)
                .Append('"');
        }

        if (outputCut > 0)
            builder.Append(" output_cut=\"").Append(outputCut).Append('"');

        builder.Append(" />");
        if (outputCut > 0)
            builder.Append('\n').Append(OutputCutReminder);
        return builder.ToString();
    }

    /// <summary>
    /// Собирает эфемерное сообщение статуса с ролью <see cref="AgentRole.User"/>
    /// вместо <c>system</c>, чтобы не инвалидировать KV-кэш системного префикса.
    /// </summary>
    public static AgentMessage BuildMessage(
        int round,
        int elapsedMinutes,
        int contextTokens,
        int contextLimit,
        AgentCompactionResult? compaction,
        int outputCut = 0) =>
        AgentMessage.User(Build(
            round, elapsedMinutes, contextTokens, contextLimit, compaction, outputCut));
}