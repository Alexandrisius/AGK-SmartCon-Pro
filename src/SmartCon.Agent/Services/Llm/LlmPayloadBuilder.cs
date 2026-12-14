using System.Text.Json;
using SmartCon.Core.Models.Agent;

namespace SmartCon.Agent.Services.Llm;

internal static class LlmPayloadBuilder
{
    internal static Dictionary<string, object?> Build(
        AgentChatRequest request,
        AgentCachePlan? cache = null,
        AgentReasoningOptions? reasoning = null,
        int? maxOutputTokens = null,
        bool omitMaxOutputTokens = false,
        bool disableThinking = false)
    {
        var messages = request.Messages.Select(BuildMessage).ToList();
        var payload = new Dictionary<string, object?>
        {
            ["model"] = request.Model,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true }
        };

        if (request.Tools.Count > 0)
        {
            // Canonical name order: the tool block must be byte-identical between
            // requests with the same set, otherwise the provider cache misses (P.4).
            payload["tools"] = request.Tools
                .OrderBy(tool => tool.Name, StringComparer.Ordinal)
                .Select(BuildTool)
                .ToList();
        }

        if (request.Temperature.HasValue)
            payload["temperature"] = request.Temperature.Value;

        if (omitMaxOutputTokens)
        {
            // The provider rejected the budget parameter: send no max_tokens.
        }
        else if (maxOutputTokens.HasValue)
            payload["max_tokens"] = maxOutputTokens.Value;
        else if (request.MaxOutputTokens.HasValue)
            payload["max_tokens"] = request.MaxOutputTokens.Value;

        if (reasoning is not null)
        {
            if (reasoning.Format == AgentReasoningFormat.ReasoningEffort)
                payload["reasoning_effort"] = reasoning.Effort;
            else if (reasoning.Format == AgentReasoningFormat.ReasoningObject)
                payload["reasoning"] = new Dictionary<string, object?> { ["effort"] = reasoning.Effort };
        }
        else if (disableThinking)
        {
            // Явное отключение thinking для моделей с включённым по умолчанию мышлением (например, Z.ai GLM-4.6..5.2).
            payload["thinking"] = new Dictionary<string, object?> { ["type"] = "disabled" };
        }

        if (cache is not null)
        {
            if (!string.IsNullOrEmpty(cache.PromptCacheKey))
                payload["prompt_cache_key"] = cache.PromptCacheKey;

            foreach (var option in cache.ProviderOptions)
                payload[option.Key] = option.Value;

            if (cache.UseAnthropicBreakpoints)
                ApplyCacheBreakpoints(messages);
        }

        if (request.ProviderOptions is not null)
        {
            foreach (var option in request.ProviderOptions)
                payload[option.Key] = option.Value;
        }

