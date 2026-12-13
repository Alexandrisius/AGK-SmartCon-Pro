using System.Text.Json;
using Autodesk.Revit.DB;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Revit.Agent.Tools.Project;

namespace SmartCon.Revit.Agent.Tools.Read;

/// <summary>
/// Lists the project parameter bindings of the active document
/// (doc.ParameterBindings): name, shared flag, GUID, binding type, categories,
/// parameter group and visibility. Duplicate names with different GUIDs are
/// reported as separate rows; an empty list is a valid answer.
/// </summary>
public sealed class ListProjectParametersTool : AgentReadToolBase
{
    private const int DefaultLimit = 50;

    public ListProjectParametersTool(IRevitContext revitContext) : base(revitContext)
    {
    }

    public override AgentToolDefinition Definition { get; } = new()
    {
        Name = "list_project_parameters",
        Risk = AgentToolRisk.Read,
        SupportsDryRun = false,
        Description =
            "Lists the project parameters bound in the active project: name, isShared, guid, " +
            "bindingType (instance|type), categories, parameterGroup and visible. Same-name " +
            "definitions with different GUIDs are separate rows. Filters: " +
            "parameterNameContains, categoryContains; paged with limit/offset. Use it before " +
            "add_project_shared_parameter to check whether a parameter is already bound, and " +
            "after it to verify the binding. An empty list means the project has no project " +
            "parameters (valid, not an error).",
        InputSchemaJson = @"{""type"":""object"",""properties"":{" + DocumentIdPropertyJson + @"""parameterNameContains"":{""type"":""string"",""description"":""Parameter name filter (case-insensitive substring)""},""categoryContains"":{""type"":""string"",""description"":""Category name filter (case-insensitive substring, matches any bound category)""},""compact"":{""type"":""boolean"",""default"":false,""description"":""Omit the categories array and return categoriesCount instead so all project bindings fit in one call""},""includeCategories"":{""type"":""boolean"",""default"":true,""description"":""When false, omit the categories array and return categoriesCount instead""},""limit"":{""type"":""integer"",""default"":50,""maximum"":500},""offset"":{""type"":""integer"",""default"":0},""fields"":{""type"":""array"",""description"":""Allowed: name,isShared,guid,bindingType,categories,categoriesCount,parameterGroup,visible,definitionId. Returned keys match the requested names."",""items"":{""type"":""string""}}},""additionalProperties"":false}"
    };

    private static readonly string[] AllowedFields =
    {
        "name", "isShared", "guid", "bindingType", "categories", "categoriesCount", "parameterGroup", "visible",
        "definitionId"
    };

    protected override ToolResult Execute(Document doc, JsonElement args, CancellationToken ct)
    {
        if (doc.IsFamilyDocument)
        {
            return ToolResult.Fail(
                "not_a_project_document",
                "Project parameter bindings live in a project document; the active document " +
                "is a family. [Action: open the project and retry]");
        }

        var nameContains = AgentJson.GetString(args, "parameterNameContains");
        var categoryContains = AgentJson.GetString(args, "categoryContains");
        var compact = AgentJson.GetBool(args, "compact", false);
        var includeCategories = !compact && AgentJson.GetBool(args, "includeCategories", true);
        var limit = AgentPaging.NormalizeLimit(
            AgentJson.GetInt(args, "limit", DefaultLimit),
            DefaultLimit,
            AgentPaging.MaxLimit);
        var offset = AgentPaging.NormalizeOffset(AgentJson.GetInt(args, "offset", 0));
        var fields = AgentJson.GetStringArray(args, "fields");

        var rows = AgentProjectParameterReader.Collect(doc);
        ct.ThrowIfCancellationRequested();
        var totalInProject = rows.Count;

        if (!string.IsNullOrWhiteSpace(nameContains))
        {
            rows = rows.Where(row =>
                    row.Name.IndexOf(nameContains!, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(categoryContains))
        {
            rows = rows.Where(row => row.Categories.Any(category =>
                    category.IndexOf(categoryContains!, StringComparison.OrdinalIgnoreCase) >= 0))
                .ToList();
        }

        var total = rows.Count;
        var filtered = !string.IsNullOrWhiteSpace(nameContains)
                       || !string.IsNullOrWhiteSpace(categoryContains);
        var page = AgentPaging.Slice(rows, offset, limit);
        var projected = new List<Dictionary<string, object?>>();
        foreach (var row in page)
        {
            projected.Add(Project(row, fields, includeCategories));
        }

        var nextOffset = offset + projected.Count;
        var payload = new Dictionary<string, object?>
        {
            ["total"] = total,
            ["totalInProject"] = totalInProject,
            ["filtered"] = filtered,
            ["parameters"] = projected,
            ["returned"] = projected.Count,
            ["offset"] = offset,
            ["nextOffset"] = nextOffset < total ? nextOffset : (int?)null,
            ["truncated"] = nextOffset < total,
            ["hint"] = "Pass the exact name to add_project_shared_parameter; it reports " +
                       "definition_not_found when the shared parameter file has no such " +
                       "definition (list_shared_parameters shows the file side)."
        };

        if (projected.Count == 0)
        {
            return ToolResult.Ok(
                AgentJson.Serialize(payload),
                filtered
                    ? "The project has no project parameters matching the request " +
                      "(scanned " + totalInProject + " binding(s) in total)."
                    : "The project has no project parameters (valid, not an error).");
        }

        // The ФОП session read "136 of 136" as "everything"; the matched count,
        // the whole-project denominator and the page cut are three different
        // numbers and all three belong in the message.
        var messageText = "Read " + projected.Count + " of " + total + " matching binding(s)" +
                          (filtered
                              ? " (filter applied; " + totalInProject + " parameter definition(s) bound in the project)"
                              : string.Empty) +
                          (nextOffset < total
                              ? ", page " + (offset + 1) + "-" + nextOffset + " — more with offset " + nextOffset
                              : string.Empty) +
                          ".";
        return ToolResult.Ok(AgentJson.Serialize(payload), messageText);
    }

    /// <summary>
    /// Формирует JSON-строку проектного параметра; при compact/includeCategories=false заменяет длинный список категорий на categoriesCount.
    /// </summary>
    private static Dictionary<string, object?> Project(
        AgentProjectParameterReader.ProjectParameterRow row,
        IReadOnlyList<string> fields,
        bool includeCategories)
    {
        var full = new Dictionary<string, object?>
        {
            ["name"] = row.Name,
            ["isShared"] = row.IsShared,
            ["guid"] = row.Guid?.ToString("D"),
            ["bindingType"] = row.BindingType,
            ["categories"] = row.Categories,
            ["categoriesCount"] = row.Categories.Count,
            ["parameterGroup"] = row.ParameterGroup,
            ["visible"] = row.Visible,
            ["definitionId"] = row.DefinitionId
        };

        if (fields.Count == 0)
        {
            if (!includeCategories)
                full.Remove("categories");
            else
                full.Remove("categoriesCount");
            return full;
        }

        var selected = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (full.TryGetValue(field, out var value))
                selected[field] = value;
        }

        return selected;
    }
}
