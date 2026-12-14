namespace SmartCon.Core.Services.Interfaces;

/// <summary>
/// Абстракция диспетчера UI-потока для безопасного обновления ViewModel из фоновых задач.
/// </summary>
public interface IDispatcher
{
    /// <summary>Возвращает <c>true</c>, если вызов уже выполняется в UI-потоке.</summary>
    bool CheckAccess();

    /// <summary>Синхронно выполняет действие в UI-потоке.</summary>
    void Invoke(Action action);

    /// <summary>Асинхронно выполняет действие в UI-потоке со стандартным приоритетом.</summary>
    Task InvokeAsync(Action action, CancellationToken ct = default);

    /// <summary>
    /// Планирует выполнение действия в UI-потоке с фоновым приоритетом (ниже пользовательского ввода),
    /// чтобы частые обновления стриминга не блокировали клики мыши и интерфейс Revit.
    /// </summary>
    void PostBackground(Action action);
}