        return payload;
    }

    /// <summary>
    /// Маркеры Anthropic <c>cache_control</c> (не более 4 на запрос):
    /// 1) статический системный блок (tools + system),
    /// 2) стабильные блоки &lt;session_context&gt; и &lt;conversation_checkpoint&gt;,
    /// 3) скользящий маркер на хвосте уже накопленной истории диалога при наличии
    ///    ответов ассистента/инструментов (не маркируя эфемерные &lt;turn_context&gt; и &lt;context_status&gt;).
    /// </summary>
    private static void ApplyCacheBreakpoints(List<object> messages)
    {
        var marked = 0;
        var hasDialogueHistory = false;

        for (var index = 0; index < messages.Count; index++)
        {
            if (messages[index] is not Dictionary<string, object?> message)
                continue;

            var role = message.TryGetValue("role", out var roleObj) ? roleObj as string : null;
            if (string.Equals(role, "assistant", StringComparison.Ordinal)
                || string.Equals(role, "tool", StringComparison.Ordinal))
            {
                hasDialogueHistory = true;
                continue;
            }

            if (marked >= 3 || !string.Equals(role, "system", StringComparison.Ordinal))
                continue;

            var text = message.TryGetValue("content", out var content) ? content as string : null;
            if (string.IsNullOrEmpty(text))
                continue;

            var isStatic = index == 0;
            var isSessionContext = text!.StartsWith("<session_context>", StringComparison.Ordinal);
            var isCheckpoint = text.StartsWith("<conversation_checkpoint>", StringComparison.Ordinal);
            if (!isStatic && !isSessionContext && !isCheckpoint)
                continue;

            MarkMessageCacheControl(message, text);
            marked++;
        }

        if (!hasDialogueHistory || marked >= 4)
            return;

        // Если в префиксе ещё не было assistant/tool (первый блок system), допроверим хвост.
        // Ставим скользящий маркер на последнее стабильное не-эфемерное сообщение истории.
        for (var index = messages.Count - 1; index >= 1; index--)
        {
            if (messages[index] is not Dictionary<string, object?> message)
                continue;

            var role = message.TryGetValue("role", out var roleObj) ? roleObj as string : null;
            if (string.Equals(role, "system", StringComparison.Ordinal))
                continue;

            if (message.TryGetValue("content", out var content))
            {
                if (content is string text
                    && !string.IsNullOrEmpty(text)
                    && !IsEphemeralControlMessage(text))
                {
                    MarkMessageCacheControl(message, text);
                    break;
                }

                if (content is List<object> parts && parts.Count > 0)
                {
                    // Мультимодальное сообщение пользователя (текст + изображения): ставим маркер на последний блок.
                    if (parts[parts.Count - 1] is Dictionary<string, object?> lastPart)
                    {
                        lastPart["cache_control"] = new Dictionary<string, object?> { ["type"] = "ephemeral" };
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Возвращает <c>true</c>, если текст представляет эфемерный служебный блок раунда/хода,
    /// на который нельзя ставить маркер кэширования <c>cache_control</c>.
    /// </summary>
    private static bool IsEphemeralControlMessage(string text) =>
        text.StartsWith("<context_status", StringComparison.Ordinal)
        || text.StartsWith("<turn_context>", StringComparison.Ordinal);

    /// <summary>Оборачивает строковое содержимое сообщения в блок с Anthropic-маркером <c>cache_control</c>.</summary>
    private static void MarkMessageCacheControl(Dictionary<string, object?> message, string text)
    {
        message["content"] = new List<object>
        {
            new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = text,
                ["cache_control"] = new Dictionary<string, object?> { ["type"] = "ephemeral" }
            }
        };
    }

    private static object BuildMessage(AgentMessage message)
    {
        switch (message.Role)
        {
            case AgentRole.System:
                return new Dictionary<string, object?>
                {
                    ["role"] = "system",
                    ["content"] = message.Content ?? string.Empty
                };

            case AgentRole.User:
                return new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = BuildUserContent(message)
                };

            case AgentRole.Assistant:
                return BuildAssistantMessage(message);

            case AgentRole.Tool:
                return new Dictionary<string, object?>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = message.ToolCallId ?? string.Empty,
                    ["content"] = message.Content ?? string.Empty
                };

            default:
                throw new ArgumentOutOfRangeException(nameof(message), message.Role, "Unknown agent role.");
        }
    }

    private static object BuildUserContent(AgentMessage message)
    {
        if (message.Attachments.Count == 0)
            return message.Content ?? string.Empty;

        var parts = new List<object>();
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            parts.Add(new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["text"] = message.Content
            });
        }

        foreach (var attachment in message.Attachments)
        {
            parts.Add(new Dictionary<string, object?>
            {
                ["type"] = "image_url",
                ["image_url"] = new Dictionary<string, object?>
                {
                    ["url"] = "data:" + attachment.MimeType + ";base64," + attachment.Base64Data
                }
            });
        }

        return parts;
    }

    private static object BuildAssistantMessage(AgentMessage message)
    {
        var result = new Dictionary<string, object?>
        {
            ["role"] = "assistant",
            ["content"] = string.IsNullOrEmpty(message.Content) ? null : message.Content
        };

        if (message.ToolCalls.Count > 0)
        {
            result["tool_calls"] = message.ToolCalls.Select(call => new Dictionary<string, object?>
            {
                ["id"] = call.Id,
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = call.Name,
                    ["arguments"] = call.ArgumentsJson
                }
            }).ToList();
        }

        if (!string.IsNullOrEmpty(message.ReasoningContent))
            result["reasoning_content"] = message.ReasoningContent;

        return result;
    }

    private static object BuildTool(AgentToolDefinition tool)
    {
        using var document = JsonDocument.Parse(tool.InputSchemaJson);
        return new Dictionary<string, object?>
        {
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = document.RootElement.Clone()
            }
        };
    }
}