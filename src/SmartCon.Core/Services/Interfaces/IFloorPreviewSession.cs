namespace SmartCon.Core.Services.Interfaces;

/// <summary>
/// Управляемая сессия 5-уровневого инкрементального кэша этажа (<c>FM-07</c>, <c>FloorCache</c>)
/// на время жизни интерактивного окна превью тёплого пола.
/// При закрытии окна обязательно освобождается через <see cref="IDisposable.Dispose"/> для немедленного возврата RAM.
/// </summary>
public interface IFloorPreviewSession : IDisposable
{
    /// <summary>Идентификатор активной нативной сессии кэша в <c>agk_fh_core.dll</c> либо <c>null</c>, если кэш недоступен/закрыт.</summary>
    ulong? SessionId { get; }

    /// <summary>Признак активной открытой нативной сессии кэша.</summary>
    bool IsActive { get; }

    /// <summary>Сбрасывает накопленные записи и счётчики статистики кэша (например, при смене этажа или набора комнат).</summary>
    void Clear();
}
