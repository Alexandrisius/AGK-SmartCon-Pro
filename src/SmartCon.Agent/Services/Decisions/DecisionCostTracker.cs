using System.Globalization;
using System.IO;
using SmartCon.Core.Logging;

namespace SmartCon.Agent.Services.Decisions;

/// <summary>
/// Накапливает расходы в USD, возвращаемые decision-моделью (<c>usage.cost</c>),
/// и при заданном пути сохраняет итоговую сумму на диск для восстановления между сессиями.
/// </summary>
public sealed class DecisionCostTracker
{
    private readonly object _gate = new();
    private readonly string? _storagePath;
    private decimal _totalUsd;

    public DecisionCostTracker(string? storagePath = null)
    {
        _storagePath = string.IsNullOrWhiteSpace(storagePath) ? null : storagePath;
        if (_storagePath is not null)
            _totalUsd = TryLoad(_storagePath);
    }

    public decimal TotalUsd
    {
        get
        {
            lock (_gate)
                return _totalUsd;
        }
    }

    /// <summary>Событие добавления стоимости одного запроса в USD.</summary>
    public event Action<decimal>? CostAdded;

    /// <summary>Увеличивает счётчик стоимости на <paramref name="usd"/> и сохраняет состояние.</summary>
    public void Add(decimal usd)
    {
        if (usd <= 0m)
            return;

        decimal snapshot;
        lock (_gate)
        {
            _totalUsd += usd;
            snapshot = _totalUsd;
            if (_storagePath is not null)
                TrySave(_storagePath, snapshot);
        }

        CostAdded?.Invoke(usd);
    }

    private static decimal TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path))
                return 0m;

            var text = File.ReadAllText(path).Trim();
            return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                   && parsed >= 0m
                ? parsed
                : 0m;
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "Could not read persisted decision cost tracker state: " + ex.Message +
                " [Action: check read access to " + Path.GetFileName(path) + "; counter starts from 0]");
            return 0m;
        }
    }

    private static void TrySave(string path, decimal totalUsd)
    {
        string? tempPath = null;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            // Используем уникальное имя временного файла для исключения гонок между потоками/процессами.
            tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tempPath, totalUsd.ToString("G29", CultureInfo.InvariantCulture));
            if (File.Exists(path))
                File.Replace(tempPath, path, destinationBackupFileName: null);
            else
                File.Move(tempPath, path);
        }
        catch (Exception ex)
        {
            if (tempPath is not null && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch (IOException) { }
            }

            SmartConLogger.Warn(
                "Could not persist decision cost tracker state: " + ex.Message +
                " [Action: check write access to " + Path.GetFileName(path) + "]");
        }
    }
}
