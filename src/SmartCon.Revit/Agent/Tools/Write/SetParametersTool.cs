using System.Text.Json;
using Autodesk.Revit.DB;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Agent;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.Revit.Agent.Classification;
using SmartCon.Revit.Agent.Query;

namespace SmartCon.Revit.Agent.Tools.Write;

public sealed class SetParametersTool : AgentWriteToolBase
{
    private const int MaxItems = 500;

    public SetParametersTool(
        IRevitContext revitContext,
        ITransactionService transactions,
        IAgentChangeSetStore changeSets)
        : base(revitContext, transactions, changeSets)
    {
    }

    public override AgentToolDefinition Definition { get; } = new()
    {
        Name = "set_parameters",
        Description =
            "Writes parameter values. items: [{elementId, parameter?, guid?, value, scope?, unit?}]. " +
            "parameter is a name, a BuiltInParameter id (ALL_MODEL_INSTANCE_COMMENTS) or a shared " +
            "parameter GUID. scope: \"instance\" (default) or \"type\" (changes every instance of " +
            "the type). Numeric values REQUIRE unit: \"mm\" (or \"m\", \"ft\", \"m2\", \"m3\"), " +
            "or \"raw\" for internal Revit units. Read-only and formula parameters are refused. " +
            "An element that cannot carry the parameter at all (tags, view types and styles " +
            "for the Assembly Code) is refused with parameter_not_supported - not a value " +
            "problem, nothing can be written there. " +
            "A classification code (Assembly Code) is refused unless it is present in the " +
            "classification table loaded in the document; with no table loaded any code is " +
            "refused. Pass allowUnverifiedClassification=true only when the user dictated the " +
            "code explicitly. Read the table with list_classification_entries. " +
            "dryRun defaults to true.",
        Risk = AgentToolRisk.Write,
        SupportsDryRun = true,
        InputSchemaJson = @"{""type"":""object"",""properties"":{""items"":{""type"":""array"",""minItems"":1,""maxItems"":500,""items"":{""type"":""object"",""properties"":{""elementId"":{""type"":""integer""},""parameter"":{""type"":""string""},""guid"":{""type"":""string""},""value"":{""type"":""string""},""scope"":{""type"":""string"",""enum"":[""instance"",""type""]},""unit"":{""type"":""string""}},""required"":[""elementId"",""value""],""additionalProperties"":false}},""dryRun"":{""type"":""boolean"",""default"":true},""atomic"":{""type"":""boolean"",""default"":false},""allowUnverifiedClassification"":{""type"":""boolean"",""default"":false,""description"":""A classification code (Assembly Code) is refused unless it is present in the classification table loaded in the document; with no table loaded any code is refused. Pass true only when the user dictated the code explicitly.""}},""required"":[""items""],""additionalProperties"":false}"
    };

    protected override IEnumerable<ElementId> CollectWriteTargets(
        Document document,
        JsonElement args)
    {
        var request = AgentJson.Deserialize<SetParametersRequest>(args);
        var items = request?.Items;
        if (items is null)
            yield break;

        foreach (var item in items)
        {
            var element = document.GetElement(ElementIdCompat.Create(item.ElementId));
            if (element is null)
                continue;

            // scope=type writes the type element, which is not among the ids in the
            // arguments: it needs the same ownership check as the instance does.
            var resolution = AgentParameterWriteHelper.Resolve(
                document, element, item.Parameter, item.Guid, item.Scope);
            if (resolution.Ok
                && resolution.IsTypeScope
                && resolution.Parameter?.Element is { } typeElement)
            {
                yield return typeElement.Id;
            }
        }
    }

