using System.Text.Json;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.Revit.Agent.Tools.Families;
using SmartCon.Revit.Util;

namespace SmartCon.Revit.Agent.Tools.Read;

/// <summary>
/// Closes a background model previously opened by open_model_background (or
/// any non-active document open in the session, resolved by path). Closing is
/// always without saving — the donor model is read-only by design, so
/// <c>Close(false)</c> discards nothing the agent authored. The close ritual
/// follows <see cref="AgentFamilyDocCloser"/> (#96 / REVIT-237190):
/// Close(false) → Marshal.ReleaseComObject → best-effort RevitBalloonNudge
/// that re-syncs the WPF render thread with the UI thread.
/// </summary>
public sealed class CloseModelTool : IAgentTool
{
    private readonly IRevitContext _revitContext;

    public CloseModelTool(IRevitContext revitContext)
    {
        _revitContext = revitContext ?? throw new ArgumentNullException(nameof(revitContext));
    }

    public AgentToolDefinition Definition { get; } = new()
    {
        Name = "close_model",
        Description =
            "Closes a background model opened by open_model_background without saving " +
            "(the donor model is never modified). Accepts documentId (from " +
            "open_model_background) or path. The active document cannot be closed by the " +
            "agent — close it in the Revit UI. Close the donor as soon as the read tour " +
            "is finished: an open background model holds memory.",
        Risk = AgentToolRisk.Read,
        SupportsDryRun = false,
        Category = "Read",
        TimeoutMs = 120000,
        InputSchemaJson =
            @"{""type"":""object"",""properties"":{" +
            @"""documentId"":{""type"":""string"",""description"":""documentId returned by open_model_background""}," +
            @"""path"":{""type"":""string"",""description"":""absolute path of the model to close (alternative to documentId)""}}," +
            @"""additionalProperties"":false}"
    };

    public Task<ToolResult> ExecuteAsync(
        AgentToolContext context,
        JsonElement args,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return context.Revit.RaiseAsync(
            app => CloseOnRevitThread(app, args),
            ct);
    }

    internal ToolResult CloseOnRevitThread(object app, JsonElement args)
    {
        var documentId = AgentJson.GetString(args, "documentId");
        var path = AgentJson.GetString(args, "path");

        if (string.IsNullOrWhiteSpace(documentId) && string.IsNullOrWhiteSpace(path))
        {
            var open = AgentBackgroundDocuments.ListAll();
            if (open.Count == 0)
            {
                return ToolResult.Fail(
                    "model_not_open",
                    "No background model is open. Call open_model_background(path=...) " +
                    "first.");
            }

            return ToolResult.Ok(
                AgentJson.Serialize(new
                {
                    openModels = open.Select(entry => new
                    {
                        documentId = entry.DocumentId,
                        path = entry.PathName
                    }).ToList()
                }),
                "documentId or path is required. Background models currently open: " +
                open.Count + ".");
        }

        if (!string.IsNullOrWhiteSpace(path))
            path = path!.Trim().Trim('"');

        var activeDocument = _revitContext.TryGetDocument();
        if (IsRequestTargetingActiveDocument(activeDocument, documentId, path))
        {
            return ToolResult.Fail(
                "model_is_active",
                "The requested model is the currently active document — the agent cannot " +
                "close it. The user closes active documents in the Revit UI " +
                "(File → Close). If you only meant to stop reading it, nothing else is " +
                "needed: reads against the active document do not hold it open.");
        }

        Document? document = null;
        var resolvedId = documentId;
        var openedByAgent = false;

        if (!string.IsNullOrWhiteSpace(documentId))
        {
            if (!AgentBackgroundDocuments.TryResolveEntry(documentId!, out document, out openedByAgent))
            {
                return ToolResult.Fail(
                    "model_not_open",
                    "No background model opened by the agent matches documentId '" + documentId +
                    "'. It was probably already closed or opened manually by the user.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(path))
        {
            if (!AgentBackgroundDocuments.TryResolveEntryByPath(path!, out resolvedId, out document, out openedByAgent))
            {
                return ToolResult.Fail(
                    "model_not_open",
                    "No background model opened by the agent matches path '" + path +
                    "'. It was probably already closed or opened manually by the user.");
            }
        }

        if (document is null)
        {
            return ToolResult.Fail(
                "model_not_open",
                "No open model matches the request.");
        }

        // Проверяем повторно после резолва по идентичности (разные обёртки активного документа).
        if (AgentDocumentIdentity.IsSameOpenDocument(document, activeDocument))
        {
            return ToolResult.Fail(
                "model_is_active",
                "The requested model is the currently active document — the agent cannot " +
                "close it. The user closes active documents in the Revit UI " +
                "(File → Close). If you only meant to stop reading it, nothing else is " +
                "needed: reads against the active document do not hold it open.");
        }

        if (!openedByAgent)
        {
            return ToolResult.Fail(
                "model_not_opened_by_agent",
                "The model was opened manually in the Revit UI, not by open_model_background. " +
                "Close it manually in Revit so no user edits can be lost.");
        }

        bool isModified;
        try
        {
            isModified = document.IsModified;
        }
        catch (Exception)
        {
            isModified = false;
        }

        if (isModified)
        {
            return ToolResult.Fail(
                "model_has_unsaved_changes",
                "The background model has unsaved modifications; refusing Close(false) so " +
                "changes cannot be lost.");
        }

        var title = SafeTitle(document);
        if (string.IsNullOrEmpty(resolvedId))
            resolvedId = AgentDocumentIdentity.GetDocumentId(document);

        var closed = false;
        try
        {
            closed = document.Close(false);
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "close_model could not close '" + title + "': " + ex.GetType().Name + ": " +
                ex.Message + " [Action: the document stays open; it can be closed " +
                "manually in Revit — no data was saved or changed]");
            return ToolResult.Fail(
                "tool_failed",
                "Revit refused to close the model: " + ex.GetType().Name + ": " + ex.Message +
                ". The model stays open; nothing was saved or changed.");
        }

        if (!closed)
        {
            SmartConLogger.Warn(
                "close_model: Revit returned false for Close(false) of '" + title +
                "' [Action: the model stays open in Revit and remains registered]");
            return ToolResult.Fail(
                "close_failed",
                "Revit refused to close model '" + title + "' (Close returned false). " +
                "The model stays open; nothing was saved or changed.",
                data: AgentJson.Serialize(new
                {
                    documentId = resolvedId,
                    title,
                    closed = false,
                    saved = false
                }));
        }

        AgentBackgroundDocuments.Unregister(resolvedId!);

        try
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(document);
        }
        catch (Exception)
        {
            // Управляемая обёртка уже не держит живой COM-объект.
        }

        try
        {
            RevitBalloonNudge.Nudge(" ");
        }
        catch (Exception)
        {
            // Восстановление render-потока выполняется по возможности.
        }

        SmartConLogger.Info(
            "close_model: closed '" + title + "' without saving (documentId unregistered)");

        return ToolResult.Ok(
            AgentJson.Serialize(new
            {
                documentId = resolvedId,
                title,
                closed = true,
                saved = false
            }),
            "Model '" + title + "' closed without saving.");
    }

    private static bool IsRequestTargetingActiveDocument(
        Document? activeDocument,
        string? documentId,
        string? path)
    {
        if (activeDocument is null || !activeDocument.IsValidObject)
            return false;

        if (!string.IsNullOrWhiteSpace(documentId))
        {
            try
            {
                if (string.Equals(
                        AgentDocumentIdentity.GetDocumentId(activeDocument),
                        documentId,
                        StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // Несохранённый документ сравниваем ниже по пути при наличии.
            }
        }

        if (!string.IsNullOrWhiteSpace(path)
            && !string.IsNullOrEmpty(activeDocument.PathName)
            && string.Equals(activeDocument.PathName, path, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string SafeTitle(Document document)
    {
        try
        {
            return document.Title;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}
