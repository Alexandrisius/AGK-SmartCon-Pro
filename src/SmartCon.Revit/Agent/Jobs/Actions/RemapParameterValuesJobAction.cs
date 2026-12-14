using Autodesk.Revit.DB;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Revit.Agent.Tools.Write;

namespace SmartCon.Revit.Agent.Jobs.Actions;

/// <summary>
/// Фоновый job-action <c>remap_parameter_values</c>: копирует значения параметров source → target
/// на тысячах элементов проекта за один вызов <c>start_job</c> (без ручной пагинации в LLM).
/// При чисто типовом <c>scope=type</c> автоматически обходит уникальные <see cref="ElementType"/>.
/// Поддерживает независимую верификацию (read-back) и откат через <c>rollback_job</c>.
/// </summary>
public sealed class RemapParameterValuesJobAction : RevitJobActionBase
{
    private const int MaxMappings = 20;

    /// <summary>Допустимые ключи верхнего уровня и вложенных объектов спецификации.</summary>
    internal static readonly JobSpecObjectRule[] SpecRules =
    {
        new() { Path = string.Empty, AllowedKeys = new[] { "select", "filter", "mapping", "mappings" } },
        new() { Path = "select", AllowedKeys = new[] { "categories", "categoryNames", "familyIds", "familyNames", "typeIds", "levelIds", "elementIds", "limit" } },
        new() { Path = "filter", AllowedKeys = new[] { "categories", "categoryNames", "familyIds", "familyNames", "typeIds", "levelIds", "elementIds", "limit" } },
        new() { Path = "mapping[]", AllowedKeys = new[] { "source", "target", "scope" } },
        new() { Path = "mapping[].source", AllowedKeys = new[] { "name", "guid", "scope" } },
        new() { Path = "mapping[].target", AllowedKeys = new[] { "name", "guid", "scope" } },
        new() { Path = "mappings[]", AllowedKeys = new[] { "source", "target", "scope" } },
        new() { Path = "mappings[].source", AllowedKeys = new[] { "name", "guid", "scope" } },
        new() { Path = "mappings[].target", AllowedKeys = new[] { "name", "guid", "scope" } }
    };

    public override string Name => "remap_parameter_values";

    public override JobActionScope Scope => JobActionScope.ProjectInstance;

    public override int MaxUnits => 20_000;

