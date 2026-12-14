using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;
using SmartCon.Core.Compatibility;

namespace SmartCon.Revit.Agent.Tools.Families;

/// <summary>
/// Вспомогательная часть <see cref="FamilyProjectValuePreserver"/>: сбор снимка в совпадающем и
/// противоположном scope (<c>instance ↔ type</c>), сравнение значений, запись в Revit API и
/// поиск определений в ФОП и <see cref="Document.ParameterBindings"/>.
/// </summary>
internal static partial class FamilyProjectValuePreserver
{
    /// <summary>
    /// Снимает значения параметра в том же scope, с которым он добавляется в семейство,
    /// и возвращает множество идентификаторов элементов (<see cref="ElementId"/>), для которых значение уже захвачено.
    /// </summary>
    private static HashSet<long> CaptureSameScope(
        PreservedParamSpec spec,
        List<FamilySymbol> symbols,
        List<FamilyInstance> instances,
        ProjectValueSnapshot snapshot)
    {
        var capturedElementIds = new HashSet<long>();
        var foundCount = 0;
        string? sampleDisplay = null;

        if (!spec.IsInstance)
        {
            foreach (var symbol in symbols)
            {
                var param = ResolveParameter(symbol, spec.SharedGuid, spec.Name);
                if (param is null || !TryCaptureNonEmpty(symbol, symbol.Name, param, spec, false, out var captured, out var display))
                    continue;

                foundCount++;
                sampleDisplay ??= display;
                capturedElementIds.Add(symbol.Id.GetValue());
                if (!spec.OverwritesWithFormulaOrMap)
                    snapshot.ToRestore.Add(captured!);
            }
        }
        else
        {
            foreach (var instance in instances)
            {
                var param = ResolveParameter(instance, spec.SharedGuid, spec.Name);
                if (param is null || !TryCaptureNonEmpty(instance, instance.Symbol?.Name, param, spec, true, out var captured, out var display))
                    continue;

                foundCount++;
                sampleDisplay ??= display;
                capturedElementIds.Add(instance.Id.GetValue());
                if (!spec.OverwritesWithFormulaOrMap)
                    snapshot.ToRestore.Add(captured!);
            }
        }

        if (foundCount == 0)
            return capturedElementIds;

        var scopeWord = spec.IsInstance ? "instance(s)" : "type(s)";
        var samplePart = string.IsNullOrEmpty(sampleDisplay) ? string.Empty : " (e.g. \"" + sampleDisplay + "\")";

        if (spec.OverwritesWithFormulaOrMap)
        {
            var warn =
                "parameter '" + spec.Name + "': already has non-empty project value(s) on " +
                foundCount + " " + scopeWord + samplePart +
                "; creating it with a formula/mapped value in the family will overwrite them.";
            snapshot.PreviewWarnings.Add(warn);
            snapshot.PreviewWarningsByParam.Add((spec.Name, warn));
            snapshot.OverwriteWarningsByParam.Add((spec.Name, warn));
        }
        else
        {
            var restoreWarn =
                "parameter '" + spec.Name + "': has existing non-empty project value(s) on " +
                foundCount + " " + scopeWord + samplePart +
                "; SmartCon will snapshot and auto-restore them after family reload.";
            snapshot.PreviewWarnings.Add(restoreWarn);
            snapshot.PreviewWarningsByParam.Add((spec.Name, restoreWarn));
        }

        return capturedElementIds;
    }

    /// <summary>
    /// Проверяет противоположный scope (<c>!spec.IsInstance</c>) на наличие непустых проектных значений,
    /// которые будут вытеснены при <c>LoadFamily</c>: для однородных значений готовит авто-перенос,
    /// а для различающихся экземплярных значений фиксирует <see cref="HeterogeneousConflict"/>.
    /// </summary>
    private static void CaptureCrossScope(
        PreservedParamSpec spec,
        List<FamilySymbol> symbols,
        Dictionary<long, FamilySymbol> symbolById,
        List<FamilyInstance> instances,
        HashSet<long> sameScopeCapturedIds,
        ProjectValueSnapshot snapshot)
    {
        if (!spec.IsInstance)
        {
            CaptureInstanceToTypeConflict(spec, symbolById, instances, sameScopeCapturedIds, snapshot);
        }
        else
        {
            CaptureTypeToInstanceConflict(spec, symbols, instances, sameScopeCapturedIds, snapshot);
        }
    }

