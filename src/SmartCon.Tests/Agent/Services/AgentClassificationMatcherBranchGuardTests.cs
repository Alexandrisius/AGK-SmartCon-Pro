using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Agent;
using Xunit;

namespace SmartCon.Tests.Agent.Services;

/// <summary>
/// Owner feedback 2026-11-24: for a floor-heating manifold the decision model
/// picked a leaf of the conveying branch (D10) with score 0.73 and the code went
/// into setParameters. The branch guard demotes a code whose top-level branch
/// shares no word with the family name while another branch does.
/// </summary>
public sealed class AgentClassificationMatcherBranchGuardTests
{
    private static AgentClassificationEntry Row(
        string code, string description, int level, string? parent) =>
        new() { Code = code, Description = description, Level = level, ParentCode = parent };

    private static AgentClassificationTable HeatingTable() =>
        AgentClassificationTable.Build(new[]
        {
            Row("D10", "Другие конвейерные системы", 1, null),
            Row("D10.10", "Другие системы транспортировки", 2, "D10"),
            Row("D30", "Отопление, вентиляция и кондиционирование", 1, null),
            Row("D30.10", "Нагревательное оборудование", 2, "D30"),
            Row("D30.10.10", "Коллекторы напольного отопления", 3, "D30.10")
        }, null);

    private static ClassifyTypeSnapshot Manifold() =>
        new(1, "Оборудование", "Коллектор напольного отопления", null,
            "Коллектор К-100", null, new[] { "система транспортировки" });

    [Fact]
    public async Task WrongDisciplineCode_IsDemotedToUncertain()
    {
        var client = new FixedCodeDecisionClient("D10.10", 0.73);
        var matcher = new AgentClassificationMatcher(new AgentSemanticRanker(client));

        var result = await matcher.MatchAsync(
            AgentClassificationTexts.GroupTypes(new[] { Manifold() }), HeatingTable(),
            new ClassifyOptions(), CancellationToken.None);

        Assert.Null(result.Error);
        var item = Assert.Single(result.Types);
        Assert.Equal(ClassifyTypeStatus.LowConfidence, item.Status);
        Assert.Equal("D10.10", item.Code);
        Assert.Contains("another discipline", item.Reason);
        Assert.Empty(result.Assignments);
        Assert.Empty(result.SetParameterBatches);
    }

    [Fact]
    public async Task CodeOfTheFamilyOwnBranch_StaysProposed()
    {
        var client = new FixedCodeDecisionClient("D30.10.10", 0.73);
        var matcher = new AgentClassificationMatcher(new AgentSemanticRanker(client));

        var result = await matcher.MatchAsync(
            AgentClassificationTexts.GroupTypes(new[] { Manifold() }), HeatingTable(),
            new ClassifyOptions(), CancellationToken.None);

        var item = Assert.Single(result.Types);
        Assert.Equal(ClassifyTypeStatus.Proposed, item.Status);
        Assert.Equal("D30.10.10", item.Code);
        Assert.Single(result.Assignments);
        Assert.Single(result.SetParameterBatches);
    }