    /// <summary>
    /// Разворачивает фильтр и пары маппинга в список юнитов джобы (по уникальным ElementType при
    /// чисто типовом scope=type, иначе по размещённым экземплярам элементов).
    /// </summary>
    public override JobExpansion Expand(JobActionContext context, string specJson)
    {
        var keyError = JobSpecKeyValidator.Validate(specJson, SpecRules);
        if (keyError is not null)
            return ExpansionFail(JobErrorCodes.InvalidSpec, keyError);

        var spec = Parse<RemapJobSpec>(specJson);
        if (spec is null)
            return ExpansionFail(JobErrorCodes.InvalidSpec, "Spec JSON could not be parsed. [Action: pass {select, mapping}]");

        var mapping = spec.Mapping is { Count: > 0 } ? spec.Mapping : spec.Mappings;
        if (mapping is null || mapping.Count == 0)
            return ExpansionFail(JobErrorCodes.InvalidSpec, "mapping is empty; pass at least one {source, target} pair. [Action: add mapping]");

        if (mapping.Count > MaxMappings)
            return ExpansionFail(JobErrorCodes.LimitExceeded, "At most " + MaxMappings + " mapping pairs per job are allowed. [Action: split into two jobs]");

        var filter = BuildFilter(spec.Select ?? spec.Filter);
        if (!RemapParameterValuesTool.TryResolveCategories(
                context.Document, filter.Categories, out var categories, out var catError, out var catReason))
        {
            return ExpansionFail(catError ?? JobErrorCodes.InvalidSpec, catReason ?? "Unknown category.");
        }

        if (!RemapParameterValuesTool.TryResolveFamilyFilter(
                context.Document, filter, out var familyFilter, out var famError, out var famReason))
        {
            return ExpansionFail(famError ?? JobErrorCodes.InvalidSpec, famReason ?? "Unknown family.");
        }

        var allTypeScope = RemapParameterValuesTool.IsAllTypeScope(mapping);
        var requestedLimit = filter.Limit ?? MaxUnits;
        var cap = Math.Min(Math.Max(1, requestedLimit), MaxUnits);

        var elements = RemapParameterValuesTool.CollectTargets(
            context.Document,
            filter,
            categories,
            familyFilter,
            allTypeScope,
            offset: 0,
            limit: cap,
            context.CancellationToken,
            out var hasMore);

        var warnings = new List<string>();
        if (hasMore)
        {
            if (filter.Limit is null || filter.Limit > MaxUnits)
            {
                return ExpansionFail(
                    JobErrorCodes.LimitExceeded,
                    "Selection matches more than " + MaxUnits + " elements. " +
                    "[Action: split by categories or familyNames, or set select.limit]");
            }

            warnings.Add("select.limit truncated the selection to " + cap + " element(s).");
        }

        if (elements.Count == 0)
        {
            return ExpansionFail(
                JobErrorCodes.SelectorEmpty,
                "The selector matched no elements. [Action: check categories, familyNames, typeIds or elementIds]");
        }

        elements.Sort((left, right) => left.Id.GetValue().CompareTo(right.Id.GetValue()));

        // Предварительная проверка по уникальным TypeId (до 200 уникальных типов): у экземпляров одного типа
        // общая схема параметров, поэтому проба по 1 представителю на тип исключает ложный отказ на гетерогенной
        // выборке, где первые 200+ элементов по ElementId относятся к одному семейству без нужного параметра.
        var seenProbeKeys = new HashSet<long>();
        var probedCount = 0;
        var anyResolvedInProbe = false;
        string? sampleFailure = null;
        for (var i = 0; i < elements.Count && probedCount < 200 && !anyResolvedInProbe; i++)
        {
            var candidate = elements[i];
            var typeId = candidate.GetTypeId();
            var probeKey = typeId != ElementId.InvalidElementId ? typeId.GetValue() : candidate.Id.GetValue();
            if (!seenProbeKeys.Add(probeKey))
                continue;

            probedCount++;
            foreach (var pair in mapping)
            {
                if (TryResolvePair(context.Document, candidate, pair, out _, out _, out var detail))
                {
                    anyResolvedInProbe = true;
                    break;
                }

                sampleFailure ??= detail;
            }
        }

        if (!anyResolvedInProbe)
        {
            return ExpansionFail(
                "parameter_not_found",
                "None of the sampled " + probedCount + " unique element type(s) resolved any mapping pair (" +
                (sampleFailure ?? "source/target not found") + "). " +
                "[Action: check parameter names/GUIDs and scope (instance vs type)]");
        }

        if (allTypeScope)
        {
            warnings.Add("scope=type: deduplicated to " + elements.Count + " unique ElementType(s); each write affects all instances of that type.");
        }

        var units = new List<JobUnit>(elements.Count);
        foreach (var element in elements)
        {
            var label = BuildUnitLabel(element);

            units.Add(new JobUnit
            {
                UnitKey = element.UniqueId + "|remap",
                Label = label,
                ArgsJson = Json(new RemapUnitArgs
                {
                    ElementId = element.Id.GetValue(),
                    UniqueId = element.UniqueId,
                    Mapping = mapping
                })
            });
        }

        return new JobExpansion { Units = units, Warnings = warnings };
    }

