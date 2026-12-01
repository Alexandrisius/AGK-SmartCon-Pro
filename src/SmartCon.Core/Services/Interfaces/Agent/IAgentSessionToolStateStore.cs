namespace SmartCon.Core.Services.Interfaces.Agent;

/// <summary>
/// Хранилище состояния загруженного каталога инструментов и отправленных инструкций пакетов
/// для восстановления контекста беседы между переключениями чатов и перезапусками Revit.
/// </summary>
public interface IAgentSessionToolStateStore
{
    /// <summary>
    /// Загружает сохранённое состояние инструментов и выданных паков-скиллов для беседы,
    /// либо <c>null</c>, если состояние для этой беседы ещё ни разу не сохранялось.
    /// </summary>
    Task<AgentSessionToolState?> GetToolStateAsync(Guid conversationId, CancellationToken ct);

    /// <summary>Сохраняет замороженный набор инструментов и выданные паки-скиллы в БД.</summary>
    Task SaveToolStateAsync(Guid conversationId, AgentSessionToolState state, CancellationToken ct);
}

/// <summary>Сериализуемый снимок активных инструментов и выданных инструкций пакетов сессии.</summary>
public sealed class AgentSessionToolState
{
    /// <summary>Список имён инструментов, зафиксированных в <c>FrozenToolNames</c> беседы.</summary>
    public IReadOnlyList<string> FrozenToolNames { get; init; } = Array.Empty<string>();

    /// <summary>Имена пакетов, чьи инструкции (<c>SkillMarkdown</c>) уже были доставлены в истории.</summary>
    public IReadOnlyList<string> SentPackSkills { get; init; } = Array.Empty<string>();
}