    protected override void Apply(
        Document doc,
        JsonElement args,
        WriteOutcome outcome,
        bool dryRun,
        CancellationToken ct)
    {
        var request = AgentJson.Deserialize<SetParametersRequest>(args);
        var items = request?.Items;
        if (items is null || items.Count == 0)
        {
            outcome.Success = false;
            outcome.ErrorCode = "no_items";
            outcome.Message = "The items array is empty; pass at least one parameter write.";
            return;
        }

        if (items.Count > MaxItems)
        {
            outcome.Success = false;
            outcome.ErrorCode = "limit_exceeded";
            outcome.Message = "At most " + MaxItems + " parameter writes per call are allowed.";
            return;
        }

        var atomic = AgentJson.GetBool(args, "atomic", false);
        var allowUnverified = AgentJson.GetBool(args, "allowUnverifiedClassification", false);
        outcome.Description = "Set " + items.Count + " parameter value(s)";
        var typeIds = new HashSet<long>();
        var unverifiedCodes = new HashSet<string>(StringComparer.Ordinal);
        var readBackExpected = 0;
        var readBackVerified = 0;
        var readBackMismatched = 0;

        // Read once per call, and only when an item targets the Assembly Code.
        AgentClassificationTable? classificationTable = null;

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();

            var report = new WriteItemReport { Id = item.ElementId, Name = item.Parameter };
            var element = doc.GetElement(ElementIdCompat.Create(item.ElementId));
            if (element is null)
            {
                ApplyViewTemplateTool.Fail(outcome, report, "element_not_found",
                    "Element " + item.ElementId + " does not exist in the active document.");
                if (ApplyViewTemplateTool.Abort(outcome, atomic)) return;
                continue;
            }

            var resolution = AgentParameterWriteHelper.Resolve(
                doc, element, item.Parameter, item.Guid, item.Scope);
            if (!resolution.Ok)
            {
                ApplyViewTemplateTool.Fail(outcome, report, resolution.ErrorCode!, resolution.Reason);
                if (ApplyViewTemplateTool.Abort(outcome, atomic)) return;
                continue;
            }

            var parameter = resolution.Parameter!;
            var scopeKey = resolution.IsTypeScope ? "type:" : "instance:";
            var parameterName = parameter.Definition?.Name ?? item.Parameter ?? item.Guid ?? "?";
            report.Name = scopeKey + parameterName;

            // A workshared model refuses a write to an element owned by another user
            // by rolling back the whole transaction. Skip that item and keep the rest.
            var ownershipTarget = resolution.IsTypeScope && parameter.Element is not null
                ? parameter.Element
                : element;
            if (WorksharingScope.TryGetBlock(ownershipTarget.Id, out var block))
            {
                Skip(outcome, report, block);
                continue;
            }

            AgentClassificationGuard.Verdict? classification = null;
            if (AgentClassificationGuard.IsAssemblyCode(parameter))
            {
                classificationTable ??= AgentClassificationReader.Read(doc);
                classification = AgentClassificationGuard.Check(
                    classificationTable, item.Value, allowUnverified);
                if (!classification.Ok)
                {
                    ApplyViewTemplateTool.Fail(
                        outcome, report, classification.ErrorCode!, classification.Reason);
                    if (ApplyViewTemplateTool.Abort(outcome, atomic)) return;
                    continue;
                }
            }

            var before = AgentParameterWriteHelper.Describe(parameter);
            var rawBefore = AgentParameterWriteHelper.RawValue(parameter);

            if (!AgentParameterWriteHelper.TrySet(
                    parameter, item.Value, item.Unit, out var errorCode, out var reason))
            {
                ApplyViewTemplateTool.Fail(outcome, report, errorCode, reason);
                if (ApplyViewTemplateTool.Abort(outcome, atomic)) return;
                continue;
            }

            var after = AgentParameterWriteHelper.Describe(parameter);
            var rawAfter = AgentParameterWriteHelper.RawValue(parameter);
            report.OldValue = before;
            report.NewValue = after;
            report.Detail = (resolution.IsTypeScope ? "type" : "instance") + " parameter";

            if (string.Equals(rawBefore, rawAfter, StringComparison.Ordinal))
            {
                if (!MatchesRequestedValue(parameter, rawAfter, item.Value, item.Unit))
                {
                    // Revit вернул true из Parameter.Set, но значение не изменилось (например, элемент в Group
                    // или вложенное общее семейство) — честно сообщаем об игнорировании записи вместо ложного no-op.
                    ApplyViewTemplateTool.Fail(
                        outcome,
                        report,
                        "write_ignored",
                        BuildWriteIgnoredReason(doc, ownershipTarget, parameter, item.Value, after));
                    if (ApplyViewTemplateTool.Abort(outcome, atomic)) return;
                    continue;
                }

                report.Reason = "The parameter already has this value (no-op).";
                if (classification is { Unverified: true })
                    report.Reason += " " + UnverifiedNote(classification);

                outcome.Batch.Skipped.Add(report);
                continue;
            }

            if (classification is { Unverified: true })
            {
                var code = (item.Value ?? string.Empty).Trim();
                report.Reason = "Written unverified (" + classification.ErrorCode + ").";
                if (unverifiedCodes.Add(classification.ErrorCode + "|" + code))
                {
                    outcome.Warnings.Add("Classification code '" + code + "' was written unverified (" +
                                         classification.ErrorCode + "): no row of a loaded " +
                                         "classification table backs it — confirm the code with the user.");
                }
            }
            else if (classification?.Entry is { } classificationEntry)
            {
                report.Detail += "; " + classificationEntry.Breadcrumb;
            }

            outcome.Batch.Changed.Add(report);
            outcome.AffectedCount++;

            // The value read back right after the write must be the one asked
            // for. Only text compares without the unit conversion (a
            // classification code is always text); the rest is checked for
            // having changed at all.
            readBackExpected++;
            var holds = parameter.StorageType == StorageType.String
                ? string.Equals(rawAfter, item.Value ?? string.Empty, StringComparison.Ordinal)
                : !string.Equals(rawBefore, rawAfter, StringComparison.Ordinal);
            if (holds)
                readBackVerified++;
            else
                readBackMismatched++;

            if (resolution.IsTypeScope && parameter.Element is not null)
                typeIds.Add(parameter.Element.Id.GetValue());

            // A type-scope write belongs to the type element; storing the instance id would
            // break undo when the instance is deleted or retyped.
            var owner = resolution.IsTypeScope && parameter.Element is not null
                ? parameter.Element
                : element;

            // Revit fills the Assembly Description from the table row of the code and
            // empties it for a code the table does not know; the parameter is read-only,
            // so there is nothing to record for undo_last — it follows the restored code.
            var description = parameter.Element?.get_Parameter(
                AgentParameterResolver.AssemblyDescriptionBuiltIn);
            if (classification is not null && description is { HasValue: true })
            {
                var descriptionText = description.AsString();
                if (!string.IsNullOrEmpty(descriptionText))
                    report.Detail += "; description: " + descriptionText;
            }

            outcome.Items.Add(new ChangeItem
            {
                UniqueId = owner.UniqueId,
                ElementId = owner.Id.GetValue(),
                ParameterName = scopeKey + parameterName,
                OldValue = rawBefore,
                NewValue = rawAfter,
                Status = ChangeStatus.Applied
            });
        }

