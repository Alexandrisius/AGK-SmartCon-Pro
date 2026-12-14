using System.Text.Json.Serialization;
using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Core.Services.Agent;
using SmartCon.Revit.Agent.Tools.Families;
using SmartCon.Revit.Agent.Tools.Write;

namespace SmartCon.Revit.Agent.Jobs.Actions;

/// <summary>
/// Family-definition job action: adds one or more parameters (normal or shared,
/// with an optional authored formula) to every selected family — the bulk path
/// of <c>add_family_parameter</c>. One family is one frozen unit that owns the
/// whole family-document lifecycle (backup, edit, load-back, close); the preview
/// reports existing names as skips so a migration over N families is one preview
/// + one apply instead of N single-family calls.
/// </summary>
public sealed partial class AddFamilyParametersJobAction : RevitJobActionBase
{
    /// <summary>Per-family add problems: duplicate name, bad spec, refused formula.</summary>
    private const string FamilyAddInvalid = "family_add_invalid";

    private const int MaxParameters = 50;

    private static readonly JobSpecObjectRule[] SpecRules =
    {
        new()
        {
            Path = string.Empty,
            AllowedKeys = new[] { "select", "parameters" }
        },
        new()
        {
            Path = "select",
            AllowedKeys = new[] { "familyIds", "familyUniqueIds", "familyNames", "nameContains", "nameStartsWith", "categoryIds", "categoryNames", "categories", "limit", "placedOnly", "unplacedOnly" }
        },
        new()
        {
            Path = "parameters[]",
            // createDefinition is deliberately absent: a job must not create
            // definitions in the customer's external ФОП file — the single tool
            // does that exactly once (validator note N3).
            AllowedKeys = new[]
            {
                "name", "storageType", "group", "isInstance", "isShared",
                "matchInstanceSource", "guid", "initialValue", "unit", "formula"
            }
        }
    };

    public override string Name => "add_family_parameter";

    public override JobActionScope Scope => JobActionScope.FamilyDefinition;

    public override int MaxUnits => 200;

    public override JobExpansion Expand(JobActionContext context, string specJson)
    {
        var keyError = JobSpecKeyValidator.Validate(specJson, SpecRules);
        if (keyError is not null)
        {
            return ExpansionFail(JobErrorCodes.InvalidSpec, keyError);
        }

        var spec = Parse<AddFamilyParametersSpec>(specJson);
        if (spec is null || spec.Select is null
            || spec.Parameters is null || spec.Parameters.Count == 0)
        {
            return ExpansionFail(
                JobErrorCodes.InvalidSpec,
                "add_family_parameter requires {select:{familyIds|familyUniqueIds|familyNames|" +
                "nameContains|categoryIds|categoryNames|categories, limit?}, parameters:[{name, storageType, group?, " +
                "isInstance?/matchInstanceSource?, isShared?, guid?, initialValue?, " +
                "unit?, formula?}]} — a job must not create definitions in the customer's ФОП; " +
                "add_family_parameter(createDefinition=true) does that exactly once");
        }

        var parameters = spec.Parameters!;
        if (parameters.Count > MaxParameters)
        {
            return ExpansionFail(
                JobErrorCodes.InvalidSpec,
                "Too many parameters: " + parameters.Count + " (maximum " + MaxParameters +
                "). [Action: split the parameters into several jobs]");
        }

        var parameterError = ValidateParameters(parameters);
        if (parameterError is not null)
        {
            return ExpansionFail(JobErrorCodes.InvalidSpec, parameterError);
        }

        // Live v18 formula pre-gate at EXPANSION (before any family opens —
        // the weak-model run burned ~11 minutes of preview+apply on 34 units
        // Revit would refuse anyway): material/yesno/integer parameters take
        // no formulas (Autodesk: "Revit does not allow formulas in parameters
        // assigned to the Material data type").
        foreach (var request in parameters)
        {
            if (string.IsNullOrWhiteSpace(request.Formula))
                continue;

            if (AgentFamilySpecs.TryResolveSpec(
                    request.StorageType, out var specId, out _, out _)
                && specId is not null
                && AgentFamilySpecs.SpecNameOf(specId) is "material" or "yesno" or "integer")
            {
                return ExpansionFail(
                    JobErrorCodes.InvalidSpec,
                    "parameter '" + request.Name + "': the spec '" +
                    AgentFamilySpecs.SpecNameOf(specId) + "' takes no formulas. " +
                    "[Action: drop the formula and transfer values instead]");
            }
        }

        // Wave 10: a reference to a name with operator characters (hyphen,
        // plus, slash…) is NOT a rejection — Autodesk documents [name] as
        // THE escape ("Parameter Name Limitations"), so references to the
        // spec's own bracket-requiring names are wrapped here (family-side
        // names are wrapped in BuildPlan). The mutation must happen before
        // the units freeze their ArgsJson so preview and apply agree.
        var specBracketNames = parameters
            .Select(parameter => parameter.Name?.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name)
                           && AgentFormulaRepointer.RequiresFormulaBrackets(name!))
            .Select(name => name!)
            .ToList();
        var formulaWraps = new List<string>();
        foreach (var request in parameters)
        {
            if (string.IsNullOrWhiteSpace(request.Formula))
                continue;

            request.Formula = AgentFormulaRepointer.WrapBracketedReferences(
                request.Formula!, specBracketNames, out var wrapped);
            if (wrapped.Count > 0)
            {
                formulaWraps.Add(
                    "parameter '" + request.Name + "': formula reference(s) " +
                    string.Join(", ", wrapped) +
                    " auto-wrapped in square brackets (operator characters in a name parse as " +
                    "arithmetic unless bracketed).");
            }
        }