    /// <summary>Вычисляет план переноса значений для одного элемента без модификации модели.</summary>
    public override JobUnitPreview Preview(JobActionContext context, JobUnit unit)
    {
        if (!TryLoadUnit(context, unit, out var args, out var element, out var code, out var detail))
            return Fail(code, detail);

        var planned = ComputePlannedWrites(context.Document, element!, args!.Mapping, out var anyResolved, out var firstSkipReason);
        if (planned.Count == 0)
        {
            return new JobUnitPreview
            {
                Skipped = true,
                Label = anyResolved
                    ? "no changes (source empty or already matches)"
                    : "skipped: " + (firstSkipReason ?? "scope/parameter absent on this element")
            };
        }

        var expectedJson = Json(planned);
        var undoJson = Json(planned);
        var summary = string.Join(", ", planned.Select(p => p.TargetLabel));
        return new JobUnitPreview
        {
            Skipped = false,
            ExpectedJson = expectedJson,
            ActualJson = undoJson,
            UndoJson = undoJson,
            Label = planned.Count + " param(s): " + summary
        };
    }

    /// <summary>Записывает запланированные пары source → target на элементе внутри батч-транзакции.</summary>
    public override JobUnitApply Apply(
        JobActionContext context,
        JobUnit unit,
        JobUnitPreview preview,
        int attempt,
        Action<string>? persistUndo)
    {
        if (!TryLoadUnit(context, unit, out var args, out var element, out var code, out var detail))
            return ApplyFail(code, detail);

        var planned = Parse<List<RemapPlannedWrite>>(preview.ExpectedJson);
        if (planned is null || planned.Count == 0)
            return new JobUnitApply { Success = true, Skipped = true };

        var undoJson = string.IsNullOrWhiteSpace(preview.UndoJson) ? Json(planned) : preview.UndoJson!;
        persistUndo?.Invoke(undoJson);

        var applied = new List<RemapPlannedWrite>(planned.Count);
        foreach (var write in planned)
        {
            if (write.PairIndex < 0 || write.PairIndex >= args!.Mapping.Count)
                continue;

            var pair = args.Mapping[write.PairIndex];
            var targetScope = pair.Target?.Scope ?? pair.Scope;
            var res = AgentParameterWriteHelper.Resolve(
                context.Document, element!, pair.Target?.Name, pair.Target?.Guid, targetScope);
            if (!res.Ok)
                return ApplyFail(res.ErrorCode ?? "parameter_not_found", res.Reason ?? "Target parameter missing.");

            var target = res.Parameter!;
            var current = AgentParameterWriteHelper.RawValue(target);
            if (RawMatches(target.StorageType, current, write.AfterRaw))
            {
                applied.Add(write);
                continue;
            }

            if (!AgentParameterWriteHelper.TrySet(target, write.AfterRaw, "raw", out var setErr, out var setReason))
                return ApplyFail(setErr, "Writing '" + write.TargetLabel + "' failed: " + setReason);

            applied.Add(write);
        }

        return new JobUnitApply
        {
            Success = true,
            ExpectedJson = Json(applied),
            UndoJson = undoJson
        };
    }

    /// <summary>Независимая проверка записанных значений после коммита транзакции.</summary>
    public override JobUnitVerification Verify(
        JobActionContext context,
        JobUnit unit,
        JobUnitPreview preview)
    {
        if (!TryLoadUnit(context, unit, out var args, out var element, out var code, out var detail))
            return VerifyFail(code, detail, detail);

        var expected = Parse<List<RemapPlannedWrite>>(preview.ExpectedJson);
        if (expected is null || expected.Count == 0)
            return new JobUnitVerification { Verified = true };

        var actuals = new List<string>(expected.Count);
        foreach (var write in expected)
        {
            if (write.PairIndex < 0 || write.PairIndex >= args!.Mapping.Count)
                continue;

            var pair = args.Mapping[write.PairIndex];
            var targetScope = pair.Target?.Scope ?? pair.Scope;
            var res = AgentParameterWriteHelper.Resolve(
                context.Document, element!, pair.Target?.Name, pair.Target?.Guid, targetScope);
            if (!res.Ok)
                return VerifyFail(res.ErrorCode ?? "parameter_not_found", res.Reason ?? "Target missing on verify", res.Reason ?? "Target missing");

            var actualRaw = AgentParameterWriteHelper.RawValue(res.Parameter!);
            actuals.Add(write.TargetLabel + "=" + actualRaw);
            if (!RawMatches(res.Parameter!.StorageType, actualRaw, write.AfterRaw))
            {
                return new JobUnitVerification
                {
                    Verified = false,
                    ActualJson = Json(actuals),
                    MismatchReason = "Parameter '" + write.TargetLabel + "' holds '" + actualRaw +
                                     "', expected '" + write.AfterRaw + "'"
                };
            }
        }

        return new JobUnitVerification { Verified = true, ActualJson = Json(actuals) };
    }

