using System.Text.Json;
using Autodesk.Revit.DB;
using SmartCon.Core.Models.Agent;
using SmartCon.Revit.Agent.Tools.Families;
using RevitFamily = Autodesk.Revit.DB.Family;
using RevitFamilyManager = Autodesk.Revit.DB.FamilyManager;

namespace SmartCon.Revit.Agent.Tools.Write;

/// <summary>
/// Единая обработка отдельных операций отката параметров семейства (dry-run предпросмотр и apply),
/// вынесена из <see cref="UndoLastTool.Families"/> для устранения дублирования и соблюдения лимита строк.
/// </summary>
public sealed partial class UndoLastTool
{
    /// <summary>
    /// Проверяет (при <paramref name="dryRun"/> = <c>true</c>) или откатывает одну операцию
    /// над параметром семейства с обнаружением конфликтов при <paramref name="force"/> = <c>false</c>.
    /// </summary>
    private static bool TryProcessFamilyOperation(
        RevitFamilyManager manager,
        FamilyUndoOperation operation,
        bool dryRun,
        bool force,
        out bool changed,
        out bool isConflict,
        out string? problem)
    {
        changed = false;
        isConflict = false;
        problem = null;

        try
        {
            switch (operation.Kind)
            {
                case "add":
                {
                    var parameter = AgentFamilyUndo.FindParameter(
                        manager, operation.Parameter, operation.Scope);
                    if (parameter is null)
                        return true;

                    if (!dryRun)
                        manager.RemoveParameter(parameter);

                    changed = true;
                    return true;
                }
                case "rename":
                    return TryProcessRenameOperation(
                        manager, operation, dryRun, force, out changed, out isConflict, out problem);
                case "value":
                    return TryProcessValueOperation(
                        manager, operation, dryRun, force, out changed, out isConflict, out problem);
                case "formula":
                    return TryProcessFormulaOperation(
                        manager, operation, dryRun, force, out changed, out isConflict, out problem);
                default:
                    problem = "Unknown undo operation '" + operation.Kind + "'.";
                    return false;
            }
        }
        catch (Exception ex)
        {
            problem = "Operation '" + operation.Kind + "' on '" + operation.Parameter +
                      "' failed: " + ex.Message;
            return false;
        }
    }

