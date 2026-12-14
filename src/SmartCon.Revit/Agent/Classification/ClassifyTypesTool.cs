using System.Text.Json;
using Autodesk.Revit.DB;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Agent;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.Revit.Agent.Tools;

namespace SmartCon.Revit.Agent.Classification;

/// <summary>
/// Proposes a classification code for every selected element type from the
/// table loaded in the document - the equivalent of a designer opening the
/// «Код по классификатору» picker for each type. Read-only: it returns the
/// proposals, the uncertain ones and a READY set_parameters argument; the write
/// itself goes through the normal gated path. The snapshot is copied off the
/// Revit thread in one hop, the semantic matching awaits off it (I-05).
/// </summary>
public sealed partial class ClassifyTypesTool : IAgentTool
{
    public const string ToolName = "classify_types";


    private const string DecisionCallFailedHint =
        "The decision model call failed or timed out. [Action: retry classify_types " +
        "with a smaller selection (maxFamilies 5-10, familyIds or nameContains narrow " +
        "it), or pick the codes manually - list_classification_entries shows the " +
        "table, set_parameters writes the chosen code]";

    private const string DecisionUnavailableHint =
        "The decision model is not available, so codes cannot be proposed automatically. " +
        "Tell the user the small decision model is not configured; the codes can still be " +
        "picked manually - list_classification_entries shows the table, set_parameters " +
        "writes the chosen code";

    private const string TableNotLoadedMessage =
        "No classification table is loaded in this document, so there are no codes to read. " +
        "Tell the user that the classifier is not loaded (Revit: Manage > Classification " +
        "Settings; older versions: Manage > Additional Settings > Assembly Code). If the " +
        "user names a classifier file, load it with load_classification_table(path); never " +
        "pick codes from memory or by analogy.";

    private readonly IRevitContext _revitContext;
    private readonly AgentClassificationMatcher _matcher;

    public ClassifyTypesTool(IRevitContext revitContext, AgentSemanticRanker ranker)
    {
        _revitContext = revitContext ?? throw new ArgumentNullException(nameof(revitContext));
        _matcher = new AgentClassificationMatcher(
            ranker ?? throw new ArgumentNullException(nameof(ranker)));
        Definition = BuildDefinition();
    }

    public AgentToolDefinition Definition { get; }

    public async Task<ToolResult> ExecuteAsync(
        AgentToolContext context,
        JsonElement args,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var expectedDocumentId = context.DocumentId;
        var snapshot = await context.Revit
            .RaiseAsync(_ => CollectOnRevitThread(expectedDocumentId, args, ct), ct)
            .ConfigureAwait(false);
        return await RunAsync(snapshot, ct).ConfigureAwait(false);
    }

    /// <summary>Test seam: the same pipeline without marshaling.</summary>
    internal async Task<ToolResult> ExecuteForTestsAsync(
        Document doc,
        JsonElement args,
        CancellationToken ct)
    {
        var snapshot = Collect(doc, args, ct);
        return await RunAsync(snapshot, ct).ConfigureAwait(false);
    }

    private async Task<ToolResult> RunAsync(ClassifySnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Failure is not null)
            return snapshot.Failure;

        var options = new ClassifyOptions(
            snapshot.Args.MinScore,
            snapshot.Args.CandidateDepth,
            snapshot.Args.Instructions);

        // The budgets are applied to WHOLE families before the matching: a
        // family cut in the middle would report a code it never gave to all of
        // its types. Families are taken in order; one that does not fit the
        // remaining budget is named in the payload instead of being halved.
        var groups = AgentClassificationTexts.GroupTypes(snapshot.Types).ToList();
        var familiesTotal = groups.Count;
        var typeBudget = snapshot.Args.MaxTypes;
        var processed = new List<ClassifyFamilyGroup>(groups.Count);
        var notProcessed = new List<ClassifyFamilyGroup>();
        foreach (var group in groups)
        {
            if (processed.Count >= snapshot.Args.MaxFamilies || group.Types.Count > typeBudget)
            {
                notProcessed.Add(group);
                continue;
            }

            processed.Add(group);
            typeBudget -= group.Types.Count;
        }

