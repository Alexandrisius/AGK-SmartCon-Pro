using System.Collections.Concurrent;
using System.Diagnostics;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;

namespace SmartCon.Agent.Events;

public sealed class AgentAwaitableEvent : IAgentAwaitableEvent
{
    /// <summary>
    /// A queued action that waited longer than this means the Revit main thread
    /// was blocked; the caller will likely hit the per-tool timeout (H1-10).
    /// </summary>
    internal const int SlowQueueWarnThresholdMs = 60000;

    private readonly ConcurrentQueue<Entry> _queue = new();
    private readonly IRevitContextWriter? _contextWriter;
    private Action? _onRaise;

    public AgentAwaitableEvent(IRevitContextWriter? contextWriter = null)
    {
        _contextWriter = contextWriter;
    }

    internal int PendingCount => _queue.Count;

    public void Initialize(Action onRaise)
    {
        _onRaise = onRaise ?? throw new ArgumentNullException(nameof(onRaise));
    }

    public Task RaiseAsync(Action<object> actionWithApp, CancellationToken ct = default)
    {
        ThrowIfNull(actionWithApp);
        EnsureInitialized();

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Entry? entry = null;
        entry = new Entry(
            app => InvokeGuarded(entry!, actionWithApp, app, tcs, ct),
            Stopwatch.GetTimestamp());
        entry.Registration = RegisterCancellation(entry, tcs, ct);
        _queue.Enqueue(entry);
        _onRaise!.Invoke();
        return tcs.Task;
    }

    public Task<T> RaiseAsync<T>(Func<object, T> funcWithApp, CancellationToken ct = default)
    {
        ThrowIfNull(funcWithApp);
        EnsureInitialized();

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Entry? entry = null;
        entry = new Entry(
            app => InvokeGuarded(entry!, funcWithApp, app, tcs, ct),
            Stopwatch.GetTimestamp());
        entry.Registration = RegisterCancellation(entry, tcs, ct);
        _queue.Enqueue(entry);
        _onRaise!.Invoke();
        return tcs.Task;
    }

    public void ProcessQueue(object revitApp)
    {
        using var _scope = SmartConLogger.BeginScope("Agent", ("Method", nameof(ProcessQueue)));
        UpdateRevitContext(revitApp);
        var processed = 0;
        while (_queue.TryDequeue(out var entry))
        {
            processed++;
            var waitedMs = (Stopwatch.GetTimestamp() - entry.EnqueuedAt) * 1000.0 / Stopwatch.Frequency;
            var waitedText = waitedMs.ToString("F0");
            if (IsSlowQueueWait(waitedMs))
            {
                SmartConLogger.Warn(
                    "[AgentAwaitable] Execute start: waited=" + waitedText +
                    "ms, pending=" + _queue.Count +
                    " [Action: the Revit main thread is busy; the agent call may time out]");
            }
            else
            {
                SmartConLogger.Debug(
                    "[AgentAwaitable] Execute start: waited=" + waitedText +
                    "ms, pending=" + _queue.Count);
            }

            entry.Action(revitApp);
        }

        if (processed > 0)
            SmartConLogger.Debug("[AgentAwaitable] Drained " + processed + " action(s)");
    }

    internal static bool IsSlowQueueWait(double waitedMs) =>
        waitedMs > SlowQueueWarnThresholdMs;

    private void UpdateRevitContext(object revitApp)
    {
        if (_contextWriter is null)
            return;

        try
        {
            _contextWriter.SetContext(revitApp);
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "[AgentAwaitable] Revit context update failed: " +
                ex.GetType().Name + ": " + ex.Message +
                " [Action: ensure ExternalEvent.Execute receives a UIApplication; " +
                "tools will fail with no_active_document otherwise]");
        }
    }

    private static void InvokeGuarded<T>(
        Entry entry,
        Func<object, T> func,
        object app,
        TaskCompletionSource<T> tcs,
        CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || !entry.TryBeginExecution())
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            tcs.TrySetResult(func(app));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            tcs.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            SmartConLogger.Error(
                "[AgentAwaitable] Revit callback failed: " + ex.GetType().Name + ": " + ex.Message);
            tcs.TrySetException(ex);
        }
        finally
        {
            entry.MarkCompleted();
        }
    }

    private static void InvokeGuarded(
        Entry entry,
        Action<object> action,
        object app,
        TaskCompletionSource<bool> tcs,
        CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || !entry.TryBeginExecution())
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            action(app);
            tcs.TrySetResult(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            tcs.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            SmartConLogger.Error(
                "[AgentAwaitable] Revit callback failed: " + ex.GetType().Name + ": " + ex.Message);
            tcs.TrySetException(ex);
        }
        finally
        {
            entry.MarkCompleted();
        }
    }

    /// <summary>
    /// Регистрирует отмену только пока задача ещё ждёт в очереди: уже выполняющийся
    /// на потоке Revit делегат не обрывается досрочно, чтобы не потерять ChangeSet.
    /// </summary>
    private static CancellationTokenRegistration RegisterCancellation<T>(
        Entry entry,
        TaskCompletionSource<T> tcs,
        CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
            return default;

        return ct.Register(() =>
        {
            if (entry.TryCancelFromQueue())
                tcs.TrySetCanceled(ct);
        });
    }

    private void EnsureInitialized()
    {
        if (_onRaise is null)
        {
            throw new InvalidOperationException(
                "AgentAwaitableEvent is not initialized. Call Initialize(onRaise) at startup.");
        }
    }

    private static void ThrowIfNull(object? value)
    {
#if NET8_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(value);
#else
        if (value is null)
            throw new ArgumentNullException(nameof(value));
#endif
    }

    private sealed class Entry
    {
        private const int StateQueued = 0;
        private const int StateExecuting = 1;
        private const int StateCompletedOrCancelled = 2;

        private int _state = StateQueued;
        private CancellationTokenRegistration _registration;

        public Entry(Action<object> action, long enqueuedAt)
        {
            Action = action;
            EnqueuedAt = enqueuedAt;
        }

        public Action<object> Action { get; }

        public long EnqueuedAt { get; }

        public CancellationTokenRegistration Registration
        {
            set
            {
                _registration = value;
                if (Volatile.Read(ref _state) == StateCompletedOrCancelled)
                    DisposeRegistration();
            }
        }

        public bool TryBeginExecution() =>
            Interlocked.CompareExchange(ref _state, StateExecuting, StateQueued) == StateQueued;

        public bool TryCancelFromQueue() =>
            Interlocked.CompareExchange(ref _state, StateCompletedOrCancelled, StateQueued) == StateQueued;

        public void MarkCompleted()
        {
            Interlocked.Exchange(ref _state, StateCompletedOrCancelled);
            DisposeRegistration();
        }

        private void DisposeRegistration()
        {
            try
            {
                _registration.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // CancellationTokenSource уже был уничтожен вызывающей стороной.
            }
        }
    }
}