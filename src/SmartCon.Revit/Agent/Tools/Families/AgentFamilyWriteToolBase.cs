using System.Text.Json;
using Autodesk.Revit.DB;
using RevitFamily = Autodesk.Revit.DB.Family;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.Revit.Agent.Tools.Write;

namespace SmartCon.Revit.Agent.Tools.Families;

/// <summary>
/// Write pipeline for family-document tools (H1d). Unlike project write tools it
/// does not wrap the work in a project transaction: EditFamily and LoadFamily are
/// forbidden while the project document is modifiable, so each tool owns the whole
/// lifecycle — open, backup, family transaction, load-back, read-back, close.
/// The response envelope is the same as for every write tool:
/// {success, errorCode, message, data:{changed, skipped, failed, sections, changeSetId}}.
/// </summary>
public abstract class AgentFamilyWriteToolBase : AgentWriteToolBase
{
    protected AgentFamilyWriteToolBase(
        IRevitContext revitContext,
        ITransactionService transactions,
        IAgentChangeSetStore changeSets)
        : base(revitContext, transactions, changeSets)
    {
    }

    protected override bool ManagesOwnTransactions => true;

    protected sealed override void Apply(
        Document doc,
        JsonElement args,
        WriteOutcome outcome,
        bool dryRun,
        CancellationToken ct) =>
        throw new InvalidOperationException(
            "Family tools run through ExecuteOutsideTransaction.");