    /// <summary>Откатывает все записанные значения элемента к исходным значениям из UndoJson.</summary>
    public override JobUnitUndo Undo(
        JobActionContext context,
        JobUnit unit,
        string? undoJson,
        bool dryRun)
    {
        var recorded = Parse<List<RemapPlannedWrite>>(undoJson);
        if (recorded is null || recorded.Count == 0)
            return UndoFail(JobErrorCodes.RollbackUnavailable, "No recorded previous values.");

        if (!TryLoadUnit(context, unit, out var args, out var element, out _, out var detail))
            return UndoFail(JobErrorCodes.RollbackFailed, detail);

        var anyToRestore = false;
        foreach (var write in recorded)
        {
            if (write.PairIndex < 0 || write.PairIndex >= args!.Mapping.Count)
                continue;

            var pair = args.Mapping[write.PairIndex];
            var targetScope = pair.Target?.Scope ?? pair.Scope;
            var res = AgentParameterWriteHelper.Resolve(
                context.Document, element!, pair.Target?.Name, pair.Target?.Guid, targetScope);
            if (!res.Ok)
                return UndoFail(JobErrorCodes.RollbackFailed, res.Reason ?? "Target parameter missing on undo.");

            var current = AgentParameterWriteHelper.RawValue(res.Parameter!);
            if (RawMatches(res.Parameter!.StorageType, current, write.BeforeRaw))
                continue;

            anyToRestore = true;
            if (dryRun)
                continue;

            if (!AgentParameterWriteHelper.TrySet(res.Parameter!, write.BeforeRaw, "raw", out _, out var reason))
                return UndoFail(JobErrorCodes.RollbackFailed, "Restoring '" + write.TargetLabel + "' failed: " + reason);
        }

        return new JobUnitUndo { Success = true, Skipped = !anyToRestore };
    }

