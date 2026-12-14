using System.Text.Json;
using Autodesk.Revit.DB;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.Revit.Agent.Tools.Families;

namespace SmartCon.Revit.Agent.Tools.Write;

public sealed partial class RemapParameterValuesTool : AgentWriteToolBase
{
    private const int DefaultLimit = 500;
    private const int MaxLimit = 2000;
    private const int MaxMappings = 20;
    private const int MaxOffset = 1_000_000;
    private const int CompactThreshold = 20;
    private const int CompactChangedSample = 10;
    private const int CompactFailedSample = 20;
    private const int CompactSkippedSample = 3;

    public RemapParameterValuesTool(
        IRevitContext revitContext,
        ITransactionService transactions,
        IAgentChangeSetStore changeSets)
        : base(revitContext, transactions, changeSets)
    {
    }

    public override AgentToolDefinition Definition { get; } = new()
    {
        Name = "remap_parameter_values",
        Description =
            "Copies values from a source parameter into a target parameter (typical shared " +
            "parameter migration: old ФОП parameter → new one). mapping: [{source:{name|guid," +
            "scope}, target:{name|guid,scope}, scope}], at most 20 pairs. filter: {categories, " +
            "levelIds, typeIds, familyIds, familyNames, elementIds, limit} selects the elements; " +
            "when all mapping pairs use scope='type', unique ElementTypes are processed directly " +
            "(including type IDs in elementIds) instead of iterating every instance. For large " +
            "category/project sweeps (>500 elements), prefer start_job(action:'remap_parameter_values') " +
            "to copy everything in one background job without manual paging. Large pages (>20 " +
            "elements) return a compact summary (changedCount/skippedCount/failedCount + small " +
            "sample) unless includeDetails=true. dryRun defaults to true.",
        Risk = AgentToolRisk.Write,
        SupportsDryRun = true,
        InputSchemaJson = @"{""type"":""object"",""properties"":{""mapping"":{""type"":""array"",""minItems"":1,""maxItems"":20,""items"":{""type"":""object"",""properties"":{""source"":{""type"":""object"",""properties"":{""name"":{""type"":""string""},""guid"":{""type"":""string""},""scope"":{""type"":""string""}},""additionalProperties"":false},""target"":{""type"":""object"",""properties"":{""name"":{""type"":""string""},""guid"":{""type"":""string""},""scope"":{""type"":""string""}},""additionalProperties"":false},""scope"":{""type"":""string"",""description"":""Optional shorthand scope (instance|type) applied to both source and target when omitted inside them""}},""required"":[""target""],""additionalProperties"":false}},""filter"":{""type"":""object"",""properties"":{""categories"":{""type"":""array"",""items"":{""type"":""string""}},""levelIds"":{""type"":""array"",""items"":{""type"":""integer""}},""typeIds"":{""type"":""array"",""items"":{""type"":""integer""}},""elementIds"":{""type"":""array"",""items"":{""type"":""integer""},""description"":""Exact element ids (or ElementType ids when all pairs use scope=type) to process""},""familyIds"":{""type"":""array"",""items"":{""type"":""integer""},""maxItems"":50,""description"":""Placed instances of these loadable families; combine with familyNames""},""familyNames"":{""type"":""array"",""items"":{""type"":""string""},""maxItems"":50,""description"":""Placed instances of these loadable families by NAME (the stable key — familyId changes on every reload); every name must resolve""},""limit"":{""type"":""integer"",""default"":500,""maximum"":2000}},""additionalProperties"":false},""offset"":{""type"":""integer"",""default"":0,""description"":""Skip the first N matching elements (paging with limit; for >500 elements prefer start_job action='remap_parameter_values')""},""includeDetails"":{""type"":""boolean"",""default"":false,""description"":""When true, return full per-element changed/skipped arrays and passingElementIds even on large pages (>20 elements)""},""dryRun"":{""type"":""boolean"",""default"":true},""atomic"":{""type"":""boolean"",""default"":false}},""required"":[""mapping""],""additionalProperties"":false}"
    };

