using System.Text.Json;
using System.Text.Json.Serialization;
using Autodesk.Revit.DB;
using RevitFamilyManager = Autodesk.Revit.DB.FamilyManager;

namespace SmartCon.Revit.Agent.Tools.Families;

/// <summary>Результат проверки состояния параметра семейства перед откатом.</summary>
internal enum FamilyUndoCheckState
{
    Apply,
    AlreadyRestored,
    Conflict
}

/// <summary>Одна обратимая операция над параметром семейства, сохраняемая в change set.</summary>
internal sealed class FamilyUndoOperation
{
    /// <summary>Тип операции: <c>add | rename | value | formula</c>.</summary>
    public string? Kind { get; set; }

    /// <summary>Имя параметра (для переименования — исходное имя до изменения).</summary>
    public string? Parameter { get; set; }

    /// <summary>Область действия параметра: <c>instance | type</c>.</summary>
    public string? Scope { get; set; }

    /// <summary>Новое имя параметра для операции <c>rename</c>.</summary>
    public string? NewName { get; set; }

    /// <summary>Имя типоразмера семейства для операции <c>value</c>.</summary>
    public string? TypeName { get; set; }

    /// <summary>Тип хранения значения: <c>double | integer | string | elementId</c>.</summary>
    public string? Storage { get; set; }

    /// <summary>Исходное значение до изменения для отката <c>value</c>.</summary>
    public string? Value { get; set; }

    /// <summary>Ожидаемое значение после операции (для обнаружения конфликтов при <c>!force</c>).</summary>
    public string? ExpectedValue { get; set; }

    /// <summary>Исходная формула до изменения для отката <c>formula</c>.</summary>
    public string? Formula { get; set; }

    /// <summary>Ожидаемая формула после операции (<c>""</c> — очищена; <c>null</c> — не отслеживается).</summary>
    public string? ExpectedFormula { get; set; }
}

/// <summary>
/// JSON payload stored in the family change item (OldValue). Ops are reverted in
/// reverse order inside one family-document transaction.
/// </summary>
internal sealed class FamilyUndoPlan
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string? FamilyName { get; set; }

    public string? BackupPath { get; set; }

    public List<FamilyUndoOperation> Ops { get; set; } = new();

    public string Serialize() => JsonSerializer.Serialize(this, SerializerOptions);

    public static FamilyUndoPlan? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<FamilyUndoPlan>(json!, SerializerOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Helpers shared by the family tools and undo_last.</summary>
internal static class AgentFamilyUndo
{
    internal static FamilyParameter? FindParameter(
        RevitFamilyManager manager,
        string? name,
        string? scope)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        bool? instance = null;
        if (string.Equals(scope, "instance", StringComparison.OrdinalIgnoreCase))
            instance = true;
        else if (string.Equals(scope, "type", StringComparison.OrdinalIgnoreCase))
            instance = false;

        foreach (var parameter in manager.GetParameters())
        {
            if (!string.Equals(parameter.Definition.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (instance.HasValue && parameter.IsInstance != instance.Value)
                continue;
            return parameter;
        }

        return null;
    }

    internal static FamilyType? FindType(RevitFamilyManager manager, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return manager.CurrentType;

        foreach (FamilyType type in manager.Types)
        {
            if (string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase))
                return type;
        }

        return null;
    }

    internal static bool SetRaw(RevitFamilyManager manager, FamilyParameter parameter, string? storage, string? raw)
    {
        switch (storage)
        {
            case "double":
                if (!double.TryParse(
                        raw,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var number))
                {
                    return false;
                }

                manager.Set(parameter, number);
                return true;
            case "integer":
                if (!int.TryParse(
                        raw,
                        System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var integer))
                {
                    return false;
                }

                manager.Set(parameter, integer);
                return true;
            case "string":
                manager.Set(parameter, raw ?? string.Empty);
                return true;
            case "elementId":
                if (!long.TryParse(
                        raw,
                        System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var id))
                {
                    return false;
                }

                manager.Set(
                    parameter,
                    SmartCon.Core.Compatibility.ElementIdCompat.Create(id));
                return true;
            default:
                return false;
        }
    }

    /// <summary>Нормализует формулу к сравнению, приводя пустые значения к пустой строке.</summary>
    internal static string NormalizeFormula(string? formula) =>
        string.IsNullOrWhiteSpace(formula) ? string.Empty : formula!.Trim();

    /// <summary>
    /// Сравнивает два строковых представления значения параметра с учётом типа хранения
    /// и числового допуска для <c>double</c>.
    /// </summary>
    internal static bool RawValueEquals(string? left, string? right, string? storage)
    {
        if (string.Equals(storage, "double", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(
                left,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var leftNum)
            && double.TryParse(
                right,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var rightNum))
        {
            var tolerance = Math.Max(1e-9, Math.Abs(rightNum) * 1e-9);
            return Math.Abs(leftNum - rightNum) <= tolerance;
        }

        if ((string.Equals(storage, "integer", StringComparison.OrdinalIgnoreCase)
             || string.Equals(storage, "elementId", StringComparison.OrdinalIgnoreCase))
            && long.TryParse(
                left,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var leftInt)
            && long.TryParse(
                right,
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var rightInt))
        {
            return leftInt == rightInt;
        }

        return string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// Проверяет, соответствует ли текущее значение параметра ожидаемому состоянию для отката
    /// и не возник ли конфликт после выполнения исходного инструмента (если <paramref name="force"/> выключен).
    /// </summary>
    internal static FamilyUndoCheckState CheckValueState(
        string? currentRaw,
        FamilyUndoOperation operation,
        bool force)
    {
        if (operation.Value is not null
            && RawValueEquals(currentRaw, operation.Value, operation.Storage))
        {
            return FamilyUndoCheckState.AlreadyRestored;
        }

        if (!force
            && operation.ExpectedValue is not null
            && !RawValueEquals(currentRaw, operation.ExpectedValue, operation.Storage))
        {
            return FamilyUndoCheckState.Conflict;
        }

        return FamilyUndoCheckState.Apply;
    }

    /// <summary>
    /// Проверяет состояние формулы параметра перед откатом на идемпотентность и конфликт
    /// ручной правки (при <paramref name="force"/> равном <c>false</c>).
    /// </summary>
    internal static FamilyUndoCheckState CheckFormulaState(
        string? currentFormula,
        FamilyUndoOperation operation,
        bool force)
    {
        var current = NormalizeFormula(currentFormula);
        var targetOld = NormalizeFormula(operation.Formula);
        if (string.Equals(current, targetOld, StringComparison.Ordinal))
            return FamilyUndoCheckState.AlreadyRestored;

        if (!force && operation.ExpectedFormula is not null)
        {
            var expected = NormalizeFormula(operation.ExpectedFormula);
            if (!string.Equals(current, expected, StringComparison.Ordinal))
                return FamilyUndoCheckState.Conflict;
        }

        return FamilyUndoCheckState.Apply;
    }
}