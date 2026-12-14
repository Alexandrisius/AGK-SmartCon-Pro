using SmartCon.Core.Services.Agent;
using Xunit;

namespace SmartCon.Tests.Agent.Services;

/// <summary>
/// The string logic behind map_family_parameters mode=formula_repointed:
/// the ФОП-migration re-authors formulas over the TARGET parameter names
/// instead of chaining duplicates to the sources that get deleted later.
/// </summary>
public sealed class AgentFormulaRepointerTests
{
    private static readonly KeyValuePair<string, string>[] Pairs =
    {
        new("ADSK_Марка", "KRTRS_Марка"),
        new("ADSK_Наименование", "KRTRS_Наименование"),
        new("ADSK_Наименование краткое", "KRTRS_Наименование краткое"),
        new("ADSK_Диаметр условный", "KRTRS_Диаметр условный"),
    };

    [Fact]
    public void Repoint_ReplacesParameterReferences()
    {
        var result = AgentFormulaRepointer.Repoint(
            "if(ADSK_Марка = \"ГОСТ\", ADSK_Наименование краткое, ADSK_Наименование)",
            Pairs,
            out var replaced);

        Assert.DoesNotContain("ADSK_", result);
        Assert.Contains("KRTRS_Марка", result);
        Assert.Contains("KRTRS_Наименование краткое", result);
        Assert.Contains("KRTRS_Наименование)", result);
        // Quoted literals are data: a size_lookup column or text value keeps
        // its original spelling even when it collides with a parameter name.
        Assert.Contains("\"ГОСТ\"", result);
        Assert.Equal(3, replaced.Count);
    }

    [Fact]
    public void Repoint_LongestNameWinsOverItsPrefix()
    {
        var result = AgentFormulaRepointer.Repoint(
            "ADSK_Наименование краткое + \" - \" + ADSK_Наименование",
            Pairs,
            out _);

        Assert.Contains("KRTRS_Наименование краткое", result);
        // The short rule must not leave «краткое» orphaned by replacing inside
        // the long name (longest-first ordering).
        Assert.Equal("KRTRS_Наименование краткое + \" - \" + KRTRS_Наименование", result);
    }

    [Fact]
    public void Repoint_RespectsIdentifierBoundaries()
    {
        var result = AgentFormulaRepointer.Repoint(
            "ADSK_Диаметр условный * 2 - ADSK_Диаметр условный3",
            new[] { new KeyValuePair<string, string>("ADSK_Диаметр условный", "KRTRS_Диаметр условный") },
            out _);

        // «…условный3» is a different identifier: the boundary guard keeps it.
        Assert.Equal("KRTRS_Диаметр условный * 2 - ADSK_Диаметр условный3", result);
    }

    [Fact]
    public void Repoint_IsCaseInsensitive()
    {
        var result = AgentFormulaRepointer.Repoint(
            "adsk_марка",
            new[] { new KeyValuePair<string, string>("ADSK_Марка", "KRTRS_Марка") },
            out var replaced);

        Assert.Equal("KRTRS_Марка", result);
        Assert.Single(replaced);
    }

    [Fact]
    public void Repoint_KeepsLiteralOnlyLockIntact()
    {
        // «Единица измерения = "шт."» — a quoted-literal lock. Repointing has
        // nothing to rewrite; SetFormula of the same literal restores the lock.
        var result = AgentFormulaRepointer.Repoint(
            "\"шт.\"",
            Pairs,
            out var replaced);

        Assert.Equal("\"шт.\"", result);
        Assert.Empty(replaced);
    }

    [Fact]
    public void Repoint_SizeLookupKeepsTableAndColumnLiterals()
    {
        // Live migration feedback: "lookup tables do not transfer with map!" —
        // they do: the table name and the column stay QUOTED LITERALS (data),
        // only the parameter reference inside size_lookup is re-authored, and
        // the tables live in the family document untouched.
        var result = AgentFormulaRepointer.Repoint(
            "size_lookup(\"LT_Массы\", \"Масса\", 0 kg, ADSK_Диаметр условный)",
            Pairs,
            out var replaced);

        Assert.Equal(
            "size_lookup(\"LT_Массы\", \"Масса\", 0 kg, KRTRS_Диаметр условный)",
            result);
        Assert.Single(replaced);
    }

