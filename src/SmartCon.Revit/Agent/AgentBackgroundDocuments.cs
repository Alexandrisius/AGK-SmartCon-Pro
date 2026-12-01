using Autodesk.Revit.DB;

namespace SmartCon.Revit.Agent;

/// <summary>
/// Session registry of background (hidden) documents opened by the agent tools
/// (case 9 v2 multi-model reads, real-cases benchmark: «посмотри, как сделано в
/// модели-эталоне»). Maps documentId → live <see cref="Document"/> and
/// path → documentId so read tools can route by either.
///
/// I-05 exception (deliberate, read-only donors): the registry stores live
/// Document references of the current Revit session/process only — it is
/// process-local memory, never persisted between sessions, and the registered
/// documents are read-only donors on which the agent never opens write
/// transactions. The rule "do not store Document between transactions" still
/// applies to every write path; this registry exists so read tours can address
/// a background donor without re-opening the file per call.
///
/// Threading (I-01): all members must be called from the Revit API thread —
/// the same ExternalEvent callback the agent tools already run on. The lock is
/// defensive only (a tool could in theory be invoked from a test harness on
/// the same thread).
/// </summary>
public static class AgentBackgroundDocuments
{
    private sealed class Entry
    {
        public string DocumentId { get; set; } = string.Empty;

        public Document Document { get; set; } = null!;

        public string? PathName { get; set; }

        /// <summary>Признак, что документ был открыт в фоне самим агентом (а не пользователем в UI).</summary>
        public bool OpenedByAgent { get; set; }
    }

    private static readonly object Sync = new();
    private static readonly Dictionary<string, Entry> ById =
        new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> IdByPath =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Регистрирует (или обновляет) фоновый документ, запоминая, открыл ли его агент.
    /// </summary>
    internal static void Register(
        string documentId,
        Document document,
        string? pathName,
        bool openedByAgent = true)
    {
        if (string.IsNullOrEmpty(documentId) || document is null)
            return;

        lock (Sync)
        {
            if (ById.TryGetValue(documentId, out var existing))
            {
                // Сохраняем исходный статус владения документом при повторной регистрации.
                openedByAgent = existing.OpenedByAgent;
            }

            ById[documentId] = new Entry
            {
                DocumentId = documentId,
                Document = document,
                PathName = pathName,
                OpenedByAgent = openedByAgent
            };

            if (!string.IsNullOrEmpty(pathName))
                IdByPath[pathName!] = documentId;
        }
    }

    /// <summary>
    /// Разрешает фоновый документ по documentId. Устаревшие записи удаляются при обращении.
    /// </summary>
    internal static bool TryResolve(string documentId, out Document document) =>
        TryResolveEntry(documentId, out document, out _);

    /// <summary>
    /// Разрешает фоновый документ по documentId вместе с признаком владения агентом.
    /// </summary>
    internal static bool TryResolveEntry(
        string documentId,
        out Document document,
        out bool openedByAgent)
    {
        document = null!;
        openedByAgent = false;

        if (string.IsNullOrEmpty(documentId))
            return false;

        lock (Sync)
        {
            if (!ById.TryGetValue(documentId, out var entry)
                || !IsAlive(entry.Document))
            {
                RemoveLocked(documentId);
                return false;
            }

            document = entry.Document;
            openedByAgent = entry.OpenedByAgent;
            return true;
        }
    }

    /// <summary>Разрешает фоновый документ по пути к файлу (без учёта регистра).</summary>
    internal static bool TryResolveByPath(
        string path,
        out string documentId,
        out Document document) =>
        TryResolveEntryByPath(path, out documentId, out document, out _);

    /// <summary>Разрешает фоновый документ по пути к файлу вместе с признаком владения агентом.</summary>
    internal static bool TryResolveEntryByPath(
        string path,
        out string documentId,
        out Document document,
        out bool openedByAgent)
    {
        documentId = string.Empty;
        document = null!;
        openedByAgent = false;

        if (string.IsNullOrEmpty(path))
            return false;

        lock (Sync)
        {
            if (!IdByPath.TryGetValue(path, out var id)
                || !ById.TryGetValue(id, out var entry)
                || !IsAlive(entry.Document))
            {
                IdByPath.Remove(path);
                return false;
            }

            documentId = id;
            document = entry.Document;
            openedByAgent = entry.OpenedByAgent;
            return true;
        }
    }

    /// <summary>
    /// Закрывает без сохранения все фоновые документы, открытые самим агентом (например, при выходе из Revit).
    /// Не трогает документы, открытые пользователем в UI.
    /// </summary>
    public static int CloseAllOpenedByAgent()
    {
        List<Entry> toClose;
        lock (Sync)
        {
            toClose = ById.Values.Where(entry => entry.OpenedByAgent).ToList();
        }

        var closedCount = 0;
        foreach (var entry in toClose)
        {
            try
            {
                if (!IsAlive(entry.Document) || entry.Document.IsModified)
                    continue;

                if (entry.Document.Close(false))
                {
                    closedCount++;
                    Unregister(entry.DocumentId);
                    try
                    {
                        System.Runtime.InteropServices.Marshal.ReleaseComObject(entry.Document);
                    }
                    catch
                    {
                        // Игнорируем, если обёртка уже освобождена.
                    }
                }
            }
            catch
            {
                // При завершении работы Revit закрытие фоновых моделей идёт в режиме best-effort.
            }
        }

        return closedCount;
    }

    /// <summary>Removes a registry entry (after Close). Returns true when it existed.</summary>
    internal static bool Unregister(string documentId)
    {
        if (string.IsNullOrEmpty(documentId))
            return false;

        lock (Sync)
        {
            return RemoveLocked(documentId);
        }
    }

    /// <summary>All live registry entries (for close_model without arguments).</summary>
    internal static IReadOnlyList<(string DocumentId, string? PathName)> ListAll()
    {
        lock (Sync)
        {
            var result = new List<(string, string?)>(ById.Count);
            foreach (var entry in ById.Values)
            {
                if (IsAlive(entry.Document))
                    result.Add((entry.DocumentId, entry.PathName));
            }

            return result;
        }
    }

    internal static void ClearForTests()
    {
        lock (Sync)
        {
            ById.Clear();
            IdByPath.Clear();
        }
    }

    private static bool RemoveLocked(string documentId)
    {
        if (!ById.TryGetValue(documentId, out var entry))
            return false;

        ById.Remove(documentId);
        if (!string.IsNullOrEmpty(entry.PathName)
            && IdByPath.TryGetValue(entry.PathName!, out var mappedId)
            && string.Equals(mappedId, documentId, StringComparison.Ordinal))
        {
            IdByPath.Remove(entry.PathName!);
        }

        return true;
    }

    private static bool IsAlive(Document document) =>
        document is not null && document.IsValidObject;
}