    /// <summary>
    /// Обрабатывает конфликт <c>instance (в проекте) → type (в семействе)</c>:
    /// группирует непустые значения экземпляров по типоразмеру и проверяет их однородность.
    /// </summary>
    private static void CaptureInstanceToTypeConflict(
        PreservedParamSpec spec,
        Dictionary<long, FamilySymbol> symbolById,
        List<FamilyInstance> instances,
        HashSet<long> sameScopeCapturedSymbolIds,
        ProjectValueSnapshot snapshot)
    {
        if (instances.Count == 0)
            return;

        var bySymbol = new Dictionary<long, List<(CapturedValue Value, string Display)>>();
        var totalInstances = 0;
        string? firstSample = null;

        foreach (var instance in instances)
        {
            var symbol = instance.Symbol;
            if (symbol is null)
                continue;

            var param = ResolveParameter(instance, spec.SharedGuid, spec.Name);
            if (param is null || !TryCaptureNonEmpty(instance, symbol.Name, param, spec, false, out var captured, out var display))
                continue;

            totalInstances++;
            firstSample ??= display;
            var symbolIdVal = symbol.Id.GetValue();
            if (!bySymbol.TryGetValue(symbolIdVal, out var bucket))
                bySymbol[symbolIdVal] = bucket = new List<(CapturedValue, string)>();
            bucket.Add((captured!, display ?? string.Empty));
        }

        if (totalInstances == 0)
            return;

        var heterogeneousTypes = new List<HeterogeneousConflict>();
        var migratableTypes = 0;

        foreach (var pair in bySymbol)
        {
            if (!symbolById.TryGetValue(pair.Key, out var symbol))
                continue;

            var entries = pair.Value;
            var baseline = entries[0];
            var differingIndex = -1;
            for (var i = 1; i < entries.Count; i++)
            {
                if (!CapturedValuesEqual(baseline.Value, entries[i].Value))
                {
                    differingIndex = i;
                    break;
                }
            }

            if (differingIndex >= 0)
            {
                var conflict = new HeterogeneousConflict
                {
                    ParamName = spec.Name,
                    TypeName = symbol.Name,
                    InstanceCount = entries.Count,
                    FirstSample = baseline.Display,
                    SecondSample = entries[differingIndex].Display
                };
                heterogeneousTypes.Add(conflict);
                snapshot.HeterogeneousConflicts.Add(conflict);
                continue;
            }

            // Все непустые экземпляры этого типоразмера имеют одинаковое значение: можно безопасно перенести на тип.
            if (!spec.OverwritesWithFormulaOrMap && !sameScopeCapturedSymbolIds.Contains(pair.Key))
            {
                snapshot.CrossScopeToRestore.Add(new CapturedValue
                {
                    ElementUniqueId = symbol.UniqueId,
                    TypeName = symbol.Name,
                    ParamName = spec.Name,
                    SharedGuid = spec.SharedGuid,
                    IsInstance = false,
                    StorageType = baseline.Value.StorageType,
                    StringValue = baseline.Value.StringValue,
                    DoubleValue = baseline.Value.DoubleValue,
                    IntegerValue = baseline.Value.IntegerValue,
                    ElementIdValue = baseline.Value.ElementIdValue
                });
                migratableTypes++;
            }
        }

        var samplePart = string.IsNullOrEmpty(firstSample) ? string.Empty : " (e.g. \"" + firstSample + "\")";
        if (heterogeneousTypes.Count > 0)
        {
            var example = heterogeneousTypes[0];
            var warn =
                "SCOPE CONFLICT for parameter '" + spec.Name + "': project has non-empty INSTANCE value(s) on " +
                totalInstances + " instance(s) with DIFFERENT values per instance on " + heterogeneousTypes.Count +
                " type(s) (e.g. type '" + example.TypeName + "': \"" + example.FirstSample + "\" vs \"" +
                example.SecondSample + "\") — adding it as TYPE in the family overrides the instance slot on reload " +
                "and PERMANENTLY loses per-instance differences! [Action: pass isInstance:true to match the project " +
                "instance binding and preserve all instance values]";
            snapshot.PreviewWarnings.Add(warn);
            snapshot.PreviewWarningsByParam.Add((spec.Name, warn));
            snapshot.ScopeConflictWarningsByParam.Add((spec.Name, warn));
            return;
        }

        if (spec.OverwritesWithFormulaOrMap)
        {
            var warn =
                "SCOPE CONFLICT for parameter '" + spec.Name + "': project has non-empty INSTANCE value(s) on " +
                totalInstances + " instance(s)" + samplePart +
                "; adding it as TYPE with a formula/mapped value overrides the instance slot and overwrites them.";
            snapshot.PreviewWarnings.Add(warn);
            snapshot.PreviewWarningsByParam.Add((spec.Name, warn));
            snapshot.OverwriteWarningsByParam.Add((spec.Name, warn));
            snapshot.ScopeConflictWarningsByParam.Add((spec.Name, warn));
            return;
        }

        var migrateWarn =
            "SCOPE CONFLICT for parameter '" + spec.Name + "': project has non-empty INSTANCE value(s) on " +
            totalInstances + " instance(s)" + samplePart +
            " — adding it as TYPE in the family overrides the instance slot on reload. Values are uniform per type, " +
            "so SmartCon will auto-migrate " + migratableTypes + " type value(s) to type scope after reload. " +
            "[Action: pass isInstance:true if per-instance editing must be preserved]";
        snapshot.PreviewWarnings.Add(migrateWarn);
        snapshot.PreviewWarningsByParam.Add((spec.Name, migrateWarn));
        snapshot.ScopeConflictWarningsByParam.Add((spec.Name, migrateWarn));
    }

