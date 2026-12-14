using System.Text;
using SmartCon.Core.Models.Agent;

namespace SmartCon.Agent.Services;

/// <summary>
/// Сохранение дословных сообщений пользователя при компакции и экстренном сжатии контекста.
/// Гарантирует, что агент даже после нескольких LLM-суммаризаций подряд продолжает видеть
/// исходную постановку задачи (первое сообщение пользователя) и актуальное ТЗ без обрезки на 320 символах.
/// </summary>
public sealed partial class AgentContextCompactor
{
    private const string PreservedUserStartTag = "<user_messages_preserved>";
    private const string PreservedUserEndTag = "</user_messages_preserved>";

    /// <summary>Максимальная длина одного дословно сохраняемого сообщения пользователя (символы; хватает на крупное многоэтапное ТЗ).</summary>
    private const int MaxSinglePreservedUserChars = 14_000;

    /// <summary>Суммарный лимит блока дословных сообщений пользователя в чекпоинте (~5 500 токенов).</summary>
    private const int MaxTotalPreservedUserChars = 22_000;

    /// <summary>Сколько последних промежуточных уточнений пользователя дополнительно удерживать помимо первого и последнего.</summary>
    private const int MaxExtraRecentUserMessages = 2;

    /// <summary>
    /// Собирает секцию <c>&lt;user_messages_preserved&gt;</c> из вырезаемых сообщений пользователя:
    /// всегда включает первое сообщение сессии и последнее актуальное задание (если они не остались
    /// в дословном хвосте после <paramref name="cut"/>), плюс до 2 ближайших уточнений в рамках бюджета.
    /// </summary>
    private static string BuildPreservedUserMessagesBlock(
        AgentCompactionRequest request,
        IReadOnlyList<AgentMessage> messages,
        int cut)
    {
        var tailUserContents = new HashSet<string>(StringComparer.Ordinal);
        for (var i = Math.Max(0, cut); i < messages.Count; i++)
        {
            if (messages[i].Role == AgentRole.User && !string.IsNullOrWhiteSpace(messages[i].Content))
                tailUserContents.Add(messages[i].Content!.Trim());
        }

        // Берём полную сырую историю (если доступна), чтобы при повторной компакции первое
        // сообщение пользователя не терялось даже после того, как оно было вырезано ранее.
        var previousBlock = request.RawHistory is { Count: > 0 }
            ? string.Empty
            : ExtractPreviousPreservedUserBlock(messages, cut);

        var allUsers = CollectUserMessagesForPreservation(request.RawHistory, messages, previousBlock);
        if (allUsers.Count == 0)
            return previousBlock;

        var selectedIndices = SelectUserIndicesToPreserve(allUsers, tailUserContents);
        if (selectedIndices.Count == 0)
            return previousBlock;

        // Адаптируем бюджет сохранённых сообщений пользователя под окно контекста (до 22 КБ на большом окне,
        // минимум 2 КБ на маленьких окнах, чтобы и первое, и актуальное сообщение поместились без лишней обрезки).
        var limitTokens = ComputeLimit(request);
        var totalBudget = Math.Min(MaxTotalPreservedUserChars, Math.Max(2_000, (int)(limitTokens * 0.12) * 3));
        var quotas = AllocateUserBudgets(allUsers, selectedIndices, totalBudget);

        var builder = new StringBuilder();
        builder.Append(PreservedUserStartTag).Append('\n');
        foreach (var idx in selectedIndices)
        {
            if (!quotas.TryGetValue(idx, out var maxForThis) || maxForThis <= 0)
                continue;

            var label = idx == 0
                ? "[First user message in session]"
                : idx == allUsers.Count - 1
                    ? "[Latest user request]"
                    : "[Earlier user follow-up #" + (idx + 1) + "]";

            var clipped = ClipUserMessage(allUsers[idx], maxForThis);
            builder.Append(label).Append('\n');
            builder.Append(clipped).Append("\n\n");
        }

        builder.Append(PreservedUserEndTag);
        return builder.ToString();
    }