    /// <summary>
    /// Собирает список реальных изменений (source != empty и target != source) по всем парам на элементе.
    /// Если несколько пар пишут в один и тот же целевой параметр (fallback-маппинг), сохраняется исходный
    /// BeforeRaw и итоговый AfterRaw последней пары, чтобы Apply/Verify/Undo не конфликтовали между собой.
    /// </summary>
    private static List<RemapPlannedWrite> ComputePlannedWrites(
        Document doc,
        Element element,
        IReadOnlyList<RemapMapping> mapping,
        out bool anyResolved,
        out string? firstSkipReason)
    {
        var planned = new List<RemapPlannedWrite>();
        var indexByTarget = new Dictionary<(long OwnerId, long ParamId), int>();
        anyResolved = false;
        firstSkipReason = null;

        for (var i = 0; i < mapping.Count; i++)
        {
            var pair = mapping[i];
            if (!TryResolvePair(doc, element, pair, out var source, out var target, out var failDetail))
            {
                firstSkipReason ??= failDetail;
                continue;
            }

            anyResolved = true;
            if (target!.IsReadOnly)
            {
                firstSkipReason ??= "target '" + (pair.Target?.Name ?? pair.Target?.Guid ?? "?") + "' is read-only";
                continue;
            }

            var sourceValue = AgentParameterWriteHelper.Describe(source!);
            if (string.IsNullOrEmpty(sourceValue))
                continue;

            if (!AgentParameterWriteHelper.TryConvertValue(source!, target, null, out var text, out var convReason))
            {
                firstSkipReason ??= convReason;
                continue;
            }

            var targetKey = (target.Element.Id.GetValue(), target.Id.GetValue());
            var before = AgentParameterWriteHelper.RawValue(target);
            if (indexByTarget.TryGetValue(targetKey, out var existingIndex))
            {
                // Несколько пар пишут в один target: обновляем финальное значение (последняя пара побеждает)
                // и сохраняем исходный BeforeRaw. Если итог совпал с BeforeRaw — убираем запись.
                var existing = planned[existingIndex];
                if (RawMatches(target.StorageType, existing.BeforeRaw, text))
                {
                    planned[existingIndex] = null!;
                    indexByTarget.Remove(targetKey);
                }
                else
                {
                    existing.PairIndex = i;
                    existing.AfterRaw = text;
                }

                continue;
            }

            if (RawMatches(target.StorageType, before, text))
                continue;

            indexByTarget[targetKey] = planned.Count;
            planned.Add(new RemapPlannedWrite
            {
                PairIndex = i,
                TargetLabel = target.Definition?.Name ?? pair.Target?.Name ?? pair.Target?.Guid ?? "?",
                BeforeRaw = before,
                AfterRaw = text
            });
        }

        planned.RemoveAll(static item => item is null);
        return planned;
    }

    /// <summary>Формирует читаемую метку юнита как для экземпляра (FamilyInstance), так и для ElementType.</summary>
    private static string BuildUnitLabel(Element element)
    {
        if (element is FamilyInstance fi && fi.Symbol is { FamilyName: { Length: > 0 } familyName })
            return familyName + " #" + element.Id.GetValue();

        if (element is ElementType et)
        {
            var typeTitle = string.IsNullOrEmpty(et.FamilyName) ? et.Name : et.FamilyName + ": " + et.Name;
            return typeTitle + " #" + element.Id.GetValue();
        }

        return (element.Category?.Name ?? element.Name) + " #" + element.Id.GetValue();
    }

    /// <summary>Разрешает пару source и target на элементе с учётом shorthand scope на уровне пары.</summary>
    private static bool TryResolvePair(
        Document doc,
        Element element,
        RemapMapping pair,
        out Parameter? source,
        out Parameter? target,
        out string? detail)
    {
        source = null;
        target = null;
        detail = null;

        if (pair.Target is null || pair.Source is null)
        {
            detail = "source or target is omitted";
            return false;
        }

        var targetScope = pair.Target.Scope ?? pair.Scope;
        var targetRes = AgentParameterWriteHelper.Resolve(
            doc, element, pair.Target.Name, pair.Target.Guid, targetScope);
        if (!targetRes.Ok)
        {
            detail = "target '" + (pair.Target.Name ?? pair.Target.Guid ?? "?") + "': " + targetRes.ErrorCode;
            return false;
        }

        var sourceScope = pair.Source.Scope ?? pair.Scope;
        var sourceRes = AgentParameterWriteHelper.Resolve(
            doc, element, pair.Source.Name, pair.Source.Guid, sourceScope);
        if (!sourceRes.Ok)
        {
            detail = "source '" + (pair.Source.Name ?? pair.Source.Guid ?? "?") + "': " + sourceRes.ErrorCode;
            return false;
        }

        source = sourceRes.Parameter;
        target = targetRes.Parameter;
        return true;
    }

    /// <summary>Загружает аргументы юнита и находит элемент в документе по UniqueId.</summary>
    private static bool TryLoadUnit(
        JobActionContext context,
        JobUnit unit,
        out RemapUnitArgs? args,
        out Element? element,
        out string errorCode,
        out string errorDetail)
    {
        args = Parse<RemapUnitArgs>(unit.ArgsJson);
        element = null;
        errorCode = JobErrorCodes.InvalidSpec;
        errorDetail = "Unit arguments are unreadable.";
        if (args is null || string.IsNullOrWhiteSpace(args.UniqueId))
            return false;

        if (!TryFindByUniqueId<Element>(context.Document, args.UniqueId!, out element, out var findError))
        {
            errorCode = findError!.Code;
            errorDetail = findError.ToMessage();
            return false;
        }

        errorCode = errorDetail = string.Empty;
        return true;
    }