    /// <summary>
    /// Обрабатывает конфликт <c>type (в проекте) → instance (в семействе)</c>:
    /// копирует непустые типовые значения на все размещённые экземпляры соответствующих типоразмеров.
    /// </summary>
    private static void CaptureTypeToInstanceConflict(
        PreservedParamSpec spec,
        List<FamilySymbol> symbols,
        List<FamilyInstance> instances,
        HashSet<long> sameScopeCapturedInstanceIds,
        ProjectValueSnapshot snapshot)
    {
        var typeCount = 0;
        var migratableInstances = 0;
        string? firstSample = null;

        var instancesBySymbol = new Dictionary<long, List<FamilyInstance>>();
        foreach (var instance in instances)
        {
            if (instance.Symbol is null)
                continue;
            var symId = instance.Symbol.Id.GetValue();
            if (!instancesBySymbol.TryGetValue(symId, out var list))
                instancesBySymbol[symId] = list = new List<FamilyInstance>();
            list.Add(instance);
        }

        foreach (var symbol in symbols)
        {
            var param = ResolveParameter(symbol, spec.SharedGuid, spec.Name);
            if (param is null || !TryCaptureNonEmpty(symbol, symbol.Name, param, spec, true, out var captured, out var display))
                continue;

            typeCount++;
            firstSample ??= display;

            if (spec.OverwritesWithFormulaOrMap)
                continue;

            if (!instancesBySymbol.TryGetValue(symbol.Id.GetValue(), out var symbolInstances))
                continue;

            foreach (var inst in symbolInstances)
            {
                if (sameScopeCapturedInstanceIds.Contains(inst.Id.GetValue()))
                    continue;

                snapshot.CrossScopeToRestore.Add(new CapturedValue
                {
                    ElementUniqueId = inst.UniqueId,
                    TypeName = symbol.Name,
                    ParamName = spec.Name,
                    SharedGuid = spec.SharedGuid,
                    IsInstance = true,
                    StorageType = captured!.StorageType,
                    StringValue = captured.StringValue,
                    DoubleValue = captured.DoubleValue,
                    IntegerValue = captured.IntegerValue,
                    ElementIdValue = captured.ElementIdValue
                });
                migratableInstances++;
            }
        }

        if (typeCount == 0)
            return;

        var samplePart = string.IsNullOrEmpty(firstSample) ? string.Empty : " (e.g. \"" + firstSample + "\")";
        if (spec.OverwritesWithFormulaOrMap)
        {
            var warn =
                "SCOPE CONFLICT for parameter '" + spec.Name + "': project has non-empty TYPE value(s) on " +
                typeCount + " type(s)" + samplePart +
                "; adding it as INSTANCE with a formula/mapped value overrides the type slot and overwrites them.";
            snapshot.PreviewWarnings.Add(warn);
            snapshot.PreviewWarningsByParam.Add((spec.Name, warn));
            snapshot.OverwriteWarningsByParam.Add((spec.Name, warn));
            snapshot.ScopeConflictWarningsByParam.Add((spec.Name, warn));
            return;
        }

        var migrateWarn =
            "SCOPE CONFLICT for parameter '" + spec.Name + "': project has non-empty TYPE value(s) on " +
            typeCount + " type(s)" + samplePart +
            " — adding it as INSTANCE overrides the type slot on reload; SmartCon will auto-migrate them to " +
            migratableInstances + " placed instance(s) after reload. [Action: pass isInstance:false to keep type scope]";
        snapshot.PreviewWarnings.Add(migrateWarn);
        snapshot.PreviewWarningsByParam.Add((spec.Name, migrateWarn));
        snapshot.ScopeConflictWarningsByParam.Add((spec.Name, migrateWarn));
    }

