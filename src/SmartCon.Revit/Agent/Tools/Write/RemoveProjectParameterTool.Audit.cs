using Autodesk.Revit.DB;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent;
using SmartCon.Revit.Agent.Tools.Project;

namespace SmartCon.Revit.Agent.Tools.Write;

/// <summary>
/// Часть аудита использования удаляемого параметра проекта: подсчёт элементов и непустых значений,
/// поиск спецификаций и фильтров видов, зависящих от параметра (#260).
/// </summary>
public sealed partial class RemoveProjectParameterTool
{
    private static int CountElements(
        Document doc,
        IReadOnlyList<string> categories,
        CancellationToken ct)
    {
        var total = 0;
        foreach (var categoryName in categories)
        {
            ct.ThrowIfCancellationRequested();
            var category = CategoryOfName(doc, categoryName);
            if (category is null)
                continue;

            total += new FilteredElementCollector(doc)
                .WhereElementIsNotElementType()
                .OfCategoryId(category.Id)
                .GetElementCount();
        }

        return total;
    }

    /// <summary>
    /// Подсчитывает непустые значения параметра на владельцах привязки (типах или экземплярах)
    /// с ограничением числа сканируемых элементов, чтобы не блокировать большие модели.
    /// </summary>
    private static int CountNonEmptyValues(
        Document doc,
        AgentProjectParameterReader.ProjectParameterRow row,
        CancellationToken ct,
        out int scanned,
        out bool truncated)
    {
        scanned = 0;
        truncated = false;
        var nonEmpty = 0;
        var typeBinding = string.Equals(row.BindingType, "type", StringComparison.OrdinalIgnoreCase);

        foreach (var categoryName in row.Categories)
        {
            ct.ThrowIfCancellationRequested();
            var category = CategoryOfName(doc, categoryName);
            if (category is null)
                continue;

            var collector = new FilteredElementCollector(doc)
                .OfCategoryId(category.Id);
            collector = typeBinding
                ? collector.WhereElementIsElementType()
                : collector.WhereElementIsNotElementType();

            foreach (var element in collector)
            {
                if (scanned >= MaxValueScanElements)
                {
                    truncated = true;
                    return nonEmpty;
                }

                scanned++;
                if (HasNonEmptyValue(element, row))
                    nonEmpty++;
            }
        }

        return nonEmpty;
    }

    private static bool HasNonEmptyValue(
        Element element,
        AgentProjectParameterReader.ProjectParameterRow row)
    {
        try
        {
            foreach (Parameter parameter in element.Parameters)
            {
                var parameterName = parameter.Definition?.Name;
                if (parameterName is null
                    || !string.Equals(parameterName, row.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (row.Guid is not null && parameter.IsShared && parameter.GUID != row.Guid.Value)
                    continue;

                if (!parameter.HasValue)
                    continue;

                var text = parameter.AsValueString() ?? parameter.AsString();
                return !string.IsNullOrWhiteSpace(text);
            }
        }
        catch (Exception)
        {
            // Пропускаем нечитаемый элемент, чтобы не сорвать аудит всей привязки.
        }

        return false;
    }

    private static List<string> FindSchedulesUsing(
        Document doc,
        AgentProjectParameterReader.ProjectParameterRow row)
    {
        var names = new List<string>();
        try
        {
            foreach (var element in new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)))
            {
                if (element is not ViewSchedule schedule || schedule.IsTemplate)
                    continue;

                var definition = schedule.Definition;
                for (var index = 0; index < definition.GetFieldCount(); index++)
                {
                    ScheduleField? field;
                    try
                    {
                        field = definition.GetField(index);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (field is null)
                        continue;

                    // Матчим поля спецификаций строго по ParameterId == DefinitionId (без ColumnHeading, который даёт ложные binding_in_use).
                    var parameterId = field.ParameterId;
                    var byId = parameterId is not null
                               && parameterId != ElementId.InvalidElementId
                               && parameterId.GetValue() == row.DefinitionId;
                    if (!byId)
                        continue;

                    AddUsageName(names, schedule.Name);
                    break;
                }
            }
        }
        catch (Exception)
        {
            // Возвращаем уже найденные спецификации.
        }

        return names;
    }

    private static List<string> FindFiltersUsing(
        Document doc,
        AgentProjectParameterReader.ProjectParameterRow row)
    {
        var names = new List<string>();
        try
        {
            foreach (var element in new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)))
            {
                if (element is not ParameterFilterElement filter)
                    continue;

                if (FilterUsesParameter(filter.GetElementFilter(), doc, row))
                    AddUsageName(names, filter.Name);
            }
        }
        catch (Exception)
        {
            // Возвращаем уже найденные фильтры.
        }

        return names;
    }

    private static void AddUsageName(List<string> names, string name)
    {
        if (names.Count < MaxUsageNames)
        {
            names.Add(name);
            return;
        }

        const string more = "(+more)";
        if (!names.Contains(more))
            names.Add(more);
    }

    private static bool FilterUsesParameter(
        ElementFilter? filter,
        Document doc,
        AgentProjectParameterReader.ProjectParameterRow row)
    {
        if (filter is null)
            return false;

        if (filter is ElementLogicalFilter logical)
        {
            foreach (var child in logical.GetFilters())
            {
                if (FilterUsesParameter(child, doc, row))
                    return true;
            }

            return false;
        }

        if (filter is not ElementParameterFilter parameterFilter)
            return false;

        foreach (var rule in parameterFilter.GetRules())
        {
            try
            {
                var parameterId = rule.GetRuleParameter();
                if (parameterId is null || parameterId == ElementId.InvalidElementId)
                    continue;

                if (parameterId.GetValue() == row.DefinitionId)
                    return true;

                // Для общих параметров дополнительно сверяем по GUID, но не матчим чужой ParameterElement только по совпадению имени.
                if (row.Guid.HasValue
                    && doc.GetElement(parameterId) is SharedParameterElement sharedRule
                    && sharedRule.GuidValue == row.Guid.Value)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // Пропускаем нечитаемые правила.
            }
        }

        return false;
    }
}