        if (readBackExpected > 0)
        {
            // execute_plan sums this block as the tool-level read-back.
            outcome.Data["readBack"] = new
            {
                expected = readBackExpected,
                verified = readBackVerified,
                mismatched = readBackMismatched,
                notVerifiable = 0
            };
        }

        if (typeIds.Count > 0)
            DescribeBlastRadius(doc, typeIds, outcome);
    }

    private static string UnverifiedNote(AgentClassificationGuard.Verdict verdict) =>
        "The value is not backed by the classification table loaded in this document (" +
        verdict.ErrorCode + ").";

    private static void DescribeBlastRadius(
        Document doc,
        HashSet<long> typeIds,
        WriteOutcome outcome)
    {
        var affected = 0;
        var samples = new List<long>();
        foreach (var element in new FilteredElementCollector(doc).WhereElementIsNotElementType())
        {
            var typeId = element.GetTypeId();
            if (typeId == ElementId.InvalidElementId)
                continue;

            if (!typeIds.Contains(typeId.GetValue()))
                continue;

            affected++;
            if (samples.Count < 10)
                samples.Add(element.Id.GetValue());
        }

        outcome.Data["blastRadius"] = new
        {
            affectedTypes = typeIds.Count,
            affectedInstances = affected,
            sampleInstanceIds = samples,
            countCapped = false,
            undoReturnsAllInstances = true,
            familyReload = false,
            note = "Direct instances only; parts, assemblies and linked models are not counted."
        };
        outcome.Warnings.Add(
            "Type-scope write: " + affected + " instance(s) of " + typeIds.Count +
            " type(s) change; undo_last reverts all of them.");
    }

    /// <summary>
    /// Проверяет, совпадает ли фактическое значение <paramref name="rawActual"/> после <c>Parameter.Set</c>
    /// с запрошенным значением <paramref name="requestedValue"/> (защита от ложного no-op, когда Revit
    /// вернул <c>true</c>, но молча проигнорировал запись).
    /// </summary>
    internal static bool MatchesRequestedValue(
        Parameter parameter,
        string rawActual,
        string? requestedValue,
        string? unit)
    {
        var text = requestedValue ?? string.Empty;
        switch (parameter.StorageType)
        {
            case StorageType.String:
                return string.Equals(rawActual, text, StringComparison.Ordinal);

            case StorageType.Integer:
                if (bool.TryParse(text, out var flag))
                    return string.Equals(rawActual, flag ? "1" : "0", StringComparison.Ordinal);
                return int.TryParse(text, System.Globalization.NumberStyles.Integer,
                           System.Globalization.CultureInfo.InvariantCulture, out var intVal)
                       && string.Equals(rawActual, intVal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                           StringComparison.Ordinal);

            case StorageType.ElementId:
                if (string.IsNullOrWhiteSpace(text)
                    || string.Equals(text, "none", StringComparison.OrdinalIgnoreCase))
                    return string.Equals(rawActual, "-1", StringComparison.Ordinal);
                return long.TryParse(text, System.Globalization.NumberStyles.Integer,
                           System.Globalization.CultureInfo.InvariantCulture, out var idVal)
                       && string.Equals(rawActual, idVal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                           StringComparison.Ordinal);

            case StorageType.Double:
                if (!double.TryParse(rawActual, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var actualNumber))
                    return false;
                if (!AgentUnitParser.TryParseFiniteDouble(text, out var reqNumber))
                    return false;
                var expected = reqNumber;
                if (!string.IsNullOrWhiteSpace(unit) && !AgentUnitParser.IsRawOrInternal(unit)
                    && AgentUnitParser.TryGetUnit(unit, out var unitType) && unitType is not null)
                {
                    expected = UnitUtils.ConvertToInternalUnits(reqNumber, unitType);
                }
                return Math.Abs(actualNumber - expected) <= Math.Max(1e-12, Math.Abs(expected) * 1e-9);

            default:
                return true;
        }
    }

    /// <summary>
    /// Формирует понятное объяснение, почему Revit молча проигнорировал запись параметра
    /// (членство элемента в группе модели Revit или вложенное общее семейство).
    /// </summary>
    internal static string BuildWriteIgnoredReason(
        Document doc,
        Element? element,
        Parameter parameter,
        string? requestedValue,
        string actualDescription)
    {
        var paramName = parameter.Definition?.Name ?? "?";
        var cause = string.Empty;

        if (element is not null && element.GroupId != ElementId.InvalidElementId)
        {
            var groupName = doc.GetElement(element.GroupId)?.Name;
            cause = " Element belongs to Revit Model Group" +
                    (string.IsNullOrWhiteSpace(groupName) ? string.Empty : " '" + groupName + "'") +
                    " (in a group, instance parameters without 'Values can vary by group instance' ignore direct writes).";
        }
        else if (element is FamilyInstance fi && fi.SuperComponent is { } host)
        {
            cause = " Element is a nested shared family inside '" + host.Name +
                    "' (nested instance parameters are controlled by the host family).";
        }

        return "Revit accepted Parameter.Set for '" + paramName + "' without throwing, but the value stayed '" +
               actualDescription + "' instead of '" + (requestedValue ?? string.Empty) + "'." + cause +
               " [Action: check Revit group membership / 'Values can vary by group instance' or edit the parameter on the host/family]";
    }

    private sealed class SetParametersRequest
    {
        public List<ParameterWriteItem>? Items { get; set; }
    }
}
