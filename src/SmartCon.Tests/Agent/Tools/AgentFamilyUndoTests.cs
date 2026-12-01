using SmartCon.Revit.Agent.Tools.Families;
using Xunit;

namespace SmartCon.Tests.Agent.Tools;

/// <summary>
/// Модульные тесты проверки конфликтов и сериализации плана отката параметров семейства (<see cref="AgentFamilyUndo"/>).
/// </summary>
public sealed class AgentFamilyUndoTests
{
    [Fact]
    public void CheckValueState_UnmodifiedExpectedValue_ReturnsApply()
    {
        var op = new FamilyUndoOperation
        {
            Kind = "value",
            Parameter = "Ширина",
            Scope = "type",
            TypeName = "Тип1",
            Storage = "double",
            Value = "1",
            ExpectedValue = "2.5"
        };

        var state = AgentFamilyUndo.CheckValueState("2.5000000000001", op, force: false);

        Assert.Equal(FamilyUndoCheckState.Apply, state);
    }

    [Fact]
    public void CheckValueState_ManuallyEditedWithoutForce_ReturnsConflict()
    {
        var op = new FamilyUndoOperation
        {
            Kind = "value",
            Parameter = "Ширина",
            Scope = "type",
            TypeName = "Тип1",
            Storage = "double",
            Value = "1",
            ExpectedValue = "2.5"
        };

        Assert.Equal(
            FamilyUndoCheckState.Conflict,
            AgentFamilyUndo.CheckValueState("4.0", op, force: false));
        Assert.Equal(
            FamilyUndoCheckState.Apply,
            AgentFamilyUndo.CheckValueState("4.0", op, force: true));
    }

    [Fact]
    public void CheckValueState_AlreadyMatchesOldValue_ReturnsAlreadyRestored()
    {
        var op = new FamilyUndoOperation
        {
            Kind = "value",
            Parameter = "Код",
            Storage = "string",
            Value = "A1",
            ExpectedValue = "A2"
        };

        Assert.Equal(
            FamilyUndoCheckState.AlreadyRestored,
            AgentFamilyUndo.CheckValueState("A1", op, force: false));
    }

    [Fact]
    public void CheckFormulaState_ClearedFormulaModifiedWithoutForce_ReturnsConflict()
    {
        var op = new FamilyUndoOperation
        {
            Kind = "formula",
            Parameter = "Высота",
            Scope = "type",
            Formula = "Ширина * 2",
            ExpectedFormula = string.Empty
        };

        Assert.Equal(
            FamilyUndoCheckState.Apply,
            AgentFamilyUndo.CheckFormulaState(null, op, force: false));
        Assert.Equal(
            FamilyUndoCheckState.Conflict,
            AgentFamilyUndo.CheckFormulaState("Ширина * 3", op, force: false));
        Assert.Equal(
            FamilyUndoCheckState.Apply,
            AgentFamilyUndo.CheckFormulaState("Ширина * 3", op, force: true));
        Assert.Equal(
            FamilyUndoCheckState.AlreadyRestored,
            AgentFamilyUndo.CheckFormulaState("  Ширина * 2 ", op, force: false));
    }

    [Fact]
    public void FamilyUndoPlan_RoundTripsExpectedValuesAndEmptyExpectedFormula()
    {
        var plan = new FamilyUndoPlan
        {
            FamilyName = "Дверь",
            Ops =
            {
                new FamilyUndoOperation
                {
                    Kind = "value",
                    Parameter = "Ширина",
                    Storage = "integer",
                    Value = "900",
                    ExpectedValue = "1000"
                },
                new FamilyUndoOperation
                {
                    Kind = "formula",
                    Parameter = "Площадь",
                    Formula = "A * B",
                    ExpectedFormula = string.Empty
                }
            }
        };

        var parsed = FamilyUndoPlan.Parse(plan.Serialize());

        Assert.NotNull(parsed);
        Assert.Equal(2, parsed!.Ops.Count);
        Assert.Equal("1000", parsed.Ops[0].ExpectedValue);
        Assert.Equal(string.Empty, parsed.Ops[1].ExpectedFormula);
    }
}