    protected override void Apply(
        Document doc,
        JsonElement args,
        WriteOutcome outcome,
        bool dryRun,
        CancellationToken ct)
    {
        var request = AgentJson.Deserialize<RemapRequest>(args);
        var mapping = request?.Mapping;
        if (mapping is null || mapping.Count == 0)
        {
            outcome.Success = false;
            outcome.ErrorCode = "no_items";
            outcome.Message = "mapping is empty; pass at least one {source,target} pair.";
            return;
        }

        if (mapping.Count > MaxMappings)
        {
            outcome.Success = false;
            outcome.ErrorCode = "limit_exceeded";
            outcome.Message = "At most " + MaxMappings + " mapping pairs per call are allowed.";
            return;
        }

        var filter = request!.Filter ?? new RemapFilter();
        var limit = Math.Max(1, Math.Min(filter.Limit ?? DefaultLimit, MaxLimit));
        // Clamped: a caller-provided huge offset must not preallocate the
        // element list into gigabytes (validator note: LLM can send 10^9).
        var offset = Math.Max(0, Math.Min(AgentJson.GetInt(args, "offset", 0), MaxOffset));
        var atomic = AgentJson.GetBool(args, "atomic", false);
        var includeDetails = AgentJson.GetBool(args, "includeDetails", false);

        if (!TryResolveCategories(doc, filter.Categories, out var categories, out var categoryError,
                out var categoryReason))
        {
            outcome.Success = false;
            outcome.ErrorCode = categoryError;
            outcome.Message = categoryReason;
            return;
        }
        if (!TryResolveFamilyFilter(doc, filter, out var familyFilter, out var familyError,
                out var familyReason))
        {
            outcome.Success = false;
            outcome.ErrorCode = familyError;
            outcome.Message = familyReason;
            return;
        }

        // Если все пары работают в scope=type, обходим уникальные ElementType напрямую вместо тысяч экземпляров.
        var allTypeScope = IsAllTypeScope(mapping);
        var elements = CollectTargets(
            doc, filter, categories, familyFilter, allTypeScope, offset, limit, ct, out var hasMore);

        outcome.Description = "Remapped parameter values on " + elements.Count +
                              (allTypeScope ? " unique type(s)" : " element(s)") +
                              " (offset " + offset + ", limit " + limit + ")";
        outcome.Data["offset"] = offset;
        if (allTypeScope)
            outcome.Data["typeScopeDeduplicated"] = true;
        if (hasMore)
        {
            outcome.Data["hasMore"] = true;
            outcome.Data["nextOffset"] = offset + elements.Count;
            outcome.Warnings.Add(
                "More matching elements remain past this page — repeat with offset " +
                (offset + elements.Count) + " or use start_job(action:\"remap_parameter_values\") " +
                "to copy all elements in one background job.");
        }

        var failedElements = 0;
        var resolutionFailedElements = 0;
        // Агрегируем ошибки разрешения пар вместо спама per-element строк в outcome.Warnings (иначе warnings > 40 КБ стирают hasMore/nextOffset).
        var unresolvedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var setWarnings = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var element in elements)
        {
            ct.ThrowIfCancellationRequested();

            var familyName = (element as FamilyInstance)?.Symbol?.FamilyName;
            var report = new WriteItemReport
            {
                Id = element.Id.GetValue(),
                Name = string.IsNullOrEmpty(familyName)
                    ? element.Category?.Name
                    : element.Category?.Name + " (" + familyName + ")"
            };

            var anyApplied = false;
            var anyResolved = false;
            string? resolutionFailure = null;
            string? resolutionDetail = null;
            foreach (var pair in mapping)
            {
                var change = ApplyPair(
                    doc, element, pair, unresolvedCounts, setWarnings,
                    out var parameterName, out var owner, out var pairResolved,
                    out var pairFailure, out var pairDetail);
                anyResolved |= pairResolved;
                if (resolutionFailure is null && pairFailure is not null)
                {
                    resolutionFailure = pairFailure;
                    resolutionDetail = pairDetail;
                }

                if (change is null)
                    continue;

                anyApplied = true;
                report.Detail = (report.Detail is null ? string.Empty : report.Detail + "; ") +
                                parameterName;
                report.OldValue = (report.OldValue is null ? string.Empty : report.OldValue + " | ") +
                                  change.Value.OldValue;
                report.NewValue = (report.NewValue is null ? string.Empty : report.NewValue + " | ") +
                                  change.Value.NewValue;
                outcome.AffectedCount++;

                outcome.Items.Add(new ChangeItem
                {
                    UniqueId = owner.UniqueId,
                    ElementId = owner.Id.GetValue(),
                    ParameterName = parameterName,
                    OldValue = change.Value.OldValue,
                    NewValue = change.Value.NewValue,
                    Status = ChangeStatus.Applied
                });
            }

            if (anyApplied)
            {
                outcome.Batch.Changed.Add(report);
            }
            else if (!anyResolved && resolutionFailure is not null)
            {
                // Относим элемент в Failed только если НИ ОДНА пара не разрешилась на этом элементе;
                // если другая пара валидно разрешилась (пустая/совпадает), элемент идёт в Skipped.
                failedElements++;
                resolutionFailedElements++;
                report.ErrorCode = resolutionFailure;
                report.Reason = resolutionDetail ?? "No mapping pair could be applied: the source or target parameter did not resolve for this element.";
                outcome.Batch.Failed.Add(report);
            }
            else
            {
                report.Reason = "No mapping pair needed an update on this element (source empty or already matches).";
                outcome.Batch.Skipped.Add(report);
            }
        }

