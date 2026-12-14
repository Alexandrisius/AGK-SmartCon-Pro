using Autodesk.Revit.DB;
using SmartCon.Core.Compatibility;
using SmartCon.Revit.Agent.Tools.Families;

namespace SmartCon.Revit.Agent.Tools.Write;

/// <summary>
/// Логика фильтрации и сбора целевых элементов для <see cref="RemapParameterValuesTool"/>
/// и фоновой джобы <c>remap_parameter_values</c>, включая дедупликацию по уникальным типам при <c>scope=type</c>.
/// </summary>
public sealed partial class RemapParameterValuesTool
{
    /// <summary>
    /// Возвращает true, если все пары маппинга работают исключительно на уровне типа (scope=type).
    /// В этом режиме вместо перебора тысяч экземпляров достаточно обойти уникальные ElementType.
    /// </summary>
    internal static bool IsAllTypeScope(IReadOnlyList<RemapMapping> mapping)
    {
        if (mapping.Count == 0)
            return false;

        foreach (var pair in mapping)
        {
            var targetScope = pair.Target?.Scope ?? pair.Scope;
            var sourceScope = pair.Source?.Scope ?? pair.Scope;
            if (!string.Equals(targetScope, "type", StringComparison.OrdinalIgnoreCase))
                return false;
            if (pair.Source is not null
                && !string.Equals(sourceScope, "type", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Собирает страницу целевых элементов по фильтру (либо уникальные ElementType при <paramref name="allTypeScope"/>).
    /// Возвращает на 1 элемент больше <paramref name="limit"/>, если в модели есть ещё совпадения (<paramref name="hasMore"/>).
    /// </summary>
    internal static List<Element> CollectTargets(
        Document doc,
        RemapFilter filter,
        HashSet<long>? categories,
        HashSet<long>? familyFilter,
        bool allTypeScope,
        int offset,
        int limit,
        CancellationToken ct,
        out bool hasMore)
    {
        var elementFilter = new HashSet<long>(filter.ElementIds ?? new List<long>());
        var levelFilter = new HashSet<long>(filter.LevelIds ?? new List<long>());
        var typeFilter = new HashSet<long>(filter.TypeIds ?? new List<long>());

        var result = new List<Element>(Math.Min(limit + 2, 4096));
        var matched = 0;

        if (allTypeScope)
        {
            // При чисто типовом scope собираем уникальные ElementType: 3723 трубы с 10 типами дают ровно 10 целей.
            var seenTypeIds = new HashSet<long>();
            if (elementFilter.Count > 0)
            {
                // Поддерживаем передачу как ID самих типов (ElementType), так и ID экземпляров в filter.elementIds.
                foreach (var rawId in filter.ElementIds!)
                {
                    ct.ThrowIfCancellationRequested();
                    if (matched >= offset + limit + 1)
                        break;

                    var candidate = doc.GetElement(ElementIdCompat.Create(rawId));
                    if (candidate is null)
                        continue;

                    ElementType? typeElement = candidate as ElementType;
                    if (typeElement is null)
                    {
                        var tid = candidate.GetTypeId();
                        if (tid != ElementId.InvalidElementId)
                            typeElement = doc.GetElement(tid) as ElementType;
                    }

                    if (typeElement is null || !seenTypeIds.Add(typeElement.Id.GetValue()))
                        continue;

                    if (categories is not null)
                    {
                        var catId = typeElement.Category?.Id.GetValue();
                        if (catId is null || !categories.Contains(catId.Value))
                            continue;
                    }

                    if (typeFilter.Count > 0 && !typeFilter.Contains(typeElement.Id.GetValue()))
                        continue;

                    if (familyFilter is not null)
                    {
                        var famId = (typeElement as FamilySymbol)?.Family?.Id.GetValue();
                        if (famId is null || !familyFilter.Contains(famId.Value))
                            continue;
                    }

                    if (matched >= offset)
                        result.Add(typeElement);
                    matched++;
                }
            }
            else
            {
                // Берём уникальные типы реально размещённых в модели элементов (соответствует фильтру категорий/уровней/семейств).
                foreach (var element in new FilteredElementCollector(doc).WhereElementIsNotElementType())
                {
                    ct.ThrowIfCancellationRequested();
                    if (matched >= offset + limit + 1)
                        break;

                    if (!MatchesInstanceFilters(element, categories, elementFilter, familyFilter, levelFilter, typeFilter))
                        continue;

                    var tid = element.GetTypeId();
                    if (tid == ElementId.InvalidElementId || !seenTypeIds.Add(tid.GetValue()))
                        continue;

                    if (doc.GetElement(tid) is not ElementType typeElement)
                        continue;

                    if (matched >= offset)
                        result.Add(typeElement);
                    matched++;
                }
            }
        }
        else
        {
            foreach (var element in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                ct.ThrowIfCancellationRequested();
                if (matched >= offset + limit + 1)
                    break;

                if (!MatchesInstanceFilters(element, categories, elementFilter, familyFilter, levelFilter, typeFilter))
                    continue;

                if (matched >= offset)
                    result.Add(element);
                matched++;
            }
        }

        hasMore = result.Count > limit;
        if (hasMore)
            result.RemoveAt(result.Count - 1);

        return result;
    }

    /// <summary>Проверяет соответствие экземпляра элемента фильтрам категории, ID, семейства, уровня и типа.</summary>
    private static bool MatchesInstanceFilters(
        Element element,
        HashSet<long>? categories,
        HashSet<long> elementFilter,
        HashSet<long>? familyFilter,
        HashSet<long> levelFilter,
        HashSet<long> typeFilter)
    {
        if (categories is not null)
        {
            var categoryId = element.Category?.Id.GetValue();
            if (categoryId is null || !categories.Contains(categoryId.Value))
                return false;
        }

        if (elementFilter.Count > 0 && !elementFilter.Contains(element.Id.GetValue()))
            return false;

        if (familyFilter is not null)
        {
            if (element is not FamilyInstance familyInstance
                || familyInstance.Symbol?.Family is null
                || !familyFilter.Contains(familyInstance.Symbol.Family.Id.GetValue()))
            {
                return false;
            }
        }

        if (levelFilter.Count > 0)
        {
            var levelId = element.LevelId;
            if (levelId == ElementId.InvalidElementId || !levelFilter.Contains(levelId.GetValue()))
                return false;
        }

        if (typeFilter.Count > 0)
        {
            var typeId = element.GetTypeId();
            if (typeId == ElementId.InvalidElementId || !typeFilter.Contains(typeId.GetValue()))
                return false;
        }

        return true;
    }

    /// <summary>Разрешает имена/токены категорий (OST_* или локализованные имена) в набор ID категорий.</summary>
    internal static bool TryResolveCategories(
        Document doc,
        IReadOnlyList<string>? names,
        out HashSet<long>? ids,
        out string? errorCode,
        out string? reason)
    {
        ids = null;
        errorCode = null;
        reason = null;

        if (names is null || names.Count == 0)
            return true;

        var resolved = new HashSet<long>();
        var unknown = new List<string>();
        foreach (var raw in names)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var name = raw.Trim();
            if (Enum.TryParse<BuiltInCategory>(name, ignoreCase: true, out var builtIn))
            {
                var category = Category.GetCategory(doc, builtIn);
                if (category is not null)
                {
                    resolved.Add(category.Id.GetValue());
                    continue;
                }
            }

            var byDisplayName = FindCategoryByName(doc, name);
            if (byDisplayName is not null)
            {
                resolved.Add(byDisplayName.Id.GetValue());
                continue;
            }

            unknown.Add(name);
        }

        if (unknown.Count > 0)
        {
            errorCode = "unknown_category";
            reason = "Unknown category name(s): " + string.Join(", ", unknown) +
                     AgentCategoryResolver.SuggestSuffix(doc, unknown[0]) +
                     ". Pass a BuiltInCategory token (OST_Pipes) or the exact category name " +
                     "shown in the project.";
            return false;
        }

        ids = resolved.Count > 0 ? resolved : null;
        return true;
    }

    /// <summary>Ищет категорию в документе по отображаемому имени без учёта регистра.</summary>
    private static Category? FindCategoryByName(Document doc, string name)
    {
        foreach (Category category in doc.Settings.Categories)
        {
            if (string.Equals(category.Name, name, StringComparison.OrdinalIgnoreCase))
                return category;
        }

        return null;
    }

    /// <summary>Разрешает filter.familyIds и filter.familyNames в набор ID семейств (все имена обязаны найтись).</summary>
    internal static bool TryResolveFamilyFilter(
        Document doc,
        RemapFilter filter,
        out HashSet<long>? ids,
        out string? errorCode,
        out string? reason)
    {
        ids = null;
        errorCode = null;
        reason = null;

        var resolved = new HashSet<long>();
        var unresolved = new List<string>();

        foreach (var rawId in filter.FamilyIds ?? new List<long>())
        {
            if (doc.GetElement(ElementIdCompat.Create(rawId)) is Autodesk.Revit.DB.Family family)
            {
                resolved.Add(rawId);
                continue;
            }

            unresolved.Add("id " + rawId);
        }

        foreach (var rawName in filter.FamilyNames ?? new List<string>())
        {
            var name = rawName.Trim();
            if (name.Length == 0)
                continue;

            var family = AgentFamilyReader.ResolveFamily(
                doc, null, name, null, out var nameError, out var nameMessage);
            if (family is not null)
            {
                resolved.Add(family.Id.GetValue());
                continue;
            }

            unresolved.Add("'" + name + "' (" + (nameMessage ?? nameError ?? "not found") + ")");
        }

        if (unresolved.Count > 0)
        {
            errorCode = "family_not_found";
            reason = "filter.familyIds/familyNames must all resolve; unresolved: " +
                     string.Join(", ", unresolved) +
                     ". [Action: check the exact names with list_families]";
            return false;
        }

        if (resolved.Count > 0)
            ids = resolved;
        return true;
    }
}
