using System.Text;
using System.Text.RegularExpressions;

namespace SmartCon.Core.Services.Agent;

/// <summary>
/// Rewrites parameter references inside a Revit family formula from the
/// source names of a mapping list to their target names (live v18: a
/// shared-parameter migration needs the customer's parameters driven by the
/// SAME formulas as the originals — plain mode=formula copies the formula
/// verbatim and keeps the duplicates chained to the parameters that a later
/// stage removes).
/// <para>
/// Mechanics that make the rewrite safe: quoted literals ("шт.", size_lookup
/// column names) are never touched; replacements are applied longest-first so
/// «Наименование краткое» is not eaten by «Наименование»; identifier
/// boundaries are respected («X2» is not hit by a «X» rule); matching is
/// case-insensitive the same way Revit resolves parameter names.
/// </para>
/// <para>
/// Square brackets are Revit's OFFICIAL escape for names that contain
/// operator characters (Autodesk "Parameter Name Limitations": a parameter
/// "can still be called upon in a formula ... by encapsulating the name in
/// brackets", e.g. [ARCH - Occupancy]; Revit itself adds them on rename).
/// Names cannot contain brackets (never-allowed characters), so a bracketed
/// token is never ambiguous. References whose name parses as arithmetic
/// (hyphen, plus, slash...) are therefore wrapped instead of rejected (live
/// v18 wave 10: the rejection dropped whole parameters while units stayed
/// "done").
/// </para>
/// </summary>
public static class AgentFormulaRepointer
{
    /// <summary>Names made only of letters, digits, underscores and spaces
    /// parse as plain identifiers; anything else (hyphen, plus, slash,
    /// percent...) is read as arithmetic unless bracketed.</summary>
    private static readonly Regex PlainName = new(
        @"^[\p{L}\p{N}_ ]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>True when a formula must reference this name as
    /// <c>[name]</c> — Revit's documented escape for operator characters
    /// (Autodesk "Parameter Name Limitations").</summary>
    public static bool RequiresFormulaBrackets(string name) =>
        !string.IsNullOrEmpty(name) && !PlainName.IsMatch(name);
    /// <summary>
    /// Переписывает ссылки на исходные параметры в формуле семейства на имена целевых параметров.
    /// Выполняет единый проход longest-first с учётом всех известных имён параметров семейства
    /// (<paramref name="knownParameterNames"/>), чтобы более короткий маппинг (например «Количество»)
    /// не переписывал префикс более длинного незамапленного параметра с пробелом (например «Количество фаз»).
    /// Целевые имена с операторами/дефисами автоматически оборачиваются в <c>[квадратные скобки]</c>.
    /// </summary>
    public static string Repoint(
        string formula,
        IReadOnlyList<KeyValuePair<string, string>> replacements,
        out IReadOnlyList<string> replaced,
        IReadOnlyList<string>? knownParameterNames = null)
    {
        replaced = Array.Empty<string>();
        if (string.IsNullOrEmpty(formula) || replacements.Count == 0)
        {
            return formula;
        }

        // Собираем карту замен (при дубликатах по регистру побеждает первая пара) и все известные имена параметров семейства.
        var replacementMap = new Dictionary<string, KeyValuePair<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in replacements)
        {
            if (pair.Key.Length == 0 || pair.Key.Contains('"'))
                continue;
            if (!replacementMap.ContainsKey(pair.Key))
                replacementMap[pair.Key] = pair;
        }

        if (replacementMap.Count == 0)
            return formula;

        var allTokens = new HashSet<string>(replacementMap.Keys, StringComparer.OrdinalIgnoreCase);
        if (knownParameterNames is not null)
        {
            foreach (var known in knownParameterNames)
            {
                if (!string.IsNullOrEmpty(known) && !known.Contains('"'))
                    allTokens.Add(known);
            }
        }

        // Единый regex с сортировкой токенов по убыванию длины гарантирует:
        // 1) более длинное незамапленное имя параметра семейства (с пробелами/дефисами) съедается целиком и не повреждается;
        // 2) уже подставленная цель не подвергается повторной перезаписи.
        var orderedTokens = allTokens
            .OrderByDescending(token => token.Length)
            .Select(Regex.Escape);
        var pattern = @"(?<![\p{L}\p{N}_])(?:" + string.Join("|", orderedTokens) + @")(?![\p{L}\p{N}_])";
        var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var segments = SplitByQuotes(formula);
        var applied = new List<string>();
        var builder = new StringBuilder(formula.Length);
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            if (index % 2 == 1)
            {
                // Литерал в кавычках (текстовое значение или имя столбца size_lookup) — не ссылка на параметр.
                builder.Append('"').Append(segment).Append('"');
                continue;
            }

            var rewritten = regex.Replace(segment, match =>
            {
                if (!replacementMap.TryGetValue(match.Value, out var pair))
                {
                    // Совпало более длинное незамапленное имя параметра семейства — оставляем нетронутым.
                    return match.Value;
                }

                if (!applied.Contains(pair.Key, StringComparer.Ordinal))
                    applied.Add(pair.Key);

                var end = match.Index + match.Length;
                var bracketed = match.Index > 0 && segment[match.Index - 1] == '['
                                && end < segment.Length && segment[end] == ']';
                return bracketed || !RequiresFormulaBrackets(pair.Value)
                    ? pair.Value
                    : "[" + pair.Value + "]";
            });

            builder.Append(rewritten);
        }