    [Fact]
    public void WrapWithUnit_UsesExplicitConstants()
    {
        // Autodesk: divide by an explicit unit to strip the dimension, multiply
        // to add it back; a bare 1 makes Revit guess.
        Assert.Equal("(X * 2) / 1 mm", AgentFormulaRepointer.WrapWithUnit("X * 2", "mm", addUnits: false));
        Assert.Equal("(X * 2) * 1 mm", AgentFormulaRepointer.WrapWithUnit("X * 2", "mm", addUnits: true));
        Assert.True(AgentFormulaRepointer.IsValidUnitToken("m2"));
        Assert.True(AgentFormulaRepointer.IsValidUnitToken("°C"));
        Assert.False(AgentFormulaRepointer.IsValidUnitToken("1 mm"));
        Assert.False(AgentFormulaRepointer.IsValidUnitToken("\"mm\""));
    }

    [Fact]
    public void ReferencesParameter_QuotedLiteralsAreNotReferences()
    {
        // Live v18 wave 8: a size_lookup column literal that collides with its
        // hyphenated parameter name tripped the hyphen pre-gates and felled
        // five family units — quoted text is data, the same rule Repoint uses.
        var formula = "size_lookup(\"LT_Завод\", \"ADSK_Завод-изготовитель\", \"нет\", ADSK_Диаметр условный)";

        Assert.False(AgentFormulaRepointer.ReferencesParameter(
            formula, "ADSK_Завод-изготовитель"));
        // A real out-of-quotes reference still matches...
        Assert.True(AgentFormulaRepointer.ReferencesParameter(
            formula, "ADSK_Диаметр условный"));
        // ...and a bracketed one too: [name] is the escape, not another name
        // (wave 10 — the bridge warnings must see through the brackets).
        Assert.True(AgentFormulaRepointer.ReferencesParameter(
            "2 * [ADSK_Завод-изготовитель]", "ADSK_Завод-изготовитель"));
        Assert.True(AgentFormulaRepointer.ReferencesParameter(
            "2 * ADSK_Завод-изготовитель", "ADSK_Завод-изготовитель"));
    }

    [Fact]
    public void RequiresFormulaBrackets_OnlyPlainIdentifierCharsAreSafe()
    {
        // Autodesk "Parameter Name Limitations": operator characters are
        // allowable in names but read as arithmetic until bracketed.
        Assert.True(AgentFormulaRepointer.RequiresFormulaBrackets("ADSK_Завод-изготовитель"));
        Assert.True(AgentFormulaRepointer.RequiresFormulaBrackets("A+B"));
        Assert.True(AgentFormulaRepointer.RequiresFormulaBrackets("Feet/Carton"));
        Assert.False(AgentFormulaRepointer.RequiresFormulaBrackets("ADSK_Марка"));
        Assert.False(AgentFormulaRepointer.RequiresFormulaBrackets("ADSK_Наименование краткое"));
        Assert.False(AgentFormulaRepointer.RequiresFormulaBrackets("Ширина_1"));
    }

    [Fact]
    public void WrapBracketedReferences_WrapsOnlyBareOperatorNames()
    {
        // Wave 10 root fix: the hyphen reference is WRAPPED, not rejected —
        // run 5 lost KRTRS_Завод-изготовитель in 39 families because the
        // wave-9 gate dropped the whole parameter while the unit stayed done.
        var formula = "size_lookup(\"LT_Завод\", \"ADSK_Завод-изготовитель\", \"нет\", ADSK_Диаметр условный) + ADSK_Завод-изготовитель";
        var result = AgentFormulaRepointer.WrapBracketedReferences(
            formula,
            new[] { "ADSK_Завод-изготовитель", "ADSK_Диаметр условный" },
            out var wrapped);

        Assert.Equal(
            "size_lookup(\"LT_Завод\", \"ADSK_Завод-изготовитель\", \"нет\", ADSK_Диаметр условный) + [ADSK_Завод-изготовитель]",
            result);
        // The quoted lookup-column literal keeps its spelling; only the bare
        // reference is bracketed; plain names are never touched.
        Assert.Single(wrapped);
        Assert.Equal("ADSK_Завод-изготовитель", wrapped[0]);
    }