        // Публикуем сжатую агрегированную сводку неразрешённых пар (макс. 10 строк в warnings + полный список в data).
        if (unresolvedCounts.Count > 0)
        {
            var topUnresolved = unresolvedCounts
                .OrderByDescending(pair => pair.Value)
                .Take(10)
                .ToList();
            outcome.Data["unresolvedPairs"] = topUnresolved
                .Select(pair => new { detail = pair.Key, count = pair.Value })
                .ToList();
            foreach (var entry in topUnresolved)
            {
                outcome.Warnings.Add(entry.Key + " (" + entry.Value + " element(s)).");
            }
        }

        foreach (var entry in setWarnings.OrderByDescending(pair => pair.Value).Take(10))
        {
            outcome.Warnings.Add(entry.Key + " (" + entry.Value + " element(s)).");
        }

        // Live v18 (final weak-model report): type-scoped families make EVERY
        // pair "not resolve" on their instances (the parameter lives on the
        // type, not the element) — that is the EXPECTED case, not a failure.
        // When at least one element in this call applied something, the
        // mappings themselves are fine: reclassify per-element non-resolutions
        // as skips and publish the passing ids so a retry can target the rest.
        if (resolutionFailedElements > 0 && outcome.AffectedCount > 0)
        {
            var reclassified = new List<WriteItemReport>();
            foreach (var report in outcome.Batch.Failed)
            {
                report.ErrorCode = null;
                report.Reason = "Type-scoped or absent source/target parameters on this element.";
                outcome.Batch.Skipped.Add(report);
                reclassified.Add(report);
            }

            foreach (var report in reclassified)
                outcome.Batch.Failed.Remove(report);

            resolutionFailedElements = 0;
            failedElements -= reclassified.Count;
            outcome.Warnings.Add(
                reclassified.Count + " element(s) skipped: their source/target parameters did not " +
                "resolve at this scope (type-scoped values live in the family).");
        }

        var changedTotal = outcome.Batch.Changed.Count;
        var skippedTotal = outcome.Batch.Skipped.Count;
        var failedTotal = outcome.Batch.Failed.Count;
        outcome.Data["changedCount"] = changedTotal;
        outcome.Data["skippedCount"] = skippedTotal;
        outcome.Data["failedCount"] = failedTotal;
        outcome.Data["scannedCount"] = elements.Count;

        // На больших страницах (>20 элементов) возвращаем компактный отчёт (~1-2 КБ вместо 39 КБ),
        // чтобы массовый перенос не забивал контекст LLM сотнями строк changed/skipped/passingElementIds.
        var compactMode = !includeDetails && elements.Count > CompactThreshold;
        if (compactMode)
        {
            outcome.Data["compact"] = true;
            if (changedTotal > CompactChangedSample)
                outcome.Batch.Changed.RemoveRange(CompactChangedSample, changedTotal - CompactChangedSample);
            if (skippedTotal > 0)
            {
                outcome.Data["skippedSample"] = outcome.Batch.Skipped.Take(CompactSkippedSample).ToList();
                outcome.Batch.Skipped.Clear();
            }

            if (failedTotal > CompactFailedSample)
                outcome.Batch.Failed.RemoveRange(CompactFailedSample, failedTotal - CompactFailedSample);
        }
        else if (outcome.Items.Count > 0)
        {
            outcome.Data["passingElementIds"] = outcome.Items
                .Select(item => item.ElementId)
                .Distinct()
                .ToList();
        }

        if (atomic && failedElements > 0)
        {
            outcome.Aborted = true;
            outcome.Success = false;
            outcome.ErrorCode = "atomic_aborted";
            outcome.Message = failedElements + " element(s) could not be remapped and " +
                              "atomic=true, so the whole operation was rolled back. " +
                              "Nothing was changed.";
            return;
        }

        // Проваливаем страницу целиком только если НИ ОДИН элемент на странице не применился и не разрешился (skippedTotal == 0).
        if (resolutionFailedElements > 0 && outcome.AffectedCount == 0 && skippedTotal == 0)
        {
            outcome.Success = false;
            outcome.ErrorCode ??= "parameter_not_found";
            outcome.Message =
                "None of the " + elements.Count + " element(s) on this page could be remapped " +
                "(" + resolutionFailedElements + " failed, 0 skipped): " +
                "the source or target parameter did not resolve (see unresolvedPairs / failed[]). " +
                "[Action: check the parameter name and scope; a type parameter needs scope=type]";
            return;
        }