    /// <summary>Проверяет или откатывает операцию переименования параметра семейства.</summary>
    private static bool TryProcessRenameOperation(
        RevitFamilyManager manager,
        FamilyUndoOperation operation,
        bool dryRun,
        bool force,
        out bool changed,
        out bool isConflict,
        out string? problem)
    {
        changed = false;
        isConflict = false;
        problem = null;

        var parameter = AgentFamilyUndo.FindParameter(manager, operation.NewName, operation.Scope)
                        ?? AgentFamilyUndo.FindParameter(manager, operation.Parameter, operation.Scope);
        if (parameter is null)
        {
            problem = "Parameter '" + (operation.NewName ?? operation.Parameter) +
                      "' is missing; rename skipped.";
            return false;
        }

        if (string.Equals(
                parameter.Definition.Name,
                operation.Parameter,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!force
            && AgentFamilyUndo.FindParameter(manager, operation.Parameter, operation.Scope) is not null)
        {
            isConflict = true;
            problem = "Conflict: another parameter named '" + operation.Parameter +
                      "' already exists; rename back requires force=true.";
            return false;
        }

        if (!dryRun)
            manager.RenameParameter(parameter, operation.Parameter!);

        changed = true;
        return true;
    }

    /// <summary>Проверяет конфликт или восстанавливает предыдущее значение параметра типоразмера.</summary>
    private static bool TryProcessValueOperation(
        RevitFamilyManager manager,
        FamilyUndoOperation operation,
        bool dryRun,
        bool force,
        out bool changed,
        out bool isConflict,
        out string? problem)
    {
        changed = false;
        isConflict = false;
        problem = null;

        var parameter = AgentFamilyUndo.FindParameter(
            manager, operation.Parameter, operation.Scope);
        if (parameter is null)
        {
            problem = "Parameter '" + operation.Parameter +
                      "' is missing; value restore skipped.";
            return false;
        }

        var type = AgentFamilyUndo.FindType(manager, operation.TypeName);
        if (type is null)
        {
            problem = "Type '" + operation.TypeName +
                      "' is missing; value restore skipped.";
            return false;
        }

        var currentRaw = FamilyValueSnapshot.ReadFamilyType(type, parameter).ToRaw();
        var check = AgentFamilyUndo.CheckValueState(currentRaw, operation, force);
        if (check == FamilyUndoCheckState.AlreadyRestored)
            return true;

        if (check == FamilyUndoCheckState.Conflict)
        {
            isConflict = true;
            problem = "Conflict: parameter '" + operation.Parameter + "' (" +
                      operation.TypeName + ") was changed after the operation " +
                      "(current '" + currentRaw + "', expected '" +
                      operation.ExpectedValue + "'). Pass force=true to restore anyway.";
            return false;
        }

        if (!dryRun)
        {
            manager.CurrentType = type;
            if (!AgentFamilyUndo.SetRaw(manager, parameter, operation.Storage, operation.Value))
            {
                problem = "Stored value for '" + operation.Parameter +
                          "' could not be parsed.";
                return false;
            }
        }

        changed = true;
        return true;
    }

    /// <summary>Проверяет конфликт или восстанавливает предыдущую формулу параметра.</summary>
    private static bool TryProcessFormulaOperation(
        RevitFamilyManager manager,
        FamilyUndoOperation operation,
        bool dryRun,
        bool force,
        out bool changed,
        out bool isConflict,
        out string? problem)
    {
        changed = false;
        isConflict = false;
        problem = null;

        var parameter = AgentFamilyUndo.FindParameter(
            manager, operation.Parameter, operation.Scope);
        if (parameter is null)
        {
            problem = "Parameter '" + operation.Parameter +
                      "' is missing; formula restore skipped.";
            return false;
        }

        var check = AgentFamilyUndo.CheckFormulaState(parameter.Formula, operation, force);
        if (check == FamilyUndoCheckState.AlreadyRestored)
            return true;

        if (check == FamilyUndoCheckState.Conflict)
        {
            isConflict = true;
            problem = "Conflict: formula of '" + operation.Parameter +
                      "' was changed after the operation (current '" +
                      AgentFamilyUndo.NormalizeFormula(parameter.Formula) + "', expected '" +
                      AgentFamilyUndo.NormalizeFormula(operation.ExpectedFormula) +
                      "'). Pass force=true to restore anyway.";
            return false;
        }

        if (!dryRun)
        {
            manager.SetFormula(
                parameter,
                string.IsNullOrEmpty(operation.Formula) ? null : operation.Formula);
        }

        changed = true;
        return true;
    }

    /// <summary>Формирует человекочитаемую сводку списка операций плана отката семейства.</summary>
    private static string DescribeOps(IReadOnlyList<FamilyUndoOperation> ops)
    {
        var parts = new List<string>(ops.Count);
        foreach (var op in ops)
        {
            parts.Add(op.Kind switch
            {
                "add" => "remove parameter '" + op.Parameter + "'",
                "rename" => "rename '" + op.NewName + "' back to '" + op.Parameter + "'",
                "value" => "restore '" + op.Parameter + "'" +
                           (string.IsNullOrWhiteSpace(op.TypeName)
                               ? string.Empty
                               : " (" + op.TypeName + ")") +
                           " = " + op.Value,
                "formula" => "restore formula of '" + op.Parameter + "'" +
                             (string.IsNullOrWhiteSpace(op.Formula)
                                 ? " (clear)"
                                 : " = " + op.Formula),
                _ => (op.Kind ?? "operation") + " '" + op.Parameter + "'"
            });
        }

        return string.Join("; ", parts);
    }

    /// <summary>Находит загруженное в проект семейство по имени без учёта регистра.</summary>
    private static RevitFamily? ResolveFamilyByName(Document document, string? familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
            return null;

        var collector = new FilteredElementCollector(document).OfClass(typeof(RevitFamily));
        foreach (var element in collector)
        {
            if (element is RevitFamily family &&
                string.Equals(family.Name, familyName, StringComparison.OrdinalIgnoreCase))
            {
                return family;
            }
        }

        return null;
    }
}