    [Fact]
    public void WrapBracketedReferences_AlreadyBracketedStaysSingleWrapped()
    {
        var result = AgentFormulaRepointer.WrapBracketedReferences(
            "[ADSK_Завод-изготовитель] * 2",
            new[] { "ADSK_Завод-изготовитель" },
            out var wrapped);

        Assert.Equal("[ADSK_Завод-изготовитель] * 2", result);
        Assert.Empty(wrapped);
    }

    [Fact]
    public void Repoint_HyphenatedTargetIsEmittedBracketed()
    {
        // A repoint onto a hyphenated target must not produce a bare name
        // Revit would parse as subtraction.
        var result = AgentFormulaRepointer.Repoint(
            "ADSK_Марка",
            new[] { new KeyValuePair<string, string>("ADSK_Марка", "KRTRS_Завод-изготовитель") },
            out var replaced);

        Assert.Equal("[KRTRS_Завод-изготовитель]", result);
        Assert.Single(replaced);
    }

    [Fact]
    public void Repoint_BracketedSourceSwapsInnerNameOnly()
    {
        // Stored formulas bracket hyphenated references themselves (Revit
        // adds the brackets on rename); the rewrite swaps the inner name and
        // keeps one pair of brackets — no [[double]] wrapping.
        var result = AgentFormulaRepointer.Repoint(
            "[ADSK_Завод-изготовитель] * 2",
            new[] { new KeyValuePair<string, string>("ADSK_Завод-изготовитель", "KRTRS_Завод-изготовитель") },
            out var replaced);

        Assert.Equal("[KRTRS_Завод-изготовитель] * 2", result);
        Assert.Single(replaced);
    }

    [Fact]
    public void Repoint_DollarInTargetIsLiteralNotSubstitution()
    {
        // MatchEvaluator returns literal text: a '$' in a name must not be
        // read as a Regex substitution token ('$1' would collapse into the
        // capture group). '$' is itself an operator character (unit
        // indicator), so the name is also bracketed — both are correct.
        var result = AgentFormulaRepointer.Repoint(
            "ADSK_Марка",
            new[] { new KeyValuePair<string, string>("ADSK_Марка", "Цена$1") },
            out _);

        Assert.Equal("[Цена$1]", result);
    }

    /// <summary>
    /// Короткий маппинг (например «Парам_Количество») не должен переписывать префикс более длинного
    /// незамапленного параметра семейства с пробелом (например «Парам_Количество фаз»).
    /// </summary>
    [Fact]
    public void Repoint_KnownLongerUnmappedParameterWithSpace_IsNotCorruptedByShorterPrefix()
    {
        var formula = "if(Парам_Количество > 0, size_lookup(LT, \"Name\", \"Нет\", Парам_Количество фаз, Парам_Диаметр), \"\")";
        var replacements = new[]
        {
            new KeyValuePair<string, string>("Парам_Количество", "Цель_Количество"),
            new KeyValuePair<string, string>("Парам_Диаметр", "Цель_Диаметр")
        };
        var known = new[] { "Парам_Количество", "Парам_Количество фаз", "Парам_Диаметр" };

        var result = AgentFormulaRepointer.Repoint(formula, replacements, out var replaced, known);

        Assert.Equal(
            "if(Цель_Количество > 0, size_lookup(LT, \"Name\", \"Нет\", Парам_Количество фаз, Цель_Диаметр), \"\")",
            result);
        Assert.Equal(2, replaced.Count);
    }
}
