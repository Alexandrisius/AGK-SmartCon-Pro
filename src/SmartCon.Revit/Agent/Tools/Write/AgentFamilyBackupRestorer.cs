using Autodesk.Revit.DB;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.Revit.Agent.Tools.Families;
using RevitFamily = Autodesk.Revit.DB.Family;

namespace SmartCon.Revit.Agent.Tools.Write;

/// <summary>
/// Общий помощник отката семейств: централизует открытие резервных файлов .rfa,
/// подавление диалогов и безопасных предупреждений Revit, net-zero poke и загрузку
/// семейства обратно в проект через единый <see cref="AgentFamilyLoadOptions"/>.
/// </summary>
internal static class AgentFamilyBackupRestorer
{
    /// <summary>
    /// Открывает резервный файл семейства <paramref name="backupPath"/>, проверяет имя
    /// семейства, выполняет net-zero poke и перезагружает семейство в проект.
    /// </summary>
    internal static void RestoreFromBackupFile(
        Document projectDocument,
        string backupPath,
        string? expectedFamilyName,
        ITransactionService transactions,
        IRevitContext revitContext,
        IList<string> warnings)
    {
        using var dialogs = AgentFamilyDialogSuppressor.BeginSafe(revitContext);
        using var failures = AgentFamilyFailuresSuppressor.Begin(projectDocument);

        var backupDoc = projectDocument.Application.OpenDocumentFile(backupPath);
        RevitFamily? loaded;
        try
        {
            var backupFamilyName = backupDoc.OwnerFamily?.Name;
            if (!string.IsNullOrEmpty(backupFamilyName)
                && !string.IsNullOrEmpty(expectedFamilyName)
                && !string.Equals(
                    backupFamilyName,
                    expectedFamilyName,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The backup contains family '" + backupFamilyName + "', not '" +
                    expectedFamilyName + "'.");
            }

            // Свежеоткрытый документ не имеет отмеченных изменений, поэтому Revit может пропустить
            // перезагрузку; net-zero poke предварительно помечает семейство изменённым (#209).
            AgentFamilyReloadPoke.TryPoke(backupDoc, transactions, expectedFamilyName ?? "family");
            loaded = backupDoc.LoadFamily(projectDocument, new AgentFamilyLoadOptions());
        }
        finally
        {
            AgentFamilyDocCloser.Close(backupDoc);
        }

        AppendSuppressedWarnings(dialogs, failures, warnings);

        if (loaded is null)
            throw new InvalidOperationException("Revit did not load the family from the backup.");
    }

    /// <summary>
    /// Загружает отредактированное в памяти семейство <paramref name="familyDocument"/>
    /// обратно в проект <paramref name="projectDocument"/> с подавлением диалогов и
    /// известных безопасных предупреждений.
    /// </summary>
    internal static RevitFamily LoadEditedFamily(
        Document familyDocument,
        Document projectDocument,
        IRevitContext revitContext,
        IList<string> warnings)
    {
        using var dialogs = AgentFamilyDialogSuppressor.BeginSafe(revitContext);
        using var failures = AgentFamilyFailuresSuppressor.Begin(projectDocument);

        var loaded = familyDocument.LoadFamily(projectDocument, new AgentFamilyLoadOptions());
        AppendSuppressedWarnings(dialogs, failures, warnings);

        if (loaded is null)
        {
            throw new InvalidOperationException(
                "Revit did not load the reverted family back into the project.");
        }

        return loaded;
    }

    private static void AppendSuppressedWarnings(
        AgentFamilyDialogSuppressor? dialogs,
        AgentFamilyFailuresSuppressor failures,
        IList<string> warnings)
    {
        if (dialogs is not null)
        {
            foreach (var dialog in dialogs.Suppressed)
            {
                warnings.Add(
                    "Revit dialog auto-dismissed while restoring family: '" +
                    dialog.DialogId + "' (" + dialog.Answer + ").");
            }
        }

        foreach (var line in failures.WarningLines())
            warnings.Add(line);
    }
}
