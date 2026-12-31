using System.Globalization;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Нативная реализация сессии инкрементального кэша этажа (<c>FM-07</c>) поверх опкодов
/// <c>0x2031</c> / <c>0x2032</c> / <c>0x2033</c> в <c>agk_fh_core.dll</c>.
/// Гарантирует сериализацию параллельных вызовов к одной сессии, отсутствие TOCTOU при <see cref="Dispose"/>
/// и неблокирующий отложенный сброс <see cref="Clear"/> (безопасно вызывать с UI-потока Revit).
/// </summary>
public sealed class NativeFloorPreviewSession : IFloorPreviewSession
{
    /// <summary>Объект синхронизации состояния жизненного цикла сессии.</summary>
    private readonly object _lifecycleLock = new();

    /// <summary>
    /// Семафор сериализации нативных расчётов <c>OP_PREVIEW_FLOOR</c> внутри одной сессии кэша.
    /// Без обращения к <c>AvailableWaitHandle</c> не выделяет Win32-дескриптор ОС, поэтому намеренно
    /// не освобождается в <see cref="Dispose"/> (исключает <see cref="ObjectDisposedException"/> при конкурентном выходе).
    /// </summary>
    private readonly SemaphoreSlim _callGate = new(1, 1);

    /// <summary>Хранимый нативный идентификатор сессии кэша (0 = сессия не открыта или закрыта).</summary>
    private ulong _sessionId;

    /// <summary>Счётчик активных вызовов, удерживающих сессию (защита от TOCTOU при <see cref="Dispose"/>).</summary>
    private int _activeCalls;

    /// <summary>Признак отложенной очистки кэша перед следующим расчётом (устанавливается из <see cref="Clear"/>).</summary>
    private bool _pendingClear;

    /// <summary>Признак того, что вызван <see cref="Dispose"/> и новые расчёты не должны использовать сессию.</summary>
    private bool _disposed;

    /// <summary>Создаёт новую сессию инкрементального кэша в нативном ядре.</summary>
    public NativeFloorPreviewSession()
    {
        if (NativeFloorHeatingBridge.TryCreateFloorSession(out var id, out var error) && id > 0)
        {
            _sessionId = id;
            SmartConLogger.Debug("FloorHeating preview cache session created: sessionId=" + id.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            _sessionId = 0;
            SmartConLogger.Debug("FloorHeating preview cache session unavailable (fallback stateless): " + (error ?? "none"));
        }
    }

    /// <inheritdoc />
    public ulong? SessionId
    {
        get
        {
            lock (_lifecycleLock)
                return !_disposed && _sessionId > 0 ? _sessionId : null;
        }
    }

    /// <inheritdoc />
    public bool IsActive => SessionId.HasValue;

    /// <inheritdoc />
    public void Clear()
    {
        // Сначала атомарно помечаем необходимость очистки, чтобы исключить окно гонки
        // между промахом Wait(0) и немедленным входом нового TryBeginCall().
        lock (_lifecycleLock)
        {
            if (_disposed || _sessionId == 0)
                return;
            _pendingClear = true;
        }

        // Не блокируем вызывающий (в т.ч. UI Revit) поток на P/Invoke во время активного расчёта:
        // если семафор свободен — чистим сразу под защитой _activeCalls; иначе очистит следующий TryBeginCall().
        if (!_callGate.Wait(0))
            return;

        ulong idToClear;
        lock (_lifecycleLock)
        {
            if (_disposed || _sessionId == 0 || !_pendingClear)
            {
                _callGate.Release();
                return;
            }
            _pendingClear = false;
            _activeCalls++;
            idToClear = _sessionId;
        }

        try
        {
            ExecuteNativeClear(idToClear);
        }
        finally
        {
            EndCall();
        }
    }

    /// <summary>
    /// Захватывает эксклюзивный доступ к сессии на время одного расчёта с поддержкой <paramref name="cancellationToken"/>.
    /// Должен быть парно завершён вызовом <see cref="EndCall"/> в блоке <c>finally</c>.
    /// </summary>
    internal bool TryBeginCall(CancellationToken cancellationToken, out ulong? sessionId)
    {
        sessionId = null;
        _callGate.Wait(cancellationToken);

        ulong id;
        bool needClear;
        lock (_lifecycleLock)
        {
            if (_disposed || _sessionId == 0)
            {
                _callGate.Release();
                return false;
            }
            _activeCalls++;
            id = _sessionId;
            needClear = _pendingClear;
            _pendingClear = false;
        }

        if (needClear)
        {
            try
            {
                ExecuteNativeClear(id);
            }
            catch
            {
                // Освобождаем _activeCalls и _callGate при любом исключении, чтобы не допустить deadlock.
                EndCall();
                throw;
            }
        }

        sessionId = id;
        return true;
    }

    /// <summary>Завершает захват сессии и выполняет отложенное закрытие <c>0x2032</c>, если во время вызова пришёл <see cref="Dispose"/>.</summary>
    internal void EndCall()
    {
        ulong idToClose = 0;
        lock (_lifecycleLock)
        {
            if (_activeCalls > 0)
                _activeCalls--;
            if (_disposed && _activeCalls == 0 && _sessionId > 0)
            {
                idToClose = _sessionId;
                _sessionId = 0;
            }
        }

        try
        {
            if (idToClose > 0)
                ExecuteNativeClose(idToClose);
        }
        finally
        {
            _callGate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ulong idToClose = 0;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            // Если прямо сейчас идёт нативный вызов — не закрываем сессию под ним; её освободит EndCall().
            if (_activeCalls == 0 && _sessionId > 0)
            {
                idToClose = _sessionId;
                _sessionId = 0;
            }
        }

        if (idToClose > 0)
            ExecuteNativeClose(idToClose);
    }

    /// <summary>Выполняет нативную очистку кэша (<c>0x2033</c>) с безопасным логированием.</summary>
    private static void ExecuteNativeClear(ulong id)
    {
        if (!NativeFloorHeatingBridge.TryClearFloorSession(id, out var error))
        {
            SmartConLogger.Debug("FloorHeating preview cache session clear returned false: sessionId=" +
                id.ToString(CultureInfo.InvariantCulture) + ", error=" + (error ?? "none"));
        }
    }

    /// <summary>Выполняет нативное закрытие сессии (<c>0x2032</c>) с безопасным логированием.</summary>
    private static void ExecuteNativeClose(ulong id)
    {
        if (NativeFloorHeatingBridge.TryCloseFloorSession(id, out var error))
        {
            SmartConLogger.Debug("FloorHeating preview cache session closed: sessionId=" + id.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            SmartConLogger.Debug("FloorHeating preview cache session close warning: sessionId=" +
                id.ToString(CultureInfo.InvariantCulture) + ", error=" + (error ?? "none"));
        }
    }
}
