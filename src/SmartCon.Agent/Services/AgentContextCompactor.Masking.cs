using System.Text.Encodings.Web;
using System.Text.Json;
using SmartCon.Core.Models.Agent;

namespace SmartCon.Agent.Services;

public sealed partial class AgentContextCompactor
{
    private static readonly JsonSerializerOptions DigestJsonOptions = new()
    {
        // Не экранируем кириллицу в \uXXXX — экономит ~3x токенов в русских дайджестах.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Минимальная длина ответа инструмента без <c>resultHandle</c>, при которой маскировка
    /// оправдана: заглушка <c>compacted:true</c> сама занимает ~450 символов, поэтому маскировать
    /// короткие справочные ответы (700–1600 байт) невыгодно и стирает данные без возможности восстановления.
    /// </summary>
    internal const int MinCharsToMaskWithoutHandle = 2000;

    /// <summary>
    /// Инструменты, чьи результаты никогда не маскируются: чтение сохранённых результатов
    /// и отчёт выполнения плана. <c>find_tools</c> и <c>load_tool_pack</c> маскируются
    /// как обычные шаги; при потере скилла <c>CollectSkillPacksToResend</c> вернёт пак для повторной отправки.
    /// </summary>
    private static readonly HashSet<string> ProtectedTools =
        new(StringComparer.Ordinal)
        {
            "read_tool_result",
            "execute_plan"
        };

    private static List<AgentMessage> MaskOldToolResults(
        IReadOnlyList<AgentMessage> messages,
        int keepRecent,
        out int maskedCount)
    {
        maskedCount = 0;
        var result = messages.ToList();
        var toolNames = BuildToolNameMap(messages);

        var toolIndexes = new List<int>();
        for (var index = 0; index < result.Count; index++)
        {
            if (result[index].Role == AgentRole.Tool)
                toolIndexes.Add(index);
        }

        // Защищаем только ПОСЛЕДНИЙ результат execute_plan (для planDigest между preview и apply),
        // а старые/отработанные вызовы execute_plan (например, dryRun-превью на 32 КБ) маскируем.
        var lastExecutePlanIndex = -1;
        for (var i = toolIndexes.Count - 1; i >= 0; i--)
        {
            var idx = toolIndexes[i];
            var callId = result[idx].ToolCallId;
            if (callId is not null
                && toolNames.TryGetValue(callId, out var tName)
                && string.Equals(tName, "execute_plan", StringComparison.Ordinal))
            {
                lastExecutePlanIndex = idx;
                break;
            }
        }

        var keep = Math.Max(0, keepRecent);
        var compactable = Math.Max(0, toolIndexes.Count - keep);
        for (var index = 0; index < compactable; index++)
        {
            var messageIndex = toolIndexes[index];
            var message = result[messageIndex];
            var toolName = message.ToolCallId is not null
                && toolNames.TryGetValue(message.ToolCallId, out var name)
                    ? name
                    : null;
            if (toolName is not null && ProtectedTools.Contains(toolName))
            {
                if (!string.Equals(toolName, "execute_plan", StringComparison.Ordinal)
                    || messageIndex == lastExecutePlanIndex)
                {
                    continue;
                }
            }

            if (IsDigest(message.Content))
                continue;

            // Короткие ответы без сохранённого resultHandle (кроме load_tool_pack/find_tools
            // и конвертов со skills, которые переотправляются через SkillPacksToResend) не маскируем:
            // экономия токенов ничтожна, а вернуть справочные данные через read_tool_result нельзя.
            if (IsShortUnrecoverableResult(toolName, message.Content))
                continue;

            result[messageIndex] = AgentMessage
                .ToolResult(
                    message.ToolCallId ?? string.Empty,
                    BuildDigest(message.Content))
                .WithSessionIndex(message.SessionIndex);
            maskedCount++;
        }

        return result;
    }

    private static Dictionary<string, string> BuildToolNameMap(
        IReadOnlyList<AgentMessage> messages)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var call in message.ToolCalls)
            {
                if (!string.IsNullOrEmpty(call.Id))
                    map[call.Id] = call.Name;
            }
        }

        return map;
    }

    private static bool IsDigest(string? content) =>
        !string.IsNullOrEmpty(content)
        && content!.IndexOf("\"compacted\":true", StringComparison.Ordinal) >= 0;

    /// <summary>
    /// Проверяет, что ответ инструмента слишком короток для маскировки и не имеет
    /// <c>resultHandle</c> (не сохранён в хранилище блобов для повторного чтения).
    /// Исключает <c>load_tool_pack</c>/<c>find_tools</c> и конверты со <c>skills</c>.
    /// </summary>
    private static bool IsShortUnrecoverableResult(string? toolName, string? content)
    {
        if (string.Equals(toolName, "load_tool_pack", StringComparison.Ordinal)
            || string.Equals(toolName, "find_tools", StringComparison.Ordinal))
        {
            return false;
        }

        if (string.IsNullOrEmpty(content))
            return true;

        if (content!.Length >= MinCharsToMaskWithoutHandle)
            return false;

        return content.IndexOf("\"resultHandle\"", StringComparison.Ordinal) < 0
               && content.IndexOf("\"skills\"", StringComparison.Ordinal) < 0;
    }

    /// <summary>
    /// Digest keeps what the model needs to react (success/message/counts) and
    /// the stored-result handle when the original envelope had one.
    /// </summary>
    private static string BuildDigest(string? content)
    {
        var success = false;
        var parsed = false;
        var affected = 0;
        string? message = null;
        string? resultHandle = null;
        string? errorCode = null;
        string? documentVersion = null;
        var warnings = new List<string>();
        var skills = new List<string>();
        var skillsDropped = false;

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var document = JsonDocument.Parse(content!);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    parsed = true;
                    if (root.TryGetProperty("success", out var successValue)
                        && successValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        success = successValue.GetBoolean();
                    }

                    if (root.TryGetProperty("message", out var messageValue)
                        && messageValue.ValueKind == JsonValueKind.String)
                    {
                        var text = messageValue.GetString();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            message = text!.Length <= 300 ? text : text.Substring(0, 300) + "…";
                        }
                    }

                    if (root.TryGetProperty("affectedCount", out var affectedValue)
                        && affectedValue.ValueKind == JsonValueKind.Number
                        && affectedValue.TryGetInt32(out var parsedAffected))
                    {
                        affected = parsedAffected;
                    }

                    if (root.TryGetProperty("errorCode", out var errorValue)
                        && errorValue.ValueKind == JsonValueKind.String)
                        errorCode = errorValue.GetString();

                    if (root.TryGetProperty("documentVersion", out var versionValue)
                        && versionValue.ValueKind == JsonValueKind.String)
                        documentVersion = versionValue.GetString();

                    if (root.TryGetProperty("warnings", out var warningsValue)
                        && warningsValue.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var warning in warningsValue.EnumerateArray().Take(5))
                        {
                            if (warning.ValueKind == JsonValueKind.String)
                                warnings.Add(warning.GetString() ?? string.Empty);
                        }
                    }

                    if (root.TryGetProperty("skills", out var skillsValue)
                        && skillsValue.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var skill in skillsValue.EnumerateArray())
                        {
                            if (skill.ValueKind == JsonValueKind.Object
                                && skill.TryGetProperty("pack", out var packValue)
                                && packValue.ValueKind == JsonValueKind.String)
                            {
                                skills.Add(packValue.GetString() ?? string.Empty);
                                skillsDropped = true;
                            }
                        }
                    }

                    resultHandle = FindHandle(root);
                }
            }
            catch (JsonException)
            {
                // Not JSON: the digest stays generic and success stays false.
            }
        }

        var handleHint = resultHandle is null
            ? "Re-run the tool with a narrower request if you still need the data."
            : "The full result is stored under resultHandle: call read_tool_result.";

        return JsonSerializer.Serialize(new
        {
            compacted = true,
            success,
            unreadable = !parsed,
            message = message ?? "Tool result compacted to fit the context budget.",
            errorCode,
            affectedCount = affected,
            documentVersion,
            warnings,
            skills,
            skillsDropped,
            truncated = true,
            resultHandle,
            hint = handleHint
        }, DigestJsonOptions);
    }

    private static string? FindHandle(JsonElement root)
    {
        if (root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("resultHandle", out var nested)
            && nested.ValueKind == JsonValueKind.String)
        {
            return nested.GetString();
        }

        return root.TryGetProperty("resultHandle", out var direct)
            && direct.ValueKind == JsonValueKind.String
                ? direct.GetString()
                : null;
    }

    /// <summary>
    /// Packs whose skills left the projection: delivered verbatim before the
    /// pass and gone after it (#455). load_tool_pack carries its manuals in
    /// <c>data.skills</c>, a first write of a pack tool in root-level
    /// <c>skills</c> — both shapes count, digest entries (pack name without
    /// markdown) do not.
    /// </summary>
    private static List<string> CollectSkillPacksToResend(
        IReadOnlyList<AgentMessage> original,
        IReadOnlyList<AgentMessage> projected)
    {
        var deliveredBefore = CollectDeliveredSkillPacks(original);
        if (deliveredBefore.Count == 0)
            return new List<string>();

        var deliveredAfter = CollectDeliveredSkillPacks(projected);
        return deliveredBefore
            .Where(pack => !deliveredAfter.Contains(pack))
            .ToList();
    }

    private static HashSet<string> CollectDeliveredSkillPacks(
        IReadOnlyList<AgentMessage> messages)
    {
        var packs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role != AgentRole.Tool)
                continue;

            var content = message.Content;
            if (string.IsNullOrEmpty(content)
                || content!.IndexOf("\"skills\"", StringComparison.Ordinal) < 0)
            {
                continue;
            }

            CollectDeliveredSkillPacks(content!, packs);
        }

        return packs;
    }

    private static void CollectDeliveredSkillPacks(string content, HashSet<string> packs)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            CollectDeliveredSkillPacks(root, packs);
            if (root.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object)
            {
                CollectDeliveredSkillPacks(data, packs);
            }
        }
        catch (JsonException)
        {
            // Not JSON: no verbatim skill to protect.
        }
    }

    private static void CollectDeliveredSkillPacks(JsonElement container, HashSet<string> packs)
    {
        if (!container.TryGetProperty("skills", out var skills)
            || skills.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var entry in skills.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("pack", out var pack)
                || pack.ValueKind != JsonValueKind.String
                || !entry.TryGetProperty("markdown", out var markdown)
                || markdown.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(markdown.GetString()))
            {
                continue;
            }

            var name = pack.GetString();
            if (!string.IsNullOrEmpty(name))
                packs.Add(name!);
        }
    }

    /// <summary>Возвращает срез сырой истории от BaseRowId до указанной границы toRowId для хеширования чекпоинта.</summary>
    private static List<AgentMessage> RawSlice(
        AgentCompactionRequest request,
        int toRowId)
    {
        var raw = request.RawHistory;
        if (raw is null)
            return new List<AgentMessage>();

        var from = Math.Max(0, request.BaseRowId);
        var to = Math.Min(toRowId, raw.Count);
        if (to <= from)
            return new List<AgentMessage>();

        var slice = new List<AgentMessage>(to - from);
        for (var index = from; index < to; index++)
            slice.Add(raw[index]);
        return slice;
    }
}
