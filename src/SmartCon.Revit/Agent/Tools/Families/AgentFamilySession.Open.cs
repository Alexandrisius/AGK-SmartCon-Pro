using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;
using SmartCon.Core.Logging;
using SmartCon.Revit.Agent.Tools.Write;

namespace SmartCon.Revit.Agent.Tools.Families;

internal sealed partial class AgentFamilySession
{
    /// <summary>
    /// Открывает документ семейства через EditFamily с подавлением модальных диалогов UIApplication.
    /// Переносит подавленные диалоги в outcome.Warnings в finally, чтобы диагностика не терялась при исключении.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static Document OpenWithDialogSuppression(
        Document projectDoc,
        RevitFamily family,
        SmartCon.Core.Services.Interfaces.IRevitContext revitContext,
        WriteOutcome outcome)
    {
        using var dialogs = AgentFamilyDialogSuppressor.Begin(revitContext);
        try
        {
            return projectDoc.EditFamily(family);
        }
        finally
        {
            foreach (var dialog in dialogs.Suppressed)
            {
                // Диалог Dialog_Revit_DocWarnDialog, закрытый через commandlink1 (например, отсоединение элементов),
                // маркируется тем же маркером, что и авто-разрешённые Failures, чтобы оператор увидел его в итогах джобы.
                var prefix = string.Equals(dialog.Answer, "commandlink1", StringComparison.Ordinal)
                    ? "Revit failure auto-resolved while editing the family: dialog '"
                    : "Revit dialog auto-dismissed while opening the family: '";
                outcome.Warnings.Add(
                    prefix + dialog.DialogId + "' (" + dialog.Answer + ").");
            }
        }
    }

    /// <summary>
    /// Открывает документ семейства через EditFamily с активным подавлением модальных диалогов
    /// и Revit Failures (включая UnstableConstraintInFamily), а также самовосстановлением от зависших сиротских документов.
    /// </summary>
    internal static Document? OpenFamilyDocumentWithSelfHeal(
        Document projectDoc,
        RevitFamily family,
        WriteOutcome outcome,
        SmartCon.Core.Services.Interfaces.IRevitContext? revitContext,
        AgentFamilyFailuresSuppressor? externalFailures = null)
    {
        // Если внешний подавитель не передан (например, из Backup), создаём временный на время EditFamily.
        using var ownedFailures = externalFailures is null
            ? AgentFamilyFailuresSuppressor.Begin(projectDoc)
            : null;
        var activeFailures = externalFailures ?? ownedFailures!;
        Document? familyDoc;
        try
        {
            familyDoc = revitContext is SmartCon.Revit.Context.IRevitUIContext
                ? OpenWithDialogSuppression(projectDoc, family, revitContext, outcome)
                : projectDoc.EditFamily(family);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            var healed = AgentFamilyDocCloser.CloseOrphanFamilyDocuments(projectDoc);
            if (healed > 0)
            {
                SmartConLogger.Warn(
                    "family_open_conflict while opening '" + family.Name + "': closed " + healed +
                    " orphan family document(s) left over from an interrupted operation and retried once " +
                    "[Action: if it still refuses, check the Family Editor manually]");
                try
                {
                    familyDoc = revitContext is SmartCon.Revit.Context.IRevitUIContext
                        ? OpenWithDialogSuppression(projectDoc, family, revitContext, outcome)
                        : projectDoc.EditFamily(family);
                    outcome.Warnings.Add(
                        "family_open_conflict self-healed: " + healed +
                        " orphan family document(s) from an interrupted operation were closed.");
                }
                catch (Exception retryEx)
                {
                    SmartConLogger.Warn(
                        "EditFamily failed after orphan cleanup for '" + family.Name + "': " +
                        retryEx.GetType().Name + ": " + retryEx.Message +
                        " (suppressedFailures=" + activeFailures.Suppressed.Count +
                        ") [Action: open the family manually in Revit Family Editor to inspect blocking warnings]");
                    Fail(
                        outcome,
                        "family_open_conflict",
                        "Revit refused to open the family document even after closing " + healed +
                        " orphan family document(s): " + retryEx.Message,
                        "Close the Family Editor for '" + family.Name + "' or check it for unsuppressed " +
                        "Revit warnings/errors on open, then retry.");
                    return null;
                }
            }
            else
            {
                SmartConLogger.Warn(
                    "EditFamily refused for '" + family.Name + "': " + ex.Message +
                    " (suppressedFailures=" + activeFailures.Suppressed.Count +
                    ") [Action: open the family manually in Revit Family Editor to check whether it is already open or shows an unsuppressed warning]");
                Fail(
                    outcome,
                    "family_open_conflict",
                    "Revit refused to open the family document: " + ex.Message,
                    "Close the Family Editor for '" + family.Name + "' (if open) or inspect the family " +
                    "for unsuppressed Revit warnings/errors on open, then retry.");
                return null;
            }
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            Fail(
                outcome,
                "family_not_editable",
                "Revit refused to open the family document: " + ex.Message,
                "Use list_families and pick a loadable, editable family.");
            return null;
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "EditFamily unexpected error for '" + family.Name + "': " +
                ex.GetType().Name + ": " + ex.Message +
                " [Action: check the family manually in the Family Editor]");
            Fail(
                outcome,
                "family_open_failed",
                "The family document could not be opened: " + ex.GetType().Name + ": " + ex.Message,
                "Close the Family Editor and retry; if the problem repeats, check the family " +
                "in the Family Editor manually.");
            return null;
        }

        if (familyDoc is null)
        {
            Fail(
                outcome,
                "family_open_failed",
                "Revit did not return a family document for '" + family.Name + "'.",
                "Close the Family Editor and retry.");
            return null;
        }

        if (ownedFailures is not null && ownedFailures.Suppressed.Count > 0)
        {
            outcome.Warnings.AddRange(ownedFailures.WarningLines());
        }

        return familyDoc;
    }
}