        // Формируем явную сводку по полным счётчикам (не по обрезанному sample-массиву).
        if (compactMode)
        {
            var unitWord = allTypeScope ? "type(s)" : "element(s)";
            outcome.Message = dryRun
                ? "Dry run (compact): " + changedTotal + " " + unitWord + " to change (" + outcome.AffectedCount +
                  " value(s)), " + skippedTotal + " skipped, " + failedTotal + " failed. Nothing was modified."
                : "Applied (compact): " + changedTotal + " " + unitWord + " changed (" + outcome.AffectedCount +
                  " value(s)), " + skippedTotal + " skipped, " + failedTotal + " failed.";
        }
    }

    /// <summary>
    /// Применяет одну пару source→target на элементе, фиксируя в агрегированных счётчиках причины отсутствия/конвертации без спама per-element warnings.
    /// </summary>
    private static (string OldValue, string NewValue)? ApplyPair(
        Document doc,
        Element element,
        RemapMapping pair,
        Dictionary<string, int> unresolvedCounts,
        Dictionary<string, int> setWarnings,
        out string parameterName,
        out Element owner,
        out bool pairResolved,
        out string? resolutionFailure,
        out string? resolutionDetail)
    {
        parameterName = string.Empty;
        owner = element;
        pairResolved = false;
        resolutionFailure = null;
        resolutionDetail = null;

        if (pair.Target is null)
            return null;

        var targetScope = pair.Target.Scope ?? pair.Scope;
        var targetLabel = pair.Target.Name ?? pair.Target.Guid ?? "?";
        var targetResolution = AgentParameterWriteHelper.Resolve(
            doc, element, pair.Target.Name, pair.Target.Guid, targetScope);
        if (!targetResolution.Ok)
        {
            resolutionFailure = targetResolution.ErrorCode ?? "parameter_not_found";
            resolutionDetail = "target '" + targetLabel + "': " + targetResolution.Reason;
            // Ключ агрегации не должен содержать ElementId элемента, иначе 200 элементов не свернутся в одну строку.
            var aggregateKey = "target '" + targetLabel + "' (" + (targetScope ?? "auto") + "): " + resolutionFailure;
            IncrementCount(unresolvedCounts, aggregateKey);
            return null;
        }

        var target = targetResolution.Parameter!;
        parameterName = (targetResolution.IsTypeScope ? "type:" : "instance:") +
                        (target.Definition?.Name ?? targetLabel);
        if (targetResolution.IsTypeScope && target.Element is not null)
            owner = target.Element;

        if (pair.Source is null)
        {
            IncrementCount(unresolvedCounts, "source is not specified for target '" + targetLabel + "'");
            return null;
        }

        var sourceScope = pair.Source.Scope ?? pair.Scope;
        var sourceLabel = pair.Source.Name ?? pair.Source.Guid ?? "?";
        var sourceResolution = AgentParameterWriteHelper.Resolve(
            doc, element, pair.Source.Name, pair.Source.Guid, sourceScope);
        if (!sourceResolution.Ok)
        {
            resolutionFailure = sourceResolution.ErrorCode ?? "parameter_not_found";
            resolutionDetail = "source '" + sourceLabel + "': " + sourceResolution.Reason;
            // Ключ агрегации не должен содержать ElementId элемента, иначе 200 элементов не свернутся в одну строку.
            var aggregateKey = "source '" + sourceLabel + "' (" + (sourceScope ?? "auto") + "): " + resolutionFailure;
            IncrementCount(unresolvedCounts, aggregateKey);
            return null;
        }

        pairResolved = true;
        var source = sourceResolution.Parameter!;
        var sourceValue = AgentParameterWriteHelper.Describe(source);
        if (string.IsNullOrEmpty(sourceValue))
            return null;

        if (!AgentParameterWriteHelper.TryConvertValue(
                source, target, null, out var text, out var conversionReason))
        {
            IncrementCount(setWarnings, "conversion '" + sourceLabel + "'->'" + targetLabel + "': " + conversionReason);
            return null;
        }

        var before = AgentParameterWriteHelper.RawValue(target);
        if (string.Equals(before, text, StringComparison.Ordinal))
            return null;

        if (!AgentParameterWriteHelper.TrySet(target, text, "raw", out var errorCode, out var reason))
        {
            IncrementCount(setWarnings, "set '" + targetLabel + "': " + errorCode + " — " + reason);
            return null;
        }

        return (before, text);
    }

    /// <summary>Увеличивает счётчик агрегированных предупреждений по ключу.</summary>
    private static void IncrementCount(Dictionary<string, int> counts, string key) =>
        counts[key] = counts.TryGetValue(key, out var existing) ? existing + 1 : 1;

    private sealed class RemapRequest
    {
        public List<RemapMapping>? Mapping { get; set; }

        public RemapFilter? Filter { get; set; }
    }
}
