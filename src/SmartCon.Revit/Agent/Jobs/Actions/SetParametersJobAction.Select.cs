using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Models.Agent.Jobs;
using SmartCon.Revit.Agent.Query;

namespace SmartCon.Revit.Agent.Jobs.Actions;

/// <summary>
/// Selection half of set_parameters: category resolution, element matching and
/// the system-name / sub-component selectors.
/// </summary>
public sealed partial class SetParametersJobAction
{
    private const int MaxSubComponentDepth = 3;

    // MEPSystem.Elements returns only the terminal elements and excludes the
    // base equipment; PipingNetwork/DuctNetwork hold the pipes/ducts+fittings
    // (revitapidocs: Elements, PipingNetwork, DuctNetwork). The union of the
    // three is the full physical system.
    private static bool TrySelectSystemMembers(
        Document document,
        ParametersSelectSpec select,
        CancellationToken cancellationToken,
        out HashSet<long> memberIds,
        out string? error)
    {
        memberIds = new HashSet<long>();
        error = null;
        var systemName = select.SystemName!.Trim();
        foreach (var element in new FilteredElementCollector(document)
                     .OfClass(typeof(MEPSystem))
                     .WhereElementIsNotElementType())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (element is not MEPSystem system)
                continue;
            if (!string.Equals(system.Name ?? string.Empty, systemName, StringComparison.Ordinal))
                continue;
            if (!MatchesSystemDomain(system, select.SystemDomain))
                continue;
            AddSystemMemberIds(system, memberIds);
        }