    /// <summary>
    /// Собирает хронологический список сообщений пользователя для блока сохранения.
    /// При отсутствии <paramref name="rawHistory"/> подтягивает ранее сохранённые сообщения
    /// из предыдущего чекпоинта, чтобы повторная компакция не теряла исходную постановку задачи.
    /// </summary>
    private static List<string> CollectUserMessagesForPreservation(
        IReadOnlyList<AgentMessage>? rawHistory,
        IReadOnlyList<AgentMessage> messages,
        string previousBlock)
    {
        var allUsers = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (rawHistory is { Count: > 0 })
        {
            foreach (var msg in rawHistory)
            {
                if (msg.Role != AgentRole.User || string.IsNullOrWhiteSpace(msg.Content))
                    continue;

                var trimmed = msg.Content!.Trim();
                if (trimmed.Length > 0)
                    allUsers.Add(trimmed);
            }

            return allUsers;
        }

        if (!string.IsNullOrEmpty(previousBlock))
        {
            foreach (var prev in ParsePreservedUserMessages(previousBlock))
            {
                if (seen.Add(prev))
                    allUsers.Add(prev);
            }
        }

        foreach (var msg in messages)
        {
            if (msg.Role != AgentRole.User || string.IsNullOrWhiteSpace(msg.Content))
                continue;

            var trimmed = msg.Content!.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed))
                allUsers.Add(trimmed);
        }

        return allUsers;
    }

    /// <summary>
    /// Распределяет символьный бюджет в порядке приоритета: сначала гарантированные квоты
    /// для первого сообщения сессии и последнего актуального задания (ни одно не вытесняет другое),
    /// а оставшийся бюджет отдаётся более свежим промежуточным уточнениям.
    /// </summary>
    private static Dictionary<int, int> AllocateUserBudgets(
        IReadOnlyList<string> allUsers,
        IReadOnlyList<int> selectedIndices,
        int totalBudget)
    {
        var quotas = new Dictionary<int, int>(selectedIndices.Count);
        var hasFirst = selectedIndices.Contains(0);
        var lastIndex = allUsers.Count - 1;
        var hasLast = allUsers.Count > 1 && selectedIndices.Contains(lastIndex);
        var remaining = totalBudget;

        if (hasFirst && hasLast)
        {
            var needFirst = Math.Min(allUsers[0].Length, MaxSinglePreservedUserChars);
            var needLast = Math.Min(allUsers[lastIndex].Length, MaxSinglePreservedUserChars);

            if (needFirst + needLast <= totalBudget)
            {
                quotas[0] = needFirst;
                quotas[lastIndex] = needLast;
            }
            else
            {
                var half = totalBudget / 2;
                if (needFirst < half)
                {
                    quotas[0] = needFirst;
                    quotas[lastIndex] = Math.Min(needLast, totalBudget - needFirst);
                }
                else if (needLast < half)
                {
                    quotas[lastIndex] = needLast;
                    quotas[0] = Math.Min(needFirst, totalBudget - needLast);
                }
                else
                {
                    quotas[0] = half;
                    quotas[lastIndex] = totalBudget - half;
                }
            }

            remaining = Math.Max(0, totalBudget - quotas[0] - quotas[lastIndex]);
        }
        else if (hasFirst)
        {
            var q = Math.Min(allUsers[0].Length, Math.Min(MaxSinglePreservedUserChars, totalBudget));
            quotas[0] = q;
            remaining = Math.Max(0, totalBudget - q);
        }
        else if (hasLast)
        {
            var q = Math.Min(allUsers[lastIndex].Length, Math.Min(MaxSinglePreservedUserChars, totalBudget));
            quotas[lastIndex] = q;
            remaining = Math.Max(0, totalBudget - q);
        }

        // Остаток бюджета отдаём промежуточным уточнениям от наиболее свежих к более старым.
        for (var i = selectedIndices.Count - 1; i >= 0 && remaining >= 120; i--)
        {
            var idx = selectedIndices[i];
            if (quotas.ContainsKey(idx))
                continue;

            var q = Math.Min(allUsers[idx].Length, Math.Min(MaxSinglePreservedUserChars, remaining));
            quotas[idx] = q;
            remaining -= q;
        }

        return quotas;
    }

    /// <summary>
    /// Извлекает отдельные сохранённые сообщения пользователя из ранее сформированного блока
    /// <c>&lt;user_messages_preserved&gt;</c> по строкам-меткам.
    /// </summary>
    private static List<string> ParsePreservedUserMessages(string preservedBlock)
    {
        var result = new List<string>();
        var inner = preservedBlock
            .Replace(PreservedUserStartTag, string.Empty)
            .Replace(PreservedUserEndTag, string.Empty);

        var lines = inner.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        StringBuilder? current = null;
        foreach (var line in lines)
        {
            if (IsPreservedUserLabelLine(line))
            {
                FlushParsedMessage(current, result);
                current = new StringBuilder();
                continue;
            }

            if (current is not null)
            {
                if (current.Length > 0)
                    current.Append('\n');
                current.Append(line);
            }
        }

        FlushParsedMessage(current, result);
        return result;
    }

    /// <summary>Проверяет, является ли строка заголовком одного из слотов блока сохранённых сообщений пользователя.</summary>
    private static bool IsPreservedUserLabelLine(string line) =>
        string.Equals(line, "[First user message in session]", StringComparison.Ordinal)
        || string.Equals(line, "[Latest user request]", StringComparison.Ordinal)
        || (line.StartsWith("[Earlier user follow-up #", StringComparison.Ordinal)
            && line.EndsWith("]", StringComparison.Ordinal));

    /// <summary>Сбрасывает накопленный буфер очередного сообщения пользователя в результирующий список.</summary>
    private static void FlushParsedMessage(StringBuilder? current, List<string> result)
    {
        if (current is null)
            return;

        var text = current.ToString().Trim();
        if (text.Length > 0)
            result.Add(text);
    }

    /// <summary>
    /// Объединяет LLM-резюме, блок дословных сообщений пользователя и блок <c>Pinned</c>
    /// в единый текст чекпоинта.
    /// </summary>
    private static string CombineCheckpointSections(
        string summary,
        string preservedUsers,
        string pinned)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(summary))
            parts.Add(summary.TrimEnd());
        if (!string.IsNullOrWhiteSpace(preservedUsers))
            parts.Add(preservedUsers.TrimEnd());
        if (!string.IsNullOrWhiteSpace(pinned))
            parts.Add(pinned.TrimEnd());

        return string.Join("\n\n", parts);
    }

    /// <summary>
    /// Выбирает упорядоченные индексы сообщений пользователя, не попавших в живой хвост:
    /// приоритет — 1) первое сообщение сессии, 2) последнее актуальное задание, 3) до 2 последних уточнений.
    /// </summary>
    private static List<int> SelectUserIndicesToPreserve(
        IReadOnlyList<string> allUsers,
        HashSet<string> tailUserContents)
    {
        var chosen = new SortedSet<int>();
        var total = allUsers.Count;
        if (total == 0)
            return new List<int>();

        if (!tailUserContents.Contains(allUsers[0]))
            chosen.Add(0);

        if (total > 1 && !tailUserContents.Contains(allUsers[total - 1]))
            chosen.Add(total - 1);

        var addedExtras = 0;
        for (var i = total - 2; i >= 1 && addedExtras < MaxExtraRecentUserMessages; i--)
        {
            if (tailUserContents.Contains(allUsers[i]))
                continue;

            if (chosen.Add(i))
                addedExtras++;
        }

        return chosen.ToList();
    }

    /// <summary>
    /// Извлекает ранее сохранённый блок <c>&lt;user_messages_preserved&gt;</c> из старого чекпоинта,
    /// если повторная компакция запущена без передачи полной <c>RawHistory</c>.
    /// </summary>
    private static string ExtractPreviousPreservedUserBlock(
        IReadOnlyList<AgentMessage> messages,
        int cut)
    {
        var upper = Math.Min(cut, messages.Count);
        for (var i = 0; i < upper; i++)
        {
            var content = messages[i].Content;
            if (messages[i].Role != AgentRole.System || string.IsNullOrEmpty(content))
                continue;

            var start = content!.IndexOf(PreservedUserStartTag, StringComparison.Ordinal);
            if (start < 0)
                continue;

            var end = content.IndexOf(PreservedUserEndTag, start, StringComparison.Ordinal);
            if (end > start)
                return content.Substring(start, end - start + PreservedUserEndTag.Length);
        }

        return string.Empty;
    }

    /// <summary>Аккуратно ограничивает длину одного сообщения пользователя, сохраняя начало и конец текста.</summary>
    private static string ClipUserMessage(string text, int maxChars)
    {
        if (text.Length <= maxChars)
            return text;

        const string marker = "\n…[clipped]…\n";
        var budget = Math.Max(0, maxChars - marker.Length);
        var head = (int)(budget * 0.75);
        var tail = budget - head;
        if (head > 0 && char.IsHighSurrogate(text[head - 1]))
            head--;
        var tailStart = text.Length - tail;
        if (tailStart < text.Length && char.IsLowSurrogate(text[tailStart]))
            tailStart++;

        return text.Substring(0, head) + marker + text.Substring(tailStart);
    }

    /// <summary>Формирует закреплённый блок метаданных рабочего состояния (<c>Pinned</c>) для чекпоинта.</summary>
    private static string BuildPinnedBlock(WorkingState? state)
    {
        if (state is null)
            return string.Empty;

        var builder = new StringBuilder();
        builder.AppendLine("Pinned (must survive compaction):");
        if (!string.IsNullOrWhiteSpace(state.Goal))
            builder.AppendLine("- Goal: " + state.Goal);
        if (!string.IsNullOrWhiteSpace(state.LatestRequest)
            && !string.Equals(state.LatestRequest, state.Goal, StringComparison.Ordinal))
            builder.AppendLine("- Active task: " + state.LatestRequest);
        if (state.Constraints.Count > 0)
            builder.AppendLine("- Constraints: " + string.Join("; ", state.Constraints));
        if (state.CompletedJobs.Count > 0)
            builder.AppendLine("- Completed jobs: " + string.Join("; ", state.CompletedJobs));
        if (!string.IsNullOrWhiteSpace(state.PlanId))
            builder.AppendLine("- Plan digest: " + state.PlanId);
        if (state.ChangeSetIds.Count > 0)
            builder.AppendLine("- Change sets: " + string.Join(", ", state.ChangeSetIds));
        if (state.OpenQuestions.Count > 0)
            builder.AppendLine("- Open questions: " + string.Join("; ", state.OpenQuestions));
        return builder.ToString().TrimEnd();
    }
}
