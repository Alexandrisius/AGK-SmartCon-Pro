using Autodesk.Revit.DB;

namespace SmartCon.Revit.Agent.Query;

/// <summary>
/// Читает значение проектного или общего параметра раздела вида (категория «Виды»;
/// поиск ведётся по приоритетному списку имён, без привязки к <c>BuiltInParameter</c>).
/// Используется как поле <c>section</c> в карточках <c>list_views</c> и селекторах write-инструментов.
/// </summary>
internal static class AgentViewSection
{
    /// <summary>Основное имя параметра раздела вида, ожидаемое шаблоном SmartCon.</summary>
    internal const string ParameterName = "Раздел";

    /// <summary>Основные точные имена параметров раздела вида в порядке приоритета.</summary>
    private static readonly string[] CandidateParameterNames =
    {
        ParameterName,
        "Раздел проекта",
        "Section"
    };

    /// <summary>
    /// Возвращает обрезанное строковое значение параметра раздела вида или <c>null</c>,
    /// если ни один из поддерживаемых параметров раздела не найден либо значение пустое.
    /// </summary>
    internal static string? ReadValue(View view) =>
        TryRead(view, out var value) ? value : null;

    /// <summary>
    /// Возвращает <c>true</c>, если на виде найден параметр раздела (в том числе с пустым значением);
    /// в <paramref name="value"/> записывается непустое значение или <c>null</c>.
    /// </summary>
    internal static bool TryRead(View view, out string? value)
    {
        value = null;
        var parameter = FindParameter(view);
        if (parameter is null)
            return false;

        if (parameter.HasValue)
        {
            var raw = parameter.AsString() ?? parameter.AsValueString();
            if (!string.IsNullOrWhiteSpace(raw))
                value = raw.Trim();
        }

        return true;
    }

    /// <summary>
    /// Возвращает приоритет имени параметра раздела (0 — высший, -1 — не является параметром раздела).
    /// Сначала проверяются точные имена («Раздел», «Раздел проекта», «Section»), затем
    /// префиксные штамп-параметры вида («* Раздел проекта» / «*_Раздел проекта»).
    /// </summary>
    internal static int GetCandidatePriority(string? parameterName)
    {
        if (string.IsNullOrWhiteSpace(parameterName))
            return -1;

        var trimmed = parameterName!.Trim();
        for (var i = 0; i < CandidateParameterNames.Length; i++)
        {
            if (string.Equals(trimmed, CandidateParameterNames[i], StringComparison.OrdinalIgnoreCase))
                return i;
        }

        if (trimmed.EndsWith(" Раздел проекта", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("_Раздел проекта", StringComparison.OrdinalIgnoreCase))
        {
            return CandidateParameterNames.Length;
        }

        return -1;
    }

    /// <summary>
    /// Сравнивает двух кандидатов параметров раздела: заполненное значение всегда важнее пустого,
    /// затем меньший индекс приоритета, затем алфавитный порядок имени для детерминизма.
    /// </summary>
    internal static bool IsBetterCandidate(
        int candidatePriority,
        string? candidateName,
        bool candidateHasValue,
        int bestPriority,
        string? bestName,
        bool bestHasValue)
    {
        if (candidatePriority < 0)
            return false;

        if (bestPriority < 0)
            return true;

        if (candidateHasValue != bestHasValue)
            return candidateHasValue;

        if (candidatePriority != bestPriority)
            return candidatePriority < bestPriority;

        return StringComparer.OrdinalIgnoreCase.Compare(candidateName, bestName) < 0;
    }

    /// <summary>За один проход по параметрам вида выбирает оптимальный параметр раздела (предпочитая заполненный).</summary>
    private static Parameter? FindParameter(View view)
    {
        Parameter? bestMatch = null;
        var bestPriority = -1;
        string? bestName = null;
        var bestHasValue = false;

        try
        {
            foreach (Parameter parameter in view.Parameters)
            {
                var name = parameter.Definition?.Name;
                var priority = GetCandidatePriority(name);
                if (priority < 0)
                    continue;

                var hasValue = false;
                if (parameter.HasValue)
                {
                    var raw = parameter.AsString() ?? parameter.AsValueString();
                    hasValue = !string.IsNullOrWhiteSpace(raw);
                }

                if (!IsBetterCandidate(
                        priority, name, hasValue, bestPriority, bestName, bestHasValue))
                {
                    continue;
                }

                bestMatch = parameter;
                bestPriority = priority;
                bestName = name;
                bestHasValue = hasValue;
                if (bestPriority == 0 && bestHasValue)
                    return bestMatch;
            }
        }
        catch (Exception)
        {
            // Повреждённое определение одного параметра не должно ломать выборку и просмотр видов.
        }

        return bestMatch;
    }
}