        if (memberIds.Count > 0)
            return true;
        error = "No MEP system named '" + systemName + "'" +
                (string.IsNullOrWhiteSpace(select.SystemDomain)
                    ? string.Empty
                    : " in domain '" + select.SystemDomain + "'") +
                " was found in the document. [Action: call list_mep_systems to read the exact system names]";
        return false;
    }

    private static bool MatchesSystemDomain(MEPSystem system, string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return true;
        var actual = system switch
        {
            PipingSystem => "piping",
            MechanicalSystem => "mechanical",
            ElectricalSystem => "electrical",
            _ => "other"
        };
        return string.Equals(actual, domain, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddSystemMemberIds(MEPSystem system, HashSet<long> memberIds)
    {
        // ElementSet iterates ELEMENTS, not ids (proven by an integration-test
        // InvalidCastException: "Unable to cast 'Pipe' to 'ElementId'").
        if (system.Elements is not null)
            foreach (var member in system.Elements)
                if (member is Element element)
                    memberIds.Add(element.Id.GetValue());
        if (system.BaseEquipment is { } equipment)
            memberIds.Add(equipment.Id.GetValue());
        if (system is PipingSystem piping && piping.PipingNetwork is not null)
            foreach (var member in piping.PipingNetwork)
                if (member is Element element)
                    memberIds.Add(element.Id.GetValue());
        if (system is MechanicalSystem mechanical && mechanical.DuctNetwork is not null)
            foreach (var member in mechanical.DuctNetwork)
                if (member is Element element)
                    memberIds.Add(element.Id.GetValue());
    }

    /// <summary>
    /// Recursively adds nested sub-components (shared nested family instances)
    /// of every selected element. GetSubComponentIds lives on FamilyInstance and
    /// walks one level only, so nested-in-nested needs the frontier loop.
    /// </summary>
    private static void ExpandWithSubComponents(
        Document document,
        List<Element> elements,
        int maxCount,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<long>();
        foreach (var element in elements)
            seen.Add(element.Id.GetValue());
        var added = 0;
        var frontier = new List<ElementId>();
        foreach (var element in elements)
            frontier.Add(element.Id);
        for (var depth = 0; depth < MaxSubComponentDepth && frontier.Count > 0; depth++)
        {
            var next = new List<ElementId>();
            foreach (var parentId in frontier)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (document.GetElement(parentId) is not FamilyInstance parent)
                    continue;
                foreach (var subId in parent.GetSubComponentIds())
                {
                    if (subId is null || !seen.Add(subId.GetValue()))
                        continue;
                    var sub = document.GetElement(subId);
                    if (sub is null || sub is ElementType)
                        continue;
                    if (elements.Count >= maxCount)
                    {
                        warnings.Add("includeSubComponents stopped at the selection cap; " +
                                     "narrow the selector or raise limit");
                        if (added > 0)
                            warnings.Add("includeSubComponents added " + added + " nested sub-component(s) so far");
                        return;
                    }

                    elements.Add(sub);
                    added++;
                    next.Add(subId);
                }
            }

            frontier = next;
        }

        if (added > 0)
            warnings.Add("includeSubComponents added " + added + " nested sub-component(s)");
    }

    private static List<Element> Select(
        JobActionContext context,
        ParametersSelectSpec select,
        List<ElementId> categoryIds,
        HashSet<long>? systemMemberIds,
        int maxCount,
        bool isTypeScope,
        List<string> warnings)
    {
        var document = context.Document;
        var levels = new HashSet<long>(select.LevelIds ?? new List<long>());
        var categories = new HashSet<long>(categoryIds.ConvertAll(id => id.GetValue()));
        var result = new List<Element>();
        if (select.ElementIds is { Count: > 0 })
        {
            var skipped = 0;
            var outsideSystem = 0;
            foreach (var id in new HashSet<long>(select.ElementIds))
            {
                if (systemMemberIds is not null && !systemMemberIds.Contains(id))
                {
                    outsideSystem++;
                    continue;
                }

                var element = document.GetElement(ElementIdCompat.Create(id));
                // При scope=type допускаем прямую передачу ElementType.Id в elementIds (как в инструменте set_parameters).
                var rejectedKind = element is null || (!isTypeScope && element is ElementType);
                if (rejectedKind || !Matches(document, element!, select, levels, categories))
                {
                    skipped++;
                    continue;
                }
                result.Add(element!);
                if (result.Count >= maxCount)
                    break;
            }
            if (skipped > 0)
                warnings.Add(skipped + (isTypeScope
                    ? " explicit element/type id(s) are missing or filtered out; skipped"
                    : " explicit element id(s) are missing or point to a type; skipped"));
            if (outsideSystem > 0)
                warnings.Add(outsideSystem + " explicit element id(s) are not members of system '" +
                             select.SystemName!.Trim() + "'; skipped");
            return result;
        }
        // При scope=type и явном списке typeIds (без фильтров экземпляров) выбираем сами ElementType напрямую:
        // это даёт ровно 1 юнит на типоразмер вместо тысяч экземпляров и не падает на неразмещённых типах.
        if (isTypeScope
            && select.TypeIds is { Count: > 0 }
            && systemMemberIds is null
            && levels.Count == 0
            && select.IncludeSubComponents != true
            && (select.Conditions is null || select.Conditions.Count == 0 || select.IncludeTypeParameters == true))
        {
            var skippedTypes = 0;
            foreach (var id in new HashSet<long>(select.TypeIds))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (document.GetElement(ElementIdCompat.Create(id)) is not ElementType elementType
                    || !Matches(document, elementType, select, levels, categories))
                {
                    skippedTypes++;
                    continue;
                }

                result.Add(elementType);
                if (result.Count >= maxCount)
                    break;
            }
            if (skippedTypes > 0)
                warnings.Add(skippedTypes + " explicit typeId(s) are missing or filtered out; skipped");
            return result;
        }
        if (systemMemberIds is not null)
        {
            var scanned = 0;
            var seenTypes = isTypeScope ? new HashSet<long>() : null;
            var matchedInstances = 0;
            foreach (var id in systemMemberIds)
            {
                if (++scanned % 500 == 0)
                    context.CancellationToken.ThrowIfCancellationRequested();
                var element = document.GetElement(ElementIdCompat.Create(id));
                if (element is null || element is ElementType ||
                    !Matches(document, element, select, levels, categories))
                    continue;

                if (isTypeScope)
                {
                    matchedInstances++;
                    if (CollectUniqueTypes(document, element, select.IncludeSubComponents == true, seenTypes!, result, maxCount, context.CancellationToken))
                        break;
                    continue;
                }

                result.Add(element);
                if (result.Count >= maxCount)
                    break;
            }
            AppendTypeDeduplicationWarning(isTypeScope, matchedInstances, result.Count, warnings);
            return result;
        }
        FilteredElementCollector collector = new FilteredElementCollector(document);
        collector = collector.WhereElementIsNotElementType();
        if (categories.Count > 0)
            collector = collector.WherePasses(new ElementMulticategoryFilter(categoryIds));
        if (!string.IsNullOrWhiteSpace(select.FamilyName) || select.FamilyNames is { Count: > 0 })
            collector = collector.OfClass(typeof(FamilyInstance));
        var scannedAll = 0;
        var seenCollectorTypes = isTypeScope ? new HashSet<long>() : null;
        var matchedCollectorInstances = 0;
        foreach (var element in collector)
        {
            if (++scannedAll % 500 == 0)
                context.CancellationToken.ThrowIfCancellationRequested();
            if (!Matches(document, element, select, levels, categories))
                continue;

            if (isTypeScope)
            {
                matchedCollectorInstances++;
                if (CollectUniqueTypes(document, element, select.IncludeSubComponents == true, seenCollectorTypes!, result, maxCount, context.CancellationToken))
                    break;
                continue;
            }

            result.Add(element);
            if (result.Count >= maxCount)
                break;
        }
        AppendTypeDeduplicationWarning(isTypeScope, matchedCollectorInstances, result.Count, warnings);
        return result;
    }

    /// <summary>
    /// При <c>scope=type</c> преобразует найденный экземпляр (и при необходимости его вложенные
    /// общие субкомпоненты) в уникальные <see cref="ElementType"/>, чтобы типовая джоба не упиралась
    /// в лимит по тысячам экземпляров и не создавала дублирующих юнитов на один тип.
    /// Возвращает <c>true</c>, если достигнут предел <paramref name="maxCount"/>.
    /// </summary>
    private static bool CollectUniqueTypes(
        Document document,
        Element element,
        bool includeSubComponents,
        HashSet<long> seenTypes,
        List<Element> result,
        int maxCount,
        CancellationToken cancellationToken)
    {
        if (TryAddUniqueType(document, element, seenTypes, result, maxCount))
            return true;

        if (!includeSubComponents || element is not FamilyInstance rootInstance)
            return false;

        var visitedInstances = new HashSet<long> { rootInstance.Id.GetValue() };
        var frontier = new List<FamilyInstance> { rootInstance };
        for (var depth = 0; depth < MaxSubComponentDepth && frontier.Count > 0; depth++)
        {
            var next = new List<FamilyInstance>();
            foreach (var parent in frontier)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var subId in parent.GetSubComponentIds())
                {
                    if (subId is null || !visitedInstances.Add(subId.GetValue()))
                        continue;
                    var sub = document.GetElement(subId);
                    if (sub is null || sub is ElementType)
                        continue;
                    if (TryAddUniqueType(document, sub, seenTypes, result, maxCount))
                        return true;
                    if (sub is FamilyInstance subInstance)
                        next.Add(subInstance);
                }
            }

            frontier = next;
        }

        return false;
    }

    /// <summary>Добавляет <see cref="ElementType"/> элемента в выборку, если этот тип ещё не встречался.</summary>
    private static bool TryAddUniqueType(
        Document document,
        Element element,
        HashSet<long> seenTypes,
        List<Element> result,
        int maxCount)
    {
        var typeId = element is ElementType ? element.Id : element.GetTypeId();
        if (typeId == ElementId.InvalidElementId || !seenTypes.Add(typeId.GetValue()))
            return false;

        if (document.GetElement(typeId) is not ElementType elementType)
            return false;

        result.Add(elementType);
        return result.Count >= maxCount;
    }

    /// <summary>Добавляет информационное предупреждение при схлопывании множества экземпляров в уникальные типы.</summary>
    private static void AppendTypeDeduplicationWarning(
        bool isTypeScope,
        int matchedInstances,
        int uniqueTypes,
        List<string> warnings)
    {
        if (isTypeScope && matchedInstances > uniqueTypes && uniqueTypes > 0)
        {
            warnings.Add(
                "scope=type: deduplicated " + matchedInstances +
                " placed element(s) into " + uniqueTypes + " unique type(s)");
        }
    }

    private static bool Matches(
        Document document,
        Element element,
        ParametersSelectSpec select,
        HashSet<long> levelIds,
        HashSet<long> categoryIds)
    {
        var categoryId = element.Category?.Id;
        if (categoryIds.Count > 0 && (categoryId is null || !categoryIds.Contains(categoryId.GetValue())))
            return false;
        if (levelIds.Count > 0 && !MatchesLevel(element, levelIds))
            return false;
        if (select.TypeIds is { Count: > 0 })
        {
            var typeId = element is ElementType ? element.Id : element.GetTypeId();
            if (typeId == ElementId.InvalidElementId || !select.TypeIds.Contains(typeId.GetValue()))
                return false;
        }

        var (familyName, typeName) = ReadFamilyAndType(document, element);
        if (!string.IsNullOrWhiteSpace(select.FamilyName) &&
            !string.Equals(familyName, select.FamilyName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (select.FamilyNames is { Count: > 0 } &&
            (familyName is null || !select.FamilyNames.Contains(familyName, StringComparer.OrdinalIgnoreCase)))
            return false;
        if (!string.IsNullOrWhiteSpace(select.TypeName) &&
            !string.Equals(typeName, select.TypeName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(select.NameContains) &&
            (element.Name ?? string.Empty).IndexOf(select.NameContains!, StringComparison.OrdinalIgnoreCase) < 0 &&
            (typeName ?? string.Empty).IndexOf(select.NameContains!, StringComparison.OrdinalIgnoreCase) < 0)
            return false;
        return MatchesConditions(document, element, select);
    }

    private static bool MatchesConditions(
        Document document,
        Element element,
        ParametersSelectSpec select)
    {
        if (select.Conditions is not { Count: > 0 })
            return true;

        var requireAll = select.Logic != QueryLogic.Or;
        foreach (var condition in select.Conditions)
        {
            var parameter = AgentParameterResolver.Find(
                document,
                element,
                condition.Parameter,
                select.IncludeTypeParameters ?? false);
            var matches = parameter is not null &&
                          AgentParameterValue.Matches(document, parameter, condition);

            if (requireAll && !matches)
                return false;
            if (!requireAll && matches)
                return true;
        }

        return requireAll;
    }

    private static bool MatchesLevel(Element element, HashSet<long> levelIds)
    {
        var levelId = element.LevelId;
        if (levelId == ElementId.InvalidElementId)
        {
            var parameter = element.get_Parameter(BuiltInParameter.LEVEL_PARAM);
            if (parameter is { StorageType: StorageType.ElementId } && parameter.HasValue)
                levelId = parameter.AsElementId();
        }
        return levelId != ElementId.InvalidElementId && levelIds.Contains(levelId.GetValue());
    }

    /// <summary>
    /// Формирует однозначную читаемую метку юнита с идентификатором и именем элемента/типоразмера,
    /// чтобы в отчётах и диагностике ошибок было сразу видно, какой именно элемент не записался.
    /// </summary>
    private static string FormatUnitLabel(
        Document document,
        Element element,
        string scope,
        string parameterName,
        string targetText)
    {
        const int maxNameLength = 60;
        var (family, type) = ReadFamilyAndType(document, element);
        var namePart = !string.IsNullOrWhiteSpace(family)
                       && !string.IsNullOrWhiteSpace(type)
                       && !string.Equals(family, type, StringComparison.OrdinalIgnoreCase)
            ? family + ": " + type
            : !string.IsNullOrWhiteSpace(type)
                ? type!
                : !string.IsNullOrWhiteSpace(family)
                    ? family!
                    : element.Name ?? string.Empty;

        if (namePart.Length > maxNameLength)
            namePart = namePart.Substring(0, maxNameLength - 1) + "…";

        var idPart = "#" + element.Id.GetValue();
        var targetPart = string.IsNullOrWhiteSpace(namePart)
            ? idPart
            : idPart + " (" + namePart + ")";
        return scope + " " + targetPart + " " + parameterName + " = " + targetText;
    }

    private static (string? Family, string? Type) ReadFamilyAndType(Document document, Element element)
    {
        if (element is ElementType elementType)
            return (elementType.FamilyName, elementType.Name);
        if (element is FamilyInstance instance)
            return (instance.Symbol?.Family?.Name, instance.Symbol?.Name);
        var typeId = element.GetTypeId();
        return typeId == ElementId.InvalidElementId
            ? (null, null)
            : (null, document.GetElement(typeId)?.Name);
    }

    /// <summary>categoryNames plus its plural alias categories, without duplicates (S.46, #531).</summary>
    private static IEnumerable<string> EnumerateCategoryNames(ParametersSelectSpec select)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in new[] { select.CategoryNames, select.Categories })
        foreach (var name in list ?? new List<string>())
        {
            if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                yield return name;
        }
    }

    private static bool TryResolveCategories(
        Document document,
        ParametersSelectSpec select,
        out List<ElementId> categoryIds,
        out string? error)
    {
        var resolved = new List<ElementId>();
        categoryIds = resolved;
        error = null;
        var seen = new HashSet<long>();
        var unknown = new List<string>();
        void Add(ElementId id)
        {
            if (seen.Add(id.GetValue()))
                resolved.Add(id);
        }
        try
        {
            foreach (var id in select.CategoryIds ?? new List<long>())
                Add(ElementIdCompat.Create(id));
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message;
            return false;
        }
        foreach (var name in EnumerateCategoryNames(select))
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;
            if (Enum.TryParse<BuiltInCategory>(name, true, out var builtIn))
            {
                Add(new ElementId(builtIn));
                continue;
            }
            var match = document.Settings.Categories
                .Cast<Category>()
                .FirstOrDefault(category => string.Equals(category.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
                unknown.Add(name);
            else
                Add(match.Id);
        }
        if (unknown.Count == 0)
            return true;
        error = "Unknown category name(s): " + string.Join(", ", unknown) + " " +
                Hint("pass a BuiltInCategory id (OST_...) or an exact category name from the model");
        return false;
    }
}