    /// <summary>Выполняет запись списка сохранённых значений в рамках уже открытой транзакции проекта.</summary>
    private static int ApplyRestoreList(
        Document projectDoc,
        string familyName,
        List<CapturedValue> entries,
        ref Dictionary<string, FamilySymbol>? symbolsByTypeName,
        Dictionary<string, int> restoredByParam,
        Dictionary<string, int> readOnlyByParam)
    {
        var count = 0;
        foreach (var entry in entries)
        {
            Element? target = projectDoc.GetElement(entry.ElementUniqueId);
            if (target is null && !entry.IsInstance && !string.IsNullOrEmpty(entry.TypeName))
            {
                symbolsByTypeName ??= LoadFamilySymbolsByName(projectDoc, familyName);
                if (symbolsByTypeName.TryGetValue(entry.TypeName!, out var fallbackSymbol))
                    target = fallbackSymbol;
            }

            if (target is null)
                continue;

            var param = ResolveParameter(target, entry.SharedGuid, entry.ParamName);
            if (param is null)
                continue;

            // Если значение уже непустое после LoadFamily — не перезаписываем его.
            if (HasNonEmptyValue(param))
                continue;

            if (param.IsReadOnly)
            {
                Increment(readOnlyByParam, entry.ParamName);
                continue;
            }

            if (TryWriteCapturedValue(param, entry))
            {
                count++;
                Increment(restoredByParam, entry.ParamName);
            }
        }

        return count;
    }

    /// <summary>Добавляет честное предупреждение на Apply о неоднородных экземплярных значениях, потерянных при переходе в тип.</summary>
    private static void ReportHeterogeneousConflicts(
        List<HeterogeneousConflict> conflicts,
        List<string> warnings)
    {
        if (conflicts.Count == 0)
            return;

        var summary = string.Join(
            "; ",
            conflicts.Take(5).Select(c =>
                c.ParamName + " on type '" + c.TypeName + "' (" + c.InstanceCount + " instances: \"" +
                c.FirstSample + "\" vs \"" + c.SecondSample + "\")"));
        if (conflicts.Count > 5)
            summary += " (+" + (conflicts.Count - 5) + " more)";

        warnings.Add(
            "WARNING: per-instance differences could not be preserved in type scope and were dropped on reload: " +
            summary + ". [Action: rollback_job and re-run with isInstance:true to preserve per-instance values]");
    }

    /// <summary>
    /// Находит параметр элемента строго по GUID общего параметра, если GUID задан
    /// (чтобы не подхватить чужой одноимённый параметр с другим GUID), и по имени только при отсутствии GUID.
    /// </summary>
    private static Parameter? ResolveParameter(Element element, Guid? sharedGuid, string name)
    {
        if (sharedGuid.HasValue && sharedGuid.Value != Guid.Empty)
            return element.get_Parameter(sharedGuid.Value);

        return element.LookupParameter(name);
    }

    /// <summary>
    /// Проверяет, содержит ли параметр значимое (непустое) значение.
    /// Ограничение: для <see cref="StorageType.Integer"/> явный ноль (например, <c>No</c> у параметра <c>YesNo</c>)
    /// не отличим от целочисленного значения по умолчанию и считается пустым.
    /// </summary>
    private static bool HasNonEmptyValue(Parameter parameter)
    {
        if (!parameter.HasValue)
            return false;

        return parameter.StorageType switch
        {
            StorageType.String => !string.IsNullOrWhiteSpace(parameter.AsString()),
            StorageType.Double => Math.Abs(parameter.AsDouble()) > 1e-12,
            StorageType.Integer => parameter.AsInteger() != 0,
            StorageType.ElementId => parameter.AsElementId().GetValue() >= 0,
            _ => false
        };
    }