    protected override void ExecuteOutsideTransaction(
        Document document,
        JsonElement args,
        bool dryRun,
        WriteOutcome outcome,
        CancellationToken ct)
    {
        AgentFamilySession? session = null;
        var sections = new List<SectionReport>();
        try
        {
            var family = AgentFamilyReader.ResolveFamily(
                document,
                TryGetLong(args, "familyId"),
                AgentJson.GetString(args, "familyName"),
                AgentJson.GetString(args, "familyUniqueId"),
                out var errorCode,
                out var message);
            if (family is null)
            {
                outcome.Success = false;
                outcome.ErrorCode = errorCode;
                outcome.Message = message;
                return;
            }

            var familyId = family.Id.GetValue();
            var familyUniqueId = family.UniqueId;
            outcome.Data["familyId"] = familyId;
            outcome.Data["familyUniqueId"] = familyUniqueId;
            DescribeBlastRadius(document, family, outcome, dryRun);

            string? backupPath = null;
            string? sourceBackupPath = null;
            if (!dryRun
                && !AgentFamilySession.TryCreateBackup(
                    document,
                    family,
                    outcome,
                    out backupPath,
                    out sourceBackupPath,
                    Context))
            {
                return;
            }

            // The backup round-trip may invalidate the Family wrapper; re-resolve the
            // element by id before editing (I-05: no Element references across operations).
            var familyForEdit = document.GetElement(
                SmartCon.Core.Compatibility.ElementIdCompat.Create(familyId)) as RevitFamily;
            if (familyForEdit is null)
            {
                outcome.Success = false;
                outcome.ErrorCode = "family_not_found";
                outcome.Message = "The family disappeared from the project while the backup " +
                                  "was being created. Nothing was changed.";
                return;
            }

            // Снимаем read-only снимок состояния проекта ДО открытия и перезагрузки семейства (если нужно тулу).
            var preEditState = BeforeFamilyEdit(document, familyForEdit, args, outcome, dryRun);

            session = AgentFamilySession.Open(document, familyForEdit, outcome, Context);
            if (session is null)
                return;

            session.SetBackup(backupPath, sourceBackupPath);

            using var transaction = new Transaction(
                session.FamilyDoc,
                OperationName(Definition.Name, dryRun));
            var started = false;
            try
            {
                transaction.Start();
                started = true;
                ApplyInFamilyDocument(session, args, outcome, dryRun, ct);

                // A dry run and any no-op/failed batch must not reach the project:
                // rolling back also discards half-created parameters (for example a
                // failed initialValue) that the tool could not report as changed.
                if (dryRun || outcome.AffectedCount == 0)
                {
                    var rollbackStatus = transaction.RollBack();
                    started = false;
                    if (dryRun && rollbackStatus != TransactionStatus.RolledBack)
                    {
                        outcome.Success = false;
                        outcome.ErrorCode = "dry_run_rollback_failed";
                        outcome.Message =
                            "Revit did not roll back the dry-run transaction (" + rollbackStatus +
                            "). Re-read the family before applying; a change may have leaked.";
                        MoveChangedToSkipped(outcome);
                        outcome.AffectedCount = 0;
                        outcome.ModelChanged = false;
                        AddExternalFileWarning(outcome);
                        session.MarkEditSection(Definition.Name, dryRun, 0);
                        return;
                    }
                }
                else
                {
                    // Revit may refuse the commit through failure handling and
                    // return RolledBack. Reporting success then would announce
                    // changes that never reached the family, and LoadFamily with
                    // overwriteParameterValues would rewrite project values.
                    var commitStatus = transaction.Commit();
                    started = false;
                    if (commitStatus != TransactionStatus.Committed)
                    {
                        outcome.Success = false;
                        outcome.ErrorCode = "transaction_rolled_back";
                        outcome.Message =
                            "Revit did not commit the family transaction (" + commitStatus +
                            "). Nothing was changed; see the warnings for details.";
                        MoveChangedToSkipped(outcome);
                        outcome.AffectedCount = 0;
                        outcome.ModelChanged = false;
                        AddExternalFileWarning(outcome);
                        session.MarkEditSection(Definition.Name, dryRun, 0);
                        return;
                    }
                }

                started = false;
            }
            catch (OperationCanceledException)
            {
                if (started && transaction.HasStarted())
                    transaction.RollBack();

                throw;
            }
            catch (Exception ex)
            {
                if (started && transaction.HasStarted())
                    transaction.RollBack();

                outcome.Success = false;
                outcome.ErrorCode ??= "transaction_rolled_back";
                outcome.Message =
                    "The family transaction was rolled back (" + ex.GetType().Name + ": " +
                    ex.Message + "). Nothing was changed in the project.";
                MoveChangedToSkipped(outcome);
                outcome.AffectedCount = 0;
                outcome.ModelChanged = false;
                AddExternalFileWarning(outcome);
                session.MarkEditSection(Definition.Name, dryRun, 0);
                return;
            }

            session.MarkEditSection(Definition.Name, dryRun, outcome.AffectedCount);
            outcome.ModelChanged = false;

            if (dryRun || outcome.AffectedCount == 0)
            {
                if (dryRun)
                    AfterFamilyDryRun(preEditState, outcome);
                return;
            }

            if (!session.TryLoadBack(outcome))
            {
                MoveChangedToSkipped(outcome);
                outcome.AffectedCount = 0;
                outcome.ModelChanged = false;
                outcome.Items.Clear();
                return;
            }

            // Пост-обработка на стороне проекта после успешного LoadFamily (например, восстановление проектных значений).
            AfterFamilyLoadBack(document, session.FamilyName, preEditState, outcome);

            outcome.ModelChanged = true;

            // LoadFamily deletes and recreates the family element: the id the
            // caller passed is no longer valid. Return the new key together with
            // the previous one so multi-step plans and the model can re-target.
            if (session.LoadedFamilyId.HasValue)
            {
                outcome.Data["previousFamilyId"] = familyId;
                outcome.Data["familyId"] = session.LoadedFamilyId.Value;
                outcome.Data["familyIdChanged"] =
                    session.LoadedFamilyId.Value != familyId;
                if (session.LoadedFamilyId.Value != familyId)
                {
                    outcome.Data["familyIdNote"] =
                        "familyId and familyUniqueId are not stable: Revit recreates the family " +
                        "element on load-back, so both change. Use familyName for follow-up " +
                        "calls, or the ids returned in this response (previous ones are in " +
                        "previousFamilyId/previousFamilyUniqueId).";
                }
            }

            if (!string.IsNullOrEmpty(session.LoadedFamilyUniqueId))
            {
                outcome.Data["previousFamilyUniqueId"] = familyUniqueId;
                outcome.Data["familyUniqueId"] = session.LoadedFamilyUniqueId!;
            }

            // Сохраняем элемент отката с пост-load идентификаторами, чтобы undo и аудит ссылались на актуальное семейство.
            if (outcome.Items.Count == 0)
            {
                outcome.Items.Add(new ChangeItem
                {
                    UniqueId = !string.IsNullOrEmpty(session.LoadedFamilyUniqueId)
                        ? session.LoadedFamilyUniqueId!
                        : familyUniqueId,
                    ElementId = session.LoadedFamilyId ?? familyId,
                    ParameterName = "family",
                    OldValue = session.BuildUndoPayload(),
                    NewValue = session.FamilyName,
                    Status = ChangeStatus.Applied
                });
                outcome.Description = "Family '" + session.FamilyName + "' (" +
                                      Definition.Name + "); backup: " +
                                      (session.BackupPath ?? "unavailable");
            }

            try
            {
                session.VerifyReadBack(outcome);
            }
            catch (Exception ex)
            {
                outcome.Success = false;
                outcome.ErrorCode ??= "read_back_failed";
                outcome.Warnings.Add(
                    "The change was applied, but the read-back check failed: " +
                    ex.GetType().Name + ": " + ex.Message + ". The change set is kept so " +
                    "undo_last can revert the change.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            outcome.Success = false;
            outcome.ErrorCode ??= "tool_failed";
            outcome.Message = ex.GetType().Name + ": " + ex.Message;
            outcome.ModelChanged = false;
        }
        finally
        {
            if (session is not null)
            {
                session.Dispose();
                sections.AddRange(session.Sections);
                outcome.Data["family"] = session.FamilyName;
                if (session.BackupPath is not null)
                    outcome.Data["backupPath"] = session.BackupPath;
                if (session.SourceBackupPath is not null)
                    outcome.Data["sourceBackupPath"] = session.SourceBackupPath;
            }

            outcome.Data["sections"] = sections;
        }
    }

    /// <summary>
    /// Необязательный перехватчик ДО открытия документа семейства (например, для снимка существующих
    /// проектных значений параметров до <c>LoadFamily</c>). По умолчанию ничего не делает.
    /// </summary>
    private protected virtual object? BeforeFamilyEdit(
        Document projectDoc,
        RevitFamily family,
        JsonElement args,
        WriteOutcome outcome,
        bool dryRun) => null;

    /// <summary>
    /// Необязательный перехватчик ПОСЛЕ завершения <c>dryRun</c> (когда уже известен список
    /// валидных изменений в <see cref="WriteOutcome.Batch"/>). По умолчанию ничего не делает.
    /// </summary>
    private protected virtual void AfterFamilyDryRun(object? state, WriteOutcome outcome)
    {
    }

    /// <summary>
    /// Необязательный перехватчик СРАЗУ ПОСЛЕ успешной перезагрузки семейства в проект (<c>LoadFamily</c>)
    /// и ДО read-back верификации. По умолчанию ничего не делает.
    /// </summary>
    private protected virtual void AfterFamilyLoadBack(
        Document projectDoc,
        string familyName,
        object? state,
        WriteOutcome outcome)
    {
    }

    /// <summary>
    /// Applies the tool operation inside the family-document transaction. Must add
    /// per-item reports to <see cref="WriteOutcome.Batch"/> and expectations for the
    /// post-load-back verification. A dry run is always rolled back by the base.
    /// </summary>
    private protected abstract void ApplyInFamilyDocument(
        AgentFamilySession session,
        JsonElement args,
        WriteOutcome outcome,
        bool dryRun,
        CancellationToken ct);

    protected static long? TryGetLong(JsonElement args, string property)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var result))
        {
            return null;
        }

