using SmartCon.Core.Models.Agent;

namespace SmartCon.Agent.Services;

public static class AgentTokenEstimator
{
    public const int ImageTokenEstimate = 1024;

    public static int Estimate(AgentMessage message)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));

        var characters = message.Content?.Length ?? 0;
        characters += message.ReasoningContent?.Length ?? 0;
        foreach (var call in message.ToolCalls)
            characters += call.Name.Length + call.ArgumentsJson.Length;

        var divisor = ContainsCyrillic(message.Content)
                      || ContainsCyrillic(message.ReasoningContent)
                      || HasCyrillicToolCalls(message.ToolCalls)
            ? 2.5
            : 3.5;
        var tokens = (int)Math.Ceiling(characters / divisor) + 4;
        tokens += message.Attachments.Count * ImageTokenEstimate;
        return tokens;
    }

    /// <summary>
    /// Проверяет наличие заметной доли кириллицы в аргументах или именах tool calls,
    /// так как JSON-параметры русских имён видов/семейств расходуют больше токенов.
    /// </summary>
    private static bool HasCyrillicToolCalls(IReadOnlyList<AgentToolCall> calls)
    {
        for (var i = 0; i < calls.Count; i++)
        {
            if (ContainsCyrillic(calls[i].ArgumentsJson))
                return true;
        }

        return false;
    }

    public static int Estimate(IReadOnlyList<AgentMessage> messages)
    {
        var total = 0;
        foreach (var message in messages)
            total += Estimate(message);
        return total;
    }

    public static int EstimateText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var divisor = ContainsCyrillic(text) ? 2.5 : 3.5;
        return (int)Math.Ceiling(text!.Length / divisor);
    }

    public static int EstimateTools(IReadOnlyList<AgentToolDefinition> tools)
    {
        if (tools is null) throw new ArgumentNullException(nameof(tools));

        var total = 0;
        foreach (var tool in tools)
        {
            var characters = (tool.Name?.Length ?? 0)
                + (tool.Description?.Length ?? 0)
                + (tool.InputSchemaJson?.Length ?? 0);
            total += (int)Math.Ceiling(characters / 3.5) + 4;
        }

        return total;
    }

    public static int EstimateRequest(
        string? systemContent,
        IReadOnlyList<AgentMessage> messages,
        IReadOnlyList<AgentToolDefinition> tools)
    {
        if (messages is null) throw new ArgumentNullException(nameof(messages));

        return EstimateText(systemContent) + Estimate(messages) + EstimateTools(tools);
    }

    private static bool ContainsCyrillic(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        var value = text!;
        var cyrillic = 0;
        foreach (var character in value)
        {
            if (character is >= '\u0400' and <= '\u04FF')
                cyrillic++;
        }

        return cyrillic > 0 && cyrillic * 3 >= value.Length;
    }
}