    /// <summary>Объединяет categories и categoryNames из select/filter в единый RemapFilter.</summary>
    private static RemapFilter BuildFilter(RemapJobSelectSpec? select)
    {
        var categories = new List<string>();
        if (select?.Categories is { Count: > 0 })
            categories.AddRange(select.Categories);
        if (select?.CategoryNames is { Count: > 0 })
            categories.AddRange(select.CategoryNames);

        return new RemapFilter
        {
            Categories = categories.Count > 0 ? categories : null,
            FamilyIds = select?.FamilyIds,
            FamilyNames = select?.FamilyNames,
            TypeIds = select?.TypeIds,
            LevelIds = select?.LevelIds,
            ElementIds = select?.ElementIds,
            Limit = select?.Limit
        };
    }

    /// <summary>Сравнивает строковые raw-значения с учётом числового допуска для Double.</summary>
    private static bool RawMatches(StorageType storageType, string actual, string expected)
    {
        if (string.Equals(actual, expected, StringComparison.Ordinal))
            return true;

        if (storageType == StorageType.Double
            && double.TryParse(actual, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var a)
            && double.TryParse(expected, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var e))
        {
            return Math.Abs(a - e) <= 1e-6;
        }

        return false;
    }

    /// <summary>Создаёт результат неудачного Apply для юнита.</summary>
    private static JobUnitApply ApplyFail(string code, string detail) =>
        new() { Success = false, ErrorCode = code, ErrorDetail = detail };

    /// <summary>Создаёт результат неудачного Verify для юнита.</summary>
    private static JobUnitVerification VerifyFail(string code, string actual, string reason) =>
        new() { Verified = false, ActualJson = Json(actual), MismatchReason = code + ": " + reason };

    /// <summary>Создаёт результат неудачного Undo для юнита.</summary>
    private static JobUnitUndo UndoFail(string code, string detail) =>
        new() { Success = false, ErrorCode = code, ErrorDetail = detail };

    /// <summary>Спецификация джобы remap_parameter_values.</summary>
    private sealed class RemapJobSpec
    {
        public RemapJobSelectSpec? Select { get; set; }
        public RemapJobSelectSpec? Filter { get; set; }
        public List<RemapMapping>? Mapping { get; set; }
        public List<RemapMapping>? Mappings { get; set; }
    }

    /// <summary>Селектор элементов для джобы remap_parameter_values.</summary>
    private sealed class RemapJobSelectSpec
    {
        public List<string>? Categories { get; set; }
        public List<string>? CategoryNames { get; set; }
        public List<long>? FamilyIds { get; set; }
        public List<string>? FamilyNames { get; set; }
        public List<long>? TypeIds { get; set; }
        public List<long>? LevelIds { get; set; }
        public List<long>? ElementIds { get; set; }
        public int? Limit { get; set; }
    }

    /// <summary>Сериализованные аргументы одного юнита джобы remap_parameter_values.</summary>
    private sealed class RemapUnitArgs
    {
        public long ElementId { get; set; }
        public string? UniqueId { get; set; }
        public List<RemapMapping> Mapping { get; set; } = new();
    }

    /// <summary>Запись одного запланированного/применённого переноса параметра для Preview/Verify/Undo.</summary>
    private sealed class RemapPlannedWrite
    {
        public int PairIndex { get; set; }
        public string TargetLabel { get; set; } = string.Empty;
        public string BeforeRaw { get; set; } = string.Empty;
        public string AfterRaw { get; set; } = string.Empty;
    }
}