    /// <summary>Сравнивает два захваченных значения на равенство для проверки однородности экземпляров одного типоразмера.</summary>
    private static bool CapturedValuesEqual(CapturedValue left, CapturedValue right)
    {
        if (left.StorageType != right.StorageType)
            return false;

        return left.StorageType switch
        {
            StorageType.String => string.Equals(left.StringValue ?? string.Empty, right.StringValue ?? string.Empty, StringComparison.Ordinal),
            StorageType.Double => Math.Abs(left.DoubleValue - right.DoubleValue) <= Math.Max(1e-9, Math.Abs(left.DoubleValue) * 1e-9),
            StorageType.Integer => left.IntegerValue == right.IntegerValue,
            StorageType.ElementId => left.ElementIdValue == right.ElementIdValue,
            _ => false
        };
    }

    /// <summary>Извлекает снимок непустого значения параметра и короткую строку-образец для предупреждения.</summary>
    private static bool TryCaptureNonEmpty(
        Element element,
        string? typeName,
        Parameter parameter,
        PreservedParamSpec spec,
        bool targetIsInstance,
        out CapturedValue? captured,
        out string? sampleDisplay)
    {
        captured = null;
        sampleDisplay = null;
        if (!HasNonEmptyValue(parameter))
            return false;

        string? strVal = null;
        var dblVal = 0.0;
        var intVal = 0;
        var idVal = -1L;

        switch (parameter.StorageType)
        {
            case StorageType.String:
                strVal = parameter.AsString();
                sampleDisplay = TruncateSample(strVal);
                break;
            case StorageType.Double:
                dblVal = parameter.AsDouble();
                sampleDisplay = TruncateSample(parameter.AsValueString() ?? dblVal.ToString("G", System.Globalization.CultureInfo.InvariantCulture));
                break;
            case StorageType.Integer:
                intVal = parameter.AsInteger();
                sampleDisplay = TruncateSample(parameter.AsValueString() ?? intVal.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case StorageType.ElementId:
                idVal = parameter.AsElementId().GetValue();
                sampleDisplay = TruncateSample(parameter.AsValueString() ?? "#" + idVal);
                break;
            default:
                return false;
        }

        captured = new CapturedValue
        {
            ElementUniqueId = element.UniqueId,
            TypeName = typeName,
            ParamName = spec.Name,
            SharedGuid = spec.SharedGuid,
            IsInstance = targetIsInstance,
            StorageType = parameter.StorageType,
            StringValue = strVal,
            DoubleValue = dblVal,
            IntegerValue = intVal,
            ElementIdValue = idVal
        };
        return true;
    }

    /// <summary>Записывает ранее сохранённое значение обратно в параметр элемента после LoadFamily.</summary>
    private static bool TryWriteCapturedValue(Parameter parameter, CapturedValue entry)
    {
        if (parameter.StorageType != entry.StorageType)
            return false;

        return entry.StorageType switch
        {
            StorageType.String => parameter.Set(entry.StringValue ?? string.Empty),
            StorageType.Double => parameter.Set(entry.DoubleValue),
            StorageType.Integer => parameter.Set(entry.IntegerValue),
            StorageType.ElementId => parameter.Set(ElementIdCompat.Create(entry.ElementIdValue)),
            _ => false
        };
    }

    /// <summary>Загружает карту типов перезагруженного семейства по имени типа для резервного поиска.</summary>
    private static Dictionary<string, FamilySymbol> LoadFamilySymbolsByName(
        Document projectDoc,
        string familyName)
    {
        var map = new Dictionary<string, FamilySymbol>(StringComparer.OrdinalIgnoreCase);
        var family = new FilteredElementCollector(projectDoc)
            .OfClass(typeof(RevitFamily))
            .Cast<RevitFamily>()
            .FirstOrDefault(f => string.Equals(f.Name, familyName, StringComparison.OrdinalIgnoreCase));
        if (family is null)
            return map;

        foreach (var id in family.GetFamilySymbolIds())
        {
            if (projectDoc.GetElement(id) is FamilySymbol symbol && !map.ContainsKey(symbol.Name))
                map[symbol.Name] = symbol;
        }

        return map;
    }

    /// <summary>Усекает строковый образец значения до 60 символов для компактного предупреждения.</summary>
    private static string? TruncateSample(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value!.Trim();
        return trimmed.Length <= 60 ? trimmed : trimmed.Substring(0, 59) + "…";
    }

    /// <summary>Увеличивает счётчик обработанных значений по имени параметра на единицу.</summary>
    private static void Increment(Dictionary<string, int> counts, string key)
    {
        counts.TryGetValue(key, out var current);
        counts[key] = current + 1;
    }
}