        replaced = applied;
        return builder.ToString();
    }

    /// <summary>
    /// Wraps every unbracketed reference to a bracket-requiring name in
    /// <c>[name]</c> (Autodesk's documented escape — see the class summary).
    /// Already-bracketed and quoted-literal occurrences are left alone. The
    /// <paramref name="wrapped"/> output lists the names that were actually
    /// wrapped, for honest preview warnings.
    /// </summary>
    public static string WrapBracketedReferences(
        string formula,
        IReadOnlyList<string> names,
        out IReadOnlyList<string> wrapped)
    {
        wrapped = Array.Empty<string>();
        if (string.IsNullOrEmpty(formula) || names.Count == 0)
        {
            return formula;
        }

        var ordered = names
            .Where(RequiresFormulaBrackets)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(name => name.Length)
            .ToList();

        var segments = SplitByQuotes(formula);
        var wrappedNames = new List<string>();
        var builder = new StringBuilder(formula.Length);
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            if (index % 2 == 1)
            {
                builder.Append('"').Append(segment).Append('"');
                continue;
            }

            foreach (var name in ordered)
            {
                var next = ReplaceIdentifier(segment, name, name);
                if (!string.Equals(next, segment, StringComparison.Ordinal))
                {
                    segment = next;
                    if (!wrappedNames.Contains(name, StringComparer.Ordinal))
                    {
                        wrappedNames.Add(name);
                    }
                }
            }

            builder.Append(segment);
        }

        wrapped = wrappedNames;
        return builder.ToString();
    }

    /// <summary>
    /// The ×1/÷1 unit trick (Autodesk: "the easiest way to neutralize a unit
    /// is by dividing by 1"; explicit constants are best practice because a
    /// bare 1 makes Revit guess the units). Stripping: a dimensioned formula
    /// wrapped as "(F) / 1 mm" becomes a bare number (of millimetres). Adding:
    /// a bare number wrapped as "(F) * 1 mm" becomes a length.
    /// </summary>
    public static string WrapWithUnit(string formula, string unit, bool addUnits) =>
        addUnits
            ? "(" + formula + ") * 1 " + unit
            : "(" + formula + ") / 1 " + unit;

    /// <summary>
    /// True when <paramref name="formula"/> references the identifier
    /// <paramref name="name"/> (word-boundary match, case-insensitive — the
    /// way Revit resolves parameter names). Quoted literals are data, never
    /// references: a size_lookup column name inside quotes must not trip the
    /// reference checks even when it collides with a hyphenated parameter
    /// name (live v18 wave 8 — five families fell back to static snapshots
    /// because the quoted column literal matched its parameter name). A
    /// bracketed reference <c>[name]</c> counts: brackets are the escape for
    /// operator characters, not a different name. Used by the bridge
    /// warnings and the formula-hostility pre-gates (material/yesno/integer
    /// parameters take no formulas at all).
    /// </summary>
    public static bool ReferencesParameter(string formula, string name)
    {
        if (string.IsNullOrWhiteSpace(formula) || string.IsNullOrWhiteSpace(name))
            return false;

        var segments = SplitByQuotes(formula);
        var pattern = @"(?<![\p{L}\p{N}_])" + Regex.Escape(name) + @"(?![\p{L}\p{N}_])";
        for (var index = 0; index < segments.Count; index += 2)
        {
            // Odd segments are quoted literals (text values, size_lookup
            // column names): out-of-quotes segments only, same rule as Repoint.
            if (Regex.IsMatch(
                    segments[index], pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A unit constant a formula can carry: mm, m2, kg, MPa, °C…</summary>
    public static bool IsValidUnitToken(string unit) =>
        !string.IsNullOrWhiteSpace(unit)
        && unit.Length <= 8
        && Regex.IsMatch(unit, @"^[\p{L}\p{N}°]+$", RegexOptions.CultureInvariant);

    /// <summary>Replaces identifier occurrences of <paramref name="name"/> in
    /// one out-of-quotes segment with <paramref name="replacementName"/>. A
    /// reference already wrapped in brackets keeps the brackets (only the
    /// inner name is swapped); a bare reference whose replacement requires
    /// brackets is emitted as <c>[replacementName]</c> — the Autodesk escape,
    /// and a literal return value (no Regex substitution escapes like
    /// <c>$</c> ever apply to names).</summary>
    private static string ReplaceIdentifier(string segment, string name, string replacementName)
    {
        var pattern = @"(?<![\p{L}\p{N}_])" + Regex.Escape(name) + @"(?![\p{L}\p{N}_])";
        return Regex.Replace(
            segment,
            pattern,
            match =>
            {
                var end = match.Index + match.Length;
                var bracketed = match.Index > 0 && segment[match.Index - 1] == '['
                                && end < segment.Length && segment[end] == ']';
                return bracketed || !RequiresFormulaBrackets(replacementName)
                    ? replacementName
                    : "[" + replacementName + "]";
            },
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>Splits the formula into out-of-quotes (even index) and quoted
    /// literal (odd index) segments.</summary>
    private static List<string> SplitByQuotes(string formula)
    {
        var segments = new List<string>();
        var start = 0;
        for (var index = 0; index < formula.Length; index++)
        {
            if (formula[index] != '"')
            {
                continue;
            }

            segments.Add(formula.Substring(start, index - start));
            start = index + 1;
        }

        segments.Add(formula.Substring(start));
        return segments;
    }
}