        groups = processed;
        var truncated = notProcessed.Count > 0;

        // Progress logging without a long-lived scope: the matching awaits the
        // decision channel for minutes (C15), so only short state lines.
        SmartConLogger.Debug(
            "classify_types snapshot: " + snapshot.Types.Count + " type(s), " + familiesTotal +
            " famil" + (familiesTotal == 1 ? "y" : "ies") + ", table " +
            snapshot.Table.Entries.Count + " row(s), not writable " + snapshot.SkippedNotWritable +
            (truncated ? ", truncated (" + notProcessed.Count + " families left)" : string.Empty));

        var result = await MatchInChunksAsync(groups, snapshot.Table, options, ct).ConfigureAwait(false);
        if (result.Error is not null)
            return DecisionFailed(result);

        SmartConLogger.Debug(
            "classify_types done: proposed " + CountOf(result, ClassifyTypeStatus.Proposed) +
            ", uncertain " + (CountOf(result, ClassifyTypeStatus.LowConfidence) +
                              CountOf(result, ClassifyTypeStatus.NoConfidence) +
                              CountOf(result, ClassifyTypeStatus.NoCandidates)) +
            ", decisionCalls " + result.DecisionCalls +
            (result.Incomplete ? ", INCOMPLETE" : string.Empty));