        var select = spec.Select!;
        var selection = FamilyJobSelectors.Resolve(
            context.Document,
            select.FamilyIds,
            select.FamilyUniqueIds,
            select.FamilyNames,
            select.NameContains,
            select.CategoryIds,
            FamilyJobSelectors.MergeCategoryNameAliases(
                select.CategoryNames, select.Categories),
            select.Limit,
            select.PlacedOnly,
            select.NameStartsWith,
            select.UnplacedOnly);
        if (!selection.Success)
        {
            return ExpansionFail(selection.ErrorCode!, selection.ErrorDetail!);
        }

        return new JobExpansion
        {
            Units = selection.Families.Select(family => new JobUnit
            {
                Seq = 0,
                UnitKey = family.UniqueId,
                Label = family.Name,
                ArgsJson = Json(new AddFamilyUnitArgs
                {
                    FamilyId = family.Id.GetValue(),
                    FamilyUniqueId = family.UniqueId,
                    FamilyName = family.Name,
                    Parameters = parameters
                })
            }).ToList(),
            Warnings = selection.Warnings.Concat(formulaWraps).ToList()
        };
    }

    private static string? ValidateParameters(IReadOnlyList<AddFamilyParameterRequest> parameters)
    {
        for (var index = 0; index < parameters.Count; index++)
        {
            var parameter = parameters[index];
            var label = "parameter " + (index + 1) + ": ";
            if (string.IsNullOrWhiteSpace(parameter.Name))
            {
                return label + "name is required.";
            }

            if (string.IsNullOrWhiteSpace(parameter.StorageType))
            {
                return label + "storageType is required (length | number | text | ...).";
            }

            if (!AgentFamilySpecs.TryResolveSpec(
                    parameter.StorageType,
                    out _,
                    out _,
                    out var specMessage))
            {
                return label + (specMessage ?? "Unknown storageType.");
            }
        }

        return null;
    }

    private static JobUnitApply ApplyFail(string code, string detail) => new()
    {
        Success = false,
        ErrorCode = code,
        ErrorDetail = detail
    };

    /// <summary>Находит параметр семейства по имени без учёта регистра.</summary>
    private static FamilyParameter? FindByName(
        Autodesk.Revit.DB.FamilyManager manager,
        string name)
    {
        foreach (var parameter in manager.GetParameters())
        {
            if (string.Equals(parameter.Definition.Name, name, StringComparison.OrdinalIgnoreCase))
                return parameter;
        }

        return null;
    }

    /// <summary>Находит семейство в проекте по ключу юнита, пост-load UniqueId или имени.</summary>
    private static bool TryResolveFamily(
        Document document,
        string unitKey,
        string? undoJson,
        out RevitFamily? family)
    {
        var plan = Parse<AddFamilyUndoPlan>(undoJson);
        return FamilyJobSelectors.TryResolveFamily(
            document,
            unitKey,
            plan?.NewFamilyUniqueId,
            plan?.FamilyName,
            out family);
    }

    /// <summary>
    /// Формирует список спецификаций добавляемых параметров для снимка существующих проектных значений.
    /// </summary>
    private static List<FamilyProjectValuePreserver.PreservedParamSpec> BuildPreservedParamSpecs(
        Document projectDoc,
        AddFamilyPlan plan)
    {
        var specs = new List<FamilyProjectValuePreserver.PreservedParamSpec>();
        foreach (var entry in plan.Entries)
        {
            if (!string.Equals(entry.Action, "add", StringComparison.Ordinal))
                continue;

            Guid? sharedGuid = null;
            if (entry.IsShared)
            {
                var def = FamilyProjectValuePreserver.FindSharedDefinition(projectDoc, entry.Name);
                if (def is not null && def.GUID != Guid.Empty)
                    sharedGuid = def.GUID;
            }

            specs.Add(new FamilyProjectValuePreserver.PreservedParamSpec
            {
                Name = entry.Name,
                SharedGuid = sharedGuid,
                IsInstance = entry.IsInstance,
                OverwritesWithFormulaOrMap = !string.IsNullOrEmpty(entry.Formula)
            });
        }

        return specs;
    }
}