        return result;
    }

    private static void DescribeBlastRadius(
        Document document,
        RevitFamily family,
        WriteOutcome outcome,
        bool dryRun)
    {
        var typeIds = new HashSet<long>();
        foreach (var typeId in family.GetFamilySymbolIds())
            typeIds.Add(typeId.GetValue());

        var affected = 0;
        var samples = new List<long>();
        if (typeIds.Count > 0)
        {
            // Ограничиваем коллектор экземплярами семейств вместо полного перебора всех элементов модели.
            foreach (var element in new FilteredElementCollector(document)
                         .OfClass(typeof(FamilyInstance)))
            {
                var typeId = element.GetTypeId();
                if (typeId == ElementId.InvalidElementId)
                    continue;

                if (!typeIds.Contains(typeId.GetValue()))
                    continue;

                affected++;
                if (samples.Count < 10)
                    samples.Add(element.Id.GetValue());
            }
        }

        outcome.Data["familyReload"] = true;
        outcome.Data["blastRadius"] = new
        {
            affectedTypes = typeIds.Count,
            affectedInstances = affected,
            sampleInstanceIds = samples,
            countCapped = false,
            undoReturnsAllInstances = true,
            familyReload = true,
            projected = true,
            dryRun,
            note = "Conservative projection: a family edit reloads every type on success; " +
                   "parts, assemblies, nested families and linked models are not counted."
        };
        outcome.Warnings.Add(
            "Family edit would reload the family: " + affected + " instance(s) across " +
            typeIds.Count + " type(s) are affected on load-back; familyId/uniqueId change " +
            "after load-back.");
    }

    protected static void MoveChangedToSkipped(WriteOutcome outcome)
    {
        foreach (var report in outcome.Batch.Changed)
        {
            report.Reason = "Transaction rolled back — the change was not applied.";
            outcome.Batch.Skipped.Add(report);
        }

        outcome.Batch.Changed.Clear();
    }

    private static void AddExternalFileWarning(WriteOutcome outcome)
    {
        if (outcome.Data.ContainsKey("sharedDefinitionCreatedInFile"))
        {
            outcome.Warnings.Add(
                "The shared parameter definition was already created in the shared " +
                "parameter file before the rollback and remains there; remove it manually " +
                "if the family should not use it.");
        }
    }
}