        var warnings = result.Warnings.Concat(snapshot.Warnings).ToList();
        var payload = BuildPayload(
            snapshot, groups, result, truncated, familiesTotal, notProcessed,
            AgentClassificationBudget.Normalize(_matcher.QuestionBudget),
            AgentClassificationBudget.EstimateQuestions(groups));
        var message = payload.Message;
        return ToolResult.Ok(
                payload.Data,
                message,
                affectedCount: payload.AffectedCount,
                warnings: warnings.Count == 0 ? null : warnings)
            .WithDocumentVersion(snapshot.DocumentVersion);
    }

    /// <summary>
    /// Runs the matcher in chunks bounded by the QUESTION budget (S.49, #534):
    /// the session fb3b66f6 died on 416 prompts of one call, while narrow
    /// calls answered in seconds. One family counts as 1 + its types; a single
    /// family above the budget is never deferred - it goes alone so the run
    /// cannot loop. A failed chunk never sinks the whole run; only a run where
    /// every chunk failed is an error (S.46, #531).
    /// </summary>
    private async Task<ClassifyMatchResult> MatchInChunksAsync(
        IReadOnlyList<ClassifyFamilyGroup> groups,
        AgentClassificationTable table,
        ClassifyOptions options,
        CancellationToken ct)
    {
        var budget = AgentClassificationBudget.Normalize(_matcher.QuestionBudget);
        var estimated = AgentClassificationBudget.EstimateQuestions(groups);
        if (estimated <= budget)
            return await _matcher.MatchAsync(groups, table, options, ct).ConfigureAwait(false);

        var chunks = AgentClassificationBudget.ChunkByQuestionBudget(groups, budget, out var oversized);
        var succeeded = new List<ClassifyMatchResult>();
        var failedNames = new List<string>();
        var failedCalls = 0;
        string? firstError = null;
        string? firstErrorDetail = null;
        foreach (var chunk in chunks)
        {
            var chunkResult = await _matcher.MatchAsync(chunk, table, options, ct).ConfigureAwait(false);
            if (chunkResult.Error is not null)
            {
                firstError ??= chunkResult.Error;
                firstErrorDetail ??= chunkResult.ErrorDetail;
                failedCalls += chunkResult.DecisionCalls;
                failedNames.AddRange(chunk.Select(family => family.FamilyName));
                continue;
            }

            succeeded.Add(chunkResult);
        }

        var oversizedWarning = oversized.Count > 0
            ? "Family(ies) whose own question load exceeds the budget of " + budget +
              " went as single chunks: " +
              string.Join(", ", oversized.Select(family =>
                  family.FamilyName + " (" + AgentClassificationBudget.EstimateQuestions(family) + ")").Take(5)) +
              ". [Action: narrow them with typeIds or nameContains if their chunks keep failing]"
            : null;

        if (succeeded.Count == 0)
        {
            // A channel that is disabled/not configured stays what it is, no
            // matter how many families were asked: "batch too large" would blame
            // the size for a configuration problem (S.46 review, #531).
            var batchTooLarge = chunks.Count > 1
                                && oversized.Count < chunks.Count
                                && firstError != "decision_unavailable";
            return new ClassifyMatchResult
            {
                Error = batchTooLarge ? "decision_batch_too_large" : firstError,
                ErrorDetail = firstErrorDetail,
                Incomplete = true,
                NotProcessed = failedNames.ToArray(),
                Warnings = oversizedWarning is null ? Array.Empty<string>() : new[] { oversizedWarning },
                DecisionCalls = failedCalls
            };
        }

        var warnings = new List<string>();
        if (failedNames.Count > 0)
        {
            warnings.Add(
                "The decision layer failed for " + failedNames.Count + " of " + groups.Count +
                " families (auto-split into " + chunks.Count + " chunks by the question budget of " +
                budget + "; estimated " + estimated + " questions): " +
                string.Join(", ", failedNames.Take(10)) + (failedNames.Count > 10 ? " …" : string.Empty) +
                ". [Action: re-run classify_types narrowed to these families or pick their codes manually]");
        }
        if (oversizedWarning is not null)
            warnings.Add(oversizedWarning);

        var anyIncomplete = failedNames.Count > 0 || succeeded.Any(chunk => chunk.Incomplete);
        // Переупаковываем элементы из всех чанков в минимальное число батчей (до 500 на вызов set_parameters),
        // чтобы не дробить 100–500 типоразмеров на множество мелких вызовов.
        var repackedBatches = AgentClassificationMatcher.RepackSetParameterBatches(
            succeeded.SelectMany(chunk => chunk.SetParameterBatches).SelectMany(batch => batch));
        return new ClassifyMatchResult
        {
            Types = succeeded.SelectMany(chunk => chunk.Types).ToArray(),
            Assignments = succeeded.SelectMany(chunk => chunk.Assignments).ToArray(),
            SetParameterBatches = repackedBatches,
            Incomplete = anyIncomplete,
            NotProcessed = succeeded.SelectMany(chunk => chunk.NotProcessed)
                .Concat(failedNames)
                .ToArray(),
            Warnings = warnings.Concat(succeeded.SelectMany(chunk => chunk.Warnings)).ToArray(),
            DecisionUsed = succeeded.Any(chunk => chunk.DecisionUsed),
            DecisionCalls = succeeded.Sum(chunk => chunk.DecisionCalls) + failedCalls,
            FamiliesProcessed = succeeded.Sum(chunk => chunk.FamiliesProcessed),
            AlreadySetItems = succeeded.SelectMany(chunk => chunk.AlreadySetItems).Take(50).ToArray()
        };
    }

    private ToolResult DecisionFailed(ClassifyMatchResult result)
    {
        var detail = string.IsNullOrEmpty(result.ErrorDetail)
            ? string.Empty
            : " " + result.ErrorDetail + ".";
        var budget = AgentClassificationBudget.Normalize(_matcher.QuestionBudget);
        var batchTooLarge = result.Error == "decision_batch_too_large";
        var hint = batchTooLarge
            ? "The decision model did not answer even after the run was auto-split into chunks " +
              "by the question budget of " + budget + ". [Action: re-run classify_types with " +
              "maxFamilies=5..10 per call (familyIds/nameContains narrow it) or pick the codes " +
              "manually - list_classification_entries shows the table, set_parameters writes " +
              "the chosen code]"
            : result.Error == "decision_unavailable"
                ? DecisionUnavailableHint
                : DecisionCallFailedHint;
        SmartConLogger.Warn(
            "classify_types: the decision layer failed (" + result.Error + detail + "). " +
            "[Action: " + hint + "]");
        return ToolResult.Fail(
            result.Error!,
            result.Error + ": the decision layer did not answer." + detail + " " + hint + ".",
            warnings: result.Warnings.Count == 0 ? null : result.Warnings,
            data: AgentJson.Serialize(new
            {
                decisionUsed = false,
                reason = result.Error,
                detail = result.ErrorDetail,
                questionBudget = AgentClassificationBudget.Normalize(_matcher.QuestionBudget),
                hint = hint
            }));
    }

    private ClassifySnapshot CollectOnRevitThread(
        string expectedDocumentId,
        JsonElement args,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var activeDocument = _revitContext.TryGetDocument();
        var routedId = AgentJson.GetString(args, "documentId");
        var routedToBackground = !string.IsNullOrEmpty(routedId)
                                 && (activeDocument is null || !string.Equals(
                                         AgentDocumentIdentity.GetDocumentId(activeDocument),
                                         routedId,
                                         StringComparison.Ordinal));
        var document = ResolveDocument(activeDocument, args);
        if (document is null)
        {
            return ClassifySnapshot.Failed(routedToBackground
                ? ToolResult.Fail(
                    "model_not_open",
                    "No background model is open with documentId '" + routedId + "'. " +
                    "Call open_model_background(path=...) first and pass the documentId " +
                    "it returns.")
                : ToolResult.Fail(
                    "no_active_document",
                    "No Revit project document is open. Open a project and try again."));
        }

        if (!routedToBackground
            && !string.IsNullOrEmpty(expectedDocumentId)
            && !string.Equals(
                AgentDocumentIdentity.GetDocumentId(document),
                expectedDocumentId,
                StringComparison.Ordinal))
        {
            return ClassifySnapshot.Failed(ToolResult.Fail(
                "document_changed",
                "The active document changed while the request was running. " +
                "Start a new request in the current document."));
        }

        try
        {
            var version = AgentDocumentState.Capture(document);
            var snapshot = Collect(document, args, ct);
            snapshot.DocumentVersion = version;
            if (snapshot.Failure is not null
                && snapshot.Failure.ErrorCode is not null
                && snapshot.Failure.ErrorCode.EndsWith("_not_found", StringComparison.Ordinal))
            {
                snapshot.Failure = snapshot.Failure.WithMessageSuffix(
                    AgentDocumentState.NotFoundHint(version));
            }

            return snapshot;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SmartConLogger.Error(
                "Agent tool '" + Definition.Name + "' failed: " +
                ex.GetType().Name + ": " + ex.Message);
            return ClassifySnapshot.Failed(ToolResult.Fail(
                "tool_failed",
                ex.GetType().Name + ": " + ex.Message));
        }
    }

    private static Document? ResolveDocument(Document? activeDocument, JsonElement args)
    {
        var routedId = AgentJson.GetString(args, "documentId");
        if (string.IsNullOrEmpty(routedId))
            return activeDocument;

        if (AgentBackgroundDocuments.TryResolve(routedId!, out var backgroundDocument))
            return backgroundDocument;

        if (activeDocument is not null
            && string.Equals(
                AgentDocumentIdentity.GetDocumentId(activeDocument),
                routedId,
                StringComparison.Ordinal))
        {
            return activeDocument;
        }

        return null;
    }

    private static AgentToolDefinition BuildDefinition()
    {
        const string schema = @"{""type"":""object"",""properties"":{" +
            @"""documentId"":{""type"":""string"",""description"":""Background model routing: the documentId returned by open_model_background; omit for the active document""}," +
            @"""categories"":{""type"":""array"",""items"":{""type"":""string""},""description"":""OST_ enum names or localized display names; only types of these categories""}," +
            @"""familyIds"":{""type"":""array"",""items"":{""type"":""integer""},""description"":""Only types of these (loadable) families""}," +
            @"""typeIds"":{""type"":""array"",""items"":{""type"":""integer""},""description"":""Only these element type ids""}," +
            @"""nameContains"":{""type"":""string"",""description"":""Case-insensitive substring of the family or type name""}," +
            @"""onlyEmpty"":{""type"":""boolean"",""default"":true,""description"":""true: only types whose Assembly Code is empty; false: also types that already have a code (reported as current)""}," +
            @"""placedOnly"":{""type"":""boolean"",""default"":false,""description"":""true: only types that have at least one placed instance in the model (skips unplaced library types)""}," +
            @"""parentCode"":{""type"":""string"",""description"":""Restrict candidate codes to one branch of the loaded classification table (same syntax as list_classification_entries)""}," +
            @"""parentCodes"":{""type"":""array"",""items"":{""type"":""string""},""description"":""Restrict candidate codes to these branches of the loaded classification table (e.g. a discipline branch plus shared fixture branches)""}," +
            @"""maxTypes"":{""type"":""integer"",""default"":2000,""maximum"":2000,""description"":""At most this many types per call; a family is never cut in the middle""}," +
            @"""textParameters"":{""type"":""array"",""items"":{""type"":""string""},""description"":""Extra parameter names (type or instance scope) whose values join the matching text""}," +
            @"""maxFamilies"":{""type"":""integer"",""default"":600,""maximum"":600,""description"":""At most this many families per call; families left out are named in notProcessed. The run is auto-split into chunks by a QUESTION budget (default 40 prompts: 1 per family + 1 per type; SMARTCON_DECIDER_MAX_QUESTIONS tunes it per model); a chunk the decision model does not answer is named in warnings, not lost""}," +
            @"""minScore"":{""type"":""number"",""minimum"":0,""maximum"":1,""default"":0.5,""description"":""Below this score a proposal lands in uncertain""}," +
            @"""candidateDepth"":{""type"":""integer"",""minimum"":2,""maximum"":15,""default"":6,""description"":""How many codes survive the per-family stage""}," +
            @"""instructions"":{""type"":""string"",""description"":""Extra selection context for the decision model, max 1500 chars""}},""additionalProperties"":false}";

        return new AgentToolDefinition
        {
            Name = ToolName,
            Description =
                "Proposes a classification code (Assembly Code) for element types from the " +
                "classification table LOADED IN THE DOCUMENT - one call for the whole " +
                "selection instead of matching types one by one. Selects types (categories, " +
                "familyIds, typeIds, nameContains; onlyEmpty default true) - only those that can " +
                "store the code: tags, view types, styles and other types without the field are " +
                "left out and counted in selection.skippedNotWritable. Semantically " +
                "picks a leaf code per family and per type and returns assignments " +
                "(family -> code + breadcrumb + typeIds), uncertain items and a READY setParameters " +
                "argument (items with elementId=TYPE id, parameter=UNIFORMAT_CODE, " +
                "scope=type) - then call set_parameters with it (dryRun first). " +
                "A proposed code whose top-level branch shares no word with the family name " +
                "while another branch does is demoted to uncertain (branch guard): the family " +
                "name is the textual evidence the run owns, and a code of another discipline " +
                "never reaches setParameters. " +
                "classification_table_not_loaded means the document has no classifier: " +
                "tell the user instead of guessing a code. Read-only: writes nothing itself.",
            Risk = AgentToolRisk.Read,
            SupportsDryRun = false,
            SupportsBulk = true,
            Category = "Read",
            Pack = "semantic",
            AlwaysStoreResult = true,
            TimeoutMs = 600000,
            InputSchemaJson = schema
        };
    }
}
