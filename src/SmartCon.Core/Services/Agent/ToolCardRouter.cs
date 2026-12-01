using System.Runtime.CompilerServices;
using System.Text;
using SmartCon.Core.Models.Agent;

namespace SmartCon.Core.Services.Agent;

/// <summary>
/// BM25 ranking over the enriched tool cards (runbook H1-08). The positive
/// document contains name (boosted), purpose, when-to-use, examples and
/// synonyms; negative examples are scored separately and subtracted, so a
/// query that matches "when NOT to use" wording pushes the tool down.
/// </summary>
public static class ToolCardRouter
{
    private const double K1 = 1.2;
    private const double B = 0.75;
    private const int NameBoost = 3;
    private const double NegativeWeight = 0.4;

    // Потокобезопасный кэш предтокенизированных карточек привязан к объекту AgentToolDefinition,
    // чтобы при росте каталога до 200-250 тулов не переиндексировать все тексты на каждом запросе.
    private static readonly ConditionalWeakTable<AgentToolDefinition, CachedToolDocuments> DocumentCache = new();

    /// <summary>
    /// Minimum share of the query's weight the best card must carry for the
    /// catalog to have an answer at all (see <see cref="QueryCoverage"/>). Below
    /// it every card shares only generic wording with the request, and
    /// find_tools answers "no match". It gates the answer as a whole and never
    /// a single card: on 158 live queries the right tool covered less than
    /// half of the query in 64 cases (minimum 0.24), so 0.5 turned 40% of the
    /// searchable requests into false "no match"; at 0.25 there was one.
    /// </summary>
    public const double MinQueryCoverage = 0.25;

    /// <summary>
    /// Share of the query's weight a card must carry to stand for the whole
    /// request (see <see cref="QueryCoverage"/>). When wording ranking is all
    /// that backs the shortlist, find_tools lets such cards lead: BM25 over
    /// descriptions pays for a long description, so a card that came to explain
    /// more of itself can drop out of the shortlist although no other card says
    /// more about the request (list_families, night run 2).
    /// </summary>
    public const double FullQueryCoverage = 0.9;

    /// <summary>
    /// A term the catalog never uses weighs as much as a fairly specific term
    /// (one that about a tenth of the cards share). Without the cap a single
    /// unknown word would dominate every query it appears in.
    /// </summary>
    private const double CoverageTermCap = 2.5;

    /// <summary>
    /// Cards with a positive score above zero, ordered by score descending and
    /// then by tool name. Tools without card text never match.
    /// </summary>
    public static IReadOnlyList<AgentToolDefinition> Rank(
        string query,
        IReadOnlyList<AgentToolDefinition> tools,
        int max)
    {
        if (tools is null || tools.Count == 0 || max <= 0)
            return Array.Empty<AgentToolDefinition>();

        var queryTerms = RuleToolRouter.Tokenize(query ?? string.Empty)
            .Distinct()
            .ToList();
        if (queryTerms.Count == 0)
            return Array.Empty<AgentToolDefinition>();

        var positive = new Document[tools.Count];
        var negative = new Document[tools.Count];
        for (var index = 0; index < tools.Count; index++)
        {
            var cached = GetOrBuildDocuments(tools[index]);
            positive[index] = cached.Positive;
            negative[index] = cached.Negative;
        }

        var positiveScores = Score(positive, queryTerms);
        var negativeScores = Score(negative, queryTerms);

        return tools
            .Select((tool, index) => (
                Tool: tool,
                Score: System.Math.Max(
                    0.0,
                    positiveScores[index] - NegativeWeight * negativeScores[index])))
            .Where(pair => pair.Score > 0)
            .OrderByDescending(pair => pair.Score)
            .ThenBy(pair => pair.Tool.Name, StringComparer.Ordinal)
            .Take(System.Math.Min(max, tools.Count))
            .Select(pair => pair.Tool)
            .ToList();
    }

    /// <summary>
    /// Share of the query's weight that each card carries: the summed weight
    /// of the query terms found in the card over the weight of all query
    /// terms. A term's weight is its rarity across the cards, capped by
    /// <see cref="CoverageTermCap"/>; a term no card uses has the full capped
    /// weight, so a request for something the catalog never speaks about
    /// cannot be covered by cards that share one generic word with it.
    /// </summary>
    public static IReadOnlyDictionary<string, double> QueryCoverage(
        string query,
        IReadOnlyList<AgentToolDefinition> tools)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (tools is null || tools.Count == 0)
            return result;

        var queryTerms = RuleToolRouter.Tokenize(query ?? string.Empty)
            .Distinct()
            .ToList();
        if (queryTerms.Count == 0)
            return result;

