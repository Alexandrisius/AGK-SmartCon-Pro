using System.Text;
using SmartCon.Agent.Services;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Agent.ViewModels;

/// <summary>
/// Потокобезопасный буфер прогресса стриминга AI-агента.
/// Накапливает частые SSE-дельты (<see cref="AgentProgressKind.TextDelta"/> и
/// <see cref="AgentProgressKind.ReasoningDelta"/>) на фоновом потоке и отправляет их
/// в UI-поток батчами не чаще одного раза в <see cref="_flushIntervalMs"/> мс с приоритетом
/// <c>Background</c> (ниже кликов мыши и клавиатурного ввода в Revit).
/// </summary>
public sealed class AgentStreamProgressRouter : IProgress<AgentProgress>
{
    /// <summary>Интервал батчинга стриминговых дельт (~6–7 кадров/сек, без фриза UI Revit).</summary>
    public const int DefaultFlushIntervalMs = 150;

    private readonly IDispatcher _dispatcher;
    private readonly Action<string?, string?, bool> _applyDeltas;
    private readonly Action<AgentProgress> _applyEvent;
    private readonly int _flushIntervalMs;

    private readonly object _gate = new();
    private readonly StringBuilder _pendingReasoning = new();
    private readonly StringBuilder _pendingText = new();
    private bool _hasReasoningActivity;
    private bool _flushScheduled;
    private bool _completed;
    private int _lastFlushTick;

    /// <summary>
    /// Создаёт роутер прогресса для одного хода агента.
    /// </summary>
    /// <param name="dispatcher">Диспетчер UI-потока.</param>
    /// <param name="applyDeltas">Обработчик батча дельт (reasoningChunk, textChunk, thinkingStatus), вызываемый на UI-потоке.</param>
    /// <param name="applyEvent">Обработчик не-дельтовых событий хода (инструменты, статус, завершение), вызываемый на UI-потоке.</param>
    /// <param name="flushIntervalMs">Минимальный интервал между сбросами стриминговых дельт в UI.</param>
    public AgentStreamProgressRouter(
        IDispatcher dispatcher,
        Action<string?, string?, bool> applyDeltas,
        Action<AgentProgress> applyEvent,
        int flushIntervalMs = DefaultFlushIntervalMs)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _applyDeltas = applyDeltas ?? throw new ArgumentNullException(nameof(applyDeltas));
        _applyEvent = applyEvent ?? throw new ArgumentNullException(nameof(applyEvent));
        _flushIntervalMs = Math.Max(0, flushIntervalMs);
    }

    /// <summary>
    /// Принимает событие прогресса с любого потока (включая фоновый SSE-ридер LLM-клиента).
    /// </summary>
    public void Report(AgentProgress value)
    {
        if (value is null)
            return;

        if (value.Kind == AgentProgressKind.ReasoningDelta || value.Kind == AgentProgressKind.TextDelta)
        {
            EnqueueDelta(value.Kind == AgentProgressKind.ReasoningDelta, value.Text);
            return;
        }

        // Редкие управляющие события (ToolStarted, ToolCompleted, TurnCompleted, Status, Error)
        // выполняются на UI-потоке с предварительным сбросом накопленных дельт для сохранения порядка.
        if (_dispatcher.CheckAccess())
        {
            if (IsCompleted())
                return;

            FlushNowOnUiThread();
            _applyEvent(value);
        }
        else
        {
            _ = _dispatcher.InvokeAsync(() =>
            {
                if (IsCompleted())
                    return;

                FlushNowOnUiThread();
                _applyEvent(value);
            });
        }
    }

    /// <summary>
    /// Синхронно сбрасывает накопленные дельты в UI (должен вызываться на UI-потоке).
    /// </summary>
    public void FlushNowOnUiThread()
    {
        string? reasoningChunk;
        string? textChunk;
        bool hasReasoningActivity;

        lock (_gate)
        {
            _flushScheduled = false;
            if (_pendingReasoning.Length == 0 && _pendingText.Length == 0 && !_hasReasoningActivity)
                return;

            reasoningChunk = _pendingReasoning.Length > 0 ? _pendingReasoning.ToString() : null;
            textChunk = _pendingText.Length > 0 ? _pendingText.ToString() : null;
            hasReasoningActivity = _hasReasoningActivity;
            _pendingReasoning.Clear();
            _pendingText.Clear();
            _hasReasoningActivity = false;
            _lastFlushTick = Environment.TickCount;
        }

        _applyDeltas(reasoningChunk, textChunk, hasReasoningActivity);
    }

    /// <summary>
    /// Останавливает отложенные фоновые сбросы и очищает невыведенные дельты при завершении хода.
    /// </summary>
    public void CompleteAndClear()
    {
        lock (_gate)
        {
            _completed = true;
            _flushScheduled = false;
            _pendingReasoning.Clear();
            _pendingText.Clear();
            _hasReasoningActivity = false;
        }
    }

    /// <summary>Потокобезопасно проверяет, был ли роутер остановлен через <see cref="CompleteAndClear"/>.</summary>
    private bool IsCompleted()
    {
        lock (_gate)
            return _completed;
    }

    /// <summary>
    /// Добавляет стриминговую дельту в фоновый буфер и при необходимости планирует
    /// не более одного фонового сброса в UI на интервал <see cref="_flushIntervalMs"/>.
    /// </summary>
    private void EnqueueDelta(bool isReasoning, string? delta)
    {
        if (string.IsNullOrEmpty(delta))
            return;

        bool scheduleNow = false;
        int delayMs = 0;

        lock (_gate)
        {
            if (_completed)
                return;

            if (isReasoning)
            {
                _pendingReasoning.Append(delta);
                _hasReasoningActivity = true;
            }
            else
            {
                _pendingText.Append(delta);
            }

            if (_flushScheduled)
                return;

            _flushScheduled = true;
            var elapsedMs = unchecked(Environment.TickCount - _lastFlushTick);
            if (_flushIntervalMs == 0 || _lastFlushTick == 0 || elapsedMs >= _flushIntervalMs)
                scheduleNow = true;
            else
                delayMs = _flushIntervalMs - elapsedMs;
        }

        if (scheduleNow)
        {
            PostFlushToBackground();
        }
        else
        {
            _ = Task.Delay(delayMs).ContinueWith(
                _ => PostFlushToBackground(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>Отправляет задачу сброса накопленных дельт в UI-диспетчер с низким приоритетом Background.</summary>
    private void PostFlushToBackground()
    {
        if (IsCompleted())
            return;

        _dispatcher.PostBackground(() =>
        {
            if (IsCompleted())
                return;

            FlushNowOnUiThread();
        });
    }
}