    /// <summary>
    /// Регрессия по реальной модели ХС: если таблица содержит только вентиляторы («Вентилятор осевой/радиальный»),
    /// а элемент — «Термометр общетехнический» с типами «осевой/радиальный», Stage 1 обязан предложить честный
    /// отказ (__none__) и инструкцию приоритета типа устройства над прилагательным; выбор __none__
    /// выводит элемент из Proposed (нет записей в SetParameterBatches).
    /// </summary>
    [Fact]
    public async Task Stage1_Abstain_DemotesMismatchedElementTypeOutOfProposed()
    {
        var table = AgentClassificationTable.Build(new[]
        {
            Row("OV", "Раздел ОВ", 1, null),
            Row("OV.07", "Оборудование", 2, "OV"),
            Row("OV.07.01", "Вентилятор осевой", 3, "OV.07"),
            Row("OV.07.02", "Радиальный вентилятор", 3, "OV.07"),
            Row("OV.07.03", "Вентилятор канальный осевой", 3, "OV.07"),
            Row("OV.07.04", "Вентилятор крышный радиальный", 3, "OV.07"),
            Row("OV.07.05", "Вентилятор пылевой осевой", 3, "OV.07")
        }, null);

        var types = new[]
        {
            new ClassifyTypeSnapshot(
                10, "Арматура трубопроводов", "Термометр общетехнический", null,
                "Осевой", null, new[] { "Термометр биметаллический осевой" }),
            new ClassifyTypeSnapshot(
                11, "Арматура трубопроводов", "Термометр общетехнический", null,
                "Радиальный", null, new[] { "Термометр биметаллический радиальный" })
        };

        var client = new AbstainCapturingDecisionClient(abstainStage1: true);
        var matcher = new AgentClassificationMatcher(new AgentSemanticRanker(client));

        var result = await matcher.MatchAsync(
            AgentClassificationTexts.GroupTypes(types),
            table,
            new ClassifyOptions(),
            CancellationToken.None);

        Assert.Null(result.Error);
        Assert.NotEmpty(client.CapturedStates);
        Assert.Contains("modifier adjective", client.CapturedStates[0], StringComparison.OrdinalIgnoreCase);
        Assert.True(client.SawAbstainOptionInStage1);
        Assert.Empty(result.Assignments);
        Assert.Empty(result.SetParameterBatches);
        Assert.All(result.Types, item =>
        {
            Assert.NotEqual(ClassifyTypeStatus.Proposed, item.Status);
            Assert.Contains("none of the shortlisted entries fits", item.Reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>
    /// Если на Stage 2 (уточнение по типам семейства) модель выбрала честный отказ (__none__) для конкретного
    /// типоразмера, этот тип не должен попадать в Proposed / SetParameterBatches, тогда как уверенные типы проходят.
    /// </summary>
    [Fact]
    public async Task Stage2_Abstain_DemotesSingleMismatchedTypeWithoutBlockingValidSibling()
    {
        var table = AgentClassificationTable.Build(new[]
        {
            Row("OV", "Раздел ОВ", 1, null),
            Row("OV.07", "Оборудование", 2, "OV"),
            Row("OV.07.01", "Вентилятор осевой", 3, "OV.07"),
            Row("OV.07.02", "Радиальный вентилятор", 3, "OV.07"),
            Row("OV.07.03", "Вентилятор канальный осевой", 3, "OV.07"),
            Row("OV.07.04", "Вентилятор крышный радиальный", 3, "OV.07"),
            Row("OV.07.05", "Вентилятор пылевой осевой", 3, "OV.07")
        }, null);

        var types = new[]
        {
            new ClassifyTypeSnapshot(20, "Оборудование", "Вентилятор серии X", null, "Осевой 100", null, new[] { "осевой" }),
            new ClassifyTypeSnapshot(21, "Оборудование", "Вентилятор серии X", null, "Спецблок без аналога", null, new[] { "спецблок" })
        };

        var client = new AbstainCapturingDecisionClient(abstainStage1: false, abstainTypeMarker: "Спецблок");
        var matcher = new AgentClassificationMatcher(new AgentSemanticRanker(client));

        var result = await matcher.MatchAsync(
            AgentClassificationTexts.GroupTypes(types),
            table,
            new ClassifyOptions(),
            CancellationToken.None);

        Assert.Null(result.Error);
        var valid = Assert.Single(result.Types, t => t.Type.ElementId == 20);
        var abstained = Assert.Single(result.Types, t => t.Type.ElementId == 21);
        Assert.Equal(ClassifyTypeStatus.Proposed, valid.Status);
        Assert.Equal(ClassifyTypeStatus.LowConfidence, abstained.Status);
        Assert.Contains("none of the shortlisted entries fits the type", abstained.Reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var batch = Assert.Single(result.SetParameterBatches);
        Assert.Single(batch, item => item.ElementId == 20);
    }

    /// <summary>
    /// Тестовый клиент решающей модели для проверки наличия опции <c>__none__</c> в Stage 1 / Stage 2
    /// и корректной обработки честного отказа модели.
    /// </summary>
    private sealed class AbstainCapturingDecisionClient : IAgentDecisionClient
    {
        private readonly bool _abstainStage1;
        private readonly string? _abstainTypeMarker;
        private int _callIndex;

        public AbstainCapturingDecisionClient(bool abstainStage1, string? abstainTypeMarker = null)
        {
            _abstainStage1 = abstainStage1;
            _abstainTypeMarker = abstainTypeMarker;
        }

        public List<string> CapturedStates { get; } = new();

        public bool SawAbstainOptionInStage1 { get; private set; }

        public string ProviderName => "test";

        public string Model => "test-model";

        public bool IsEnabled => true;

        public Task<IReadOnlyDictionary<string, AgentDecisionAnswer>> AskAsync(
            string state,
            IReadOnlyDictionary<string, AgentDecisionQuestion> questions,
            CancellationToken ct)
        {
            CapturedStates.Add(state);
            var isStage1 = _callIndex++ == 0;
            var answers = new Dictionary<string, AgentDecisionAnswer>(StringComparer.Ordinal);
            foreach (var pair in questions)
            {
                var criteria = pair.Value.Criteria!;
                if (isStage1 && criteria.ContainsKey("__none__"))
                    SawAbstainOptionInStage1 = true;

                if (isStage1 && _abstainStage1)
                {
                    var fallback = criteria.Keys.First(k => !string.Equals(k, "__none__", StringComparison.Ordinal));
                    answers[pair.Key] = new AgentDecisionAnswer
                    {
                        Type = "choice",
                        Probabilities = new Dictionary<string, double>(StringComparer.Ordinal)
                        {
                            ["__none__"] = 0.85,
                            [fallback] = 0.15
                        }
                    };
                    continue;
                }

                if (!isStage1
                    && !string.IsNullOrEmpty(_abstainTypeMarker)
                    && (pair.Value.Instructions ?? string.Empty).Contains(_abstainTypeMarker!, StringComparison.OrdinalIgnoreCase))
                {
                    var fallback = criteria.Keys.First(k => !string.Equals(k, "__none__", StringComparison.Ordinal));
                    answers[pair.Key] = new AgentDecisionAnswer
                    {
                        Type = "choice",
                        Probabilities = new Dictionary<string, double>(StringComparer.Ordinal)
                        {
                            ["__none__"] = 0.80,
                            [fallback] = 0.20
                        }
                    };
                    continue;
                }

                var realKeys = criteria.Keys
                    .Where(k => !string.Equals(k, "__none__", StringComparison.Ordinal))
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .ToList();
                var probs = new Dictionary<string, double>(StringComparer.Ordinal);
                if (realKeys.Count > 0)
                    probs[realKeys[0]] = 0.85;
                if (realKeys.Count > 1)
                    probs[realKeys[1]] = 0.15;
                answers[pair.Key] = new AgentDecisionAnswer { Type = "choice", Probabilities = probs };
            }

            return Task.FromResult<IReadOnlyDictionary<string, AgentDecisionAnswer>>(answers);
        }
    }

    /// <summary>
    /// Answers every Choice with one fixed code when it is among the options (the
    /// first option otherwise), so a test can force a disciplined-looking wrong
    /// pick without a live model.
    /// </summary>
    private sealed class FixedCodeDecisionClient : IAgentDecisionClient
    {
        private readonly string _code;
        private readonly double _score;

        public FixedCodeDecisionClient(string code, double score)
        {
            _code = code;
            _score = score;
        }

        public string ProviderName => "test";

        public string Model => "test-model";

        public bool IsEnabled => true;

        public Task<IReadOnlyDictionary<string, AgentDecisionAnswer>> AskAsync(
            string state,
            IReadOnlyDictionary<string, AgentDecisionQuestion> questions,
            CancellationToken ct)
        {
            var answers = new Dictionary<string, AgentDecisionAnswer>(StringComparer.Ordinal);
            foreach (var pair in questions)
            {
                var criteria = pair.Value.Criteria;
                var answer = criteria is null || criteria.Count == 0
                    ? "10"
                    : criteria.ContainsKey(_code)
                        ? _code
                        : criteria.Keys.FirstOrDefault(key =>
                              _code.StartsWith(key + ".", StringComparison.OrdinalIgnoreCase))
                          ?? criteria.Keys.OrderBy(key => key, StringComparer.Ordinal).First();
                answers[pair.Key] = new AgentDecisionAnswer
                {
                    Type = "choice",
                    Probabilities = new Dictionary<string, double>(StringComparer.Ordinal)
                    {
                        [answer] = _score
                    }
                };
            }

            return Task.FromResult<IReadOnlyDictionary<string, AgentDecisionAnswer>>(answers);
        }
    }
}