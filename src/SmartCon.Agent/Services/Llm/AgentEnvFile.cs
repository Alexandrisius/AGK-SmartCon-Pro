using System.IO;

namespace SmartCon.Agent.Services.Llm;

internal static class AgentEnvFile
{
    internal static string SecretsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AGK", "SmartCon", "Agent", "secrets.env");

    internal static IReadOnlyDictionary<string, string> Load()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var path = SecretsPath;
            if (!File.Exists(path))
                return result;

            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                    continue;

                var separator = line.IndexOf('=');
                if (separator <= 0)
                    continue;

                var key = line.Substring(0, separator).Trim();
                var value = line.Substring(separator + 1).Trim();
                if (value.Length >= 2
                    && ((value[0] == '"' && value[value.Length - 1] == '"')
                        || (value[0] == '\'' && value[value.Length - 1] == '\'')))
                {
                    value = value.Substring(1, value.Length - 2);
                }

                if (key.Length > 0)
                    result[key] = value;
            }
        }
        catch (Exception ex)
        {
            SmartCon.Core.Logging.SmartConLogger.Warn(
                "AgentEnvFile.Load failed: " + ex.GetType().Name + ": " + ex.Message +
                " [Action: set LLM credentials as environment variables]");
        }

        return result;
    }

    /// <summary>Удаляет символы перевода строки, чтобы значение не могло добавить новую переменную в .env.</summary>
    private static string SanitizeEnvPart(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return value!
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty)
            .Trim();
    }

    internal static bool Save(IReadOnlyDictionary<string, string> values)
    {
        try
        {
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in Load())
                merged[pair.Key] = pair.Value;

            foreach (var pair in values)
                merged[pair.Key] = pair.Value;

            var path = SecretsPath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var lines = new List<string>();
            foreach (var pair in merged.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                // Удаляем переводы строк из ключей и значений для защиты от env-инъекции.
                var safeKey = SanitizeEnvPart(pair.Key);
                if (safeKey.Length == 0)
                    continue;
                var safeValue = SanitizeEnvPart(pair.Value);
                lines.Add(safeKey + "=" + safeValue);
            }

            // Атомарная запись через временный файл исключает повреждение secrets.env при сбое или гонке.
            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(tempPath, lines);
            try
            {
                if (File.Exists(path))
                    File.Replace(tempPath, path, destinationBackupFileName: null);
                else
                    File.Move(tempPath, path);
            }
            catch (PlatformNotSupportedException)
            {
                File.Copy(tempPath, path, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Игнорируем ошибку удаления временного файла после успешной записи.
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            SmartCon.Core.Logging.SmartConLogger.Warn(
                "AgentEnvFile.Save failed: " + ex.GetType().Name + ": " + ex.Message +
                " [Action: check write access to %APPDATA%\\AGK\\SmartCon\\Agent]");
            return false;
        }
    }
}