        var documents = new Document[tools.Count];
        for (var index = 0; index < tools.Count; index++)
            documents[index] = GetOrBuildDocuments(tools[index]).Positive;

        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        var total = 0.0;
        foreach (var term in queryTerms)
        {
            var frequency = documents.Count(document => document.Terms.ContainsKey(term));
            var rarity = System.Math.Log(1 + (documents.Length - frequency + 0.5) / (frequency + 0.5));
            weights[term] = System.Math.Min(rarity, CoverageTermCap);
            total += weights[term];
        }

        if (total <= 0)
            return result;

        for (var index = 0; index < tools.Count; index++)
        {
            var carried = 0.0;
            foreach (var term in queryTerms)
            {
                if (documents[index].Terms.ContainsKey(term))
                    carried += weights[term];
            }

            result[tools[index].Name] = carried / total;
        }

        return result;
    }

    /// <summary>Top candidates for find_tools and the decision reranker.</summary>
    public static IReadOnlyList<AgentToolDefinition> TopCandidates(
        string query,
        IReadOnlyList<AgentToolDefinition> tools,
        int max = 50) =>
        Rank(query, tools, max);

    private static string PositiveText(AgentToolDefinition tool)
    {
        var builder = new StringBuilder();
        for (var repeat = 0; repeat < NameBoost; repeat++)
            builder.Append(tool.Name).Append(' ');

        builder.Append(tool.Purpose).Append(' ');
        builder.Append(tool.WhenToUse);

        AppendList(builder, tool.Examples);
        AppendList(builder, tool.Synonyms);
        return builder.ToString();
    }

    private static void AppendList(StringBuilder builder, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
            return;

        builder.Append(' ');
        builder.Append(string.Join(" ", values));
    }

    private static double[] Score(Document[] documents, IReadOnlyList<string> queryTerms)
    {
        var scores = new double[documents.Length];
        if (documents.Length == 0)
            return scores;

        var averageLength = documents.Average(document => document.Length);
        if (averageLength <= 0)
            return scores;

        var documentFrequency = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var term in queryTerms)
            documentFrequency[term] = documents.Count(document => document.Terms.ContainsKey(term));

        for (var index = 0; index < documents.Length; index++)
        {
            var document = documents[index];
            var score = 0.0;
            foreach (var term in queryTerms)
            {
                if (!document.Terms.TryGetValue(term, out var frequency) || frequency == 0)
                    continue;

                var df = documentFrequency[term];
                var idf = System.Math.Log(
                    1 + (documents.Length - df + 0.5) / (df + 0.5));
                score += idf * frequency * (K1 + 1) /
                         (frequency + K1 * (1 - B + B * document.Length / averageLength));
            }

            scores[index] = score;
        }

        return scores;
    }

    private static CachedToolDocuments GetOrBuildDocuments(AgentToolDefinition tool)
    {
        var positiveText = PositiveText(tool);
        var negativeText = string.Join(" ", tool.NegativeExamples);
        if (DocumentCache.TryGetValue(tool, out var existing)
            && string.Equals(existing.PositiveSource, positiveText, StringComparison.Ordinal)
            && string.Equals(existing.NegativeSource, negativeText, StringComparison.Ordinal))
        {
            return existing;
        }

        // Пересобираем токены только при первом обращении или изменении полей определения.
        var created = new CachedToolDocuments(
            positiveText,
            negativeText,
            CreateDocument(positiveText),
            CreateDocument(negativeText));

        lock (DocumentCache)
        {
            DocumentCache.Remove(tool);
            DocumentCache.Add(tool, created);
        }

        return created;
    }

    private sealed class CachedToolDocuments
    {
        public CachedToolDocuments(
            string positiveSource,
            string negativeSource,
            Document positive,
            Document negative)
        {
            PositiveSource = positiveSource;
            NegativeSource = negativeSource;
            Positive = positive;
            Negative = negative;
        }

        public string PositiveSource { get; }

        public string NegativeSource { get; }

        public Document Positive { get; }

        public Document Negative { get; }
    }

    private static Document CreateDocument(string text)
    {
        var terms = RuleToolRouter.Tokenize(text ?? string.Empty);
        var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var term in terms)
            frequencies[term] = frequencies.TryGetValue(term, out var count) ? count + 1 : 1;

        return new Document(terms.Count, frequencies);
    }

    private readonly struct Document
    {
        public Document(int length, Dictionary<string, int> terms)
        {
            Length = length;
            Terms = terms;
        }

        public int Length { get; }

        public Dictionary<string, int> Terms { get; }
    }
}
