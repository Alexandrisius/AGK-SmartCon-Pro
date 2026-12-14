using System.Diagnostics;
using System.Text.Json;
using SmartCon.Agent.Services.Llm;
using SmartCon.Agent.Services.Tools;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Agent;
using SmartCon.Core.Services.Interfaces.Agent;
using SmartCon.UI;

namespace SmartCon.Agent.Services;

public sealed partial class AgentOrchestrator
{
    private readonly IAgentLlmClient _llm;
    private readonly IToolExecutor _toolExecutor;
    private readonly IToolRegistry _toolRegistry;
    private readonly IAgentConversationStore _conversationStore;
    private readonly IAgentAuditLog _auditLog;
    private readonly IAgentProjectContextProvider _projectContextProvider;
    private readonly AgentLlmSettings _settings;
    private readonly AgentSessionContext _sessionContext;
    private readonly AgentPromptBuilder _promptBuilder;
    private readonly IAgentToolCallStore? _toolCallStore;
    private readonly IAgentUsageStore? _usageStore;
    private readonly IAgentWorkingStateStore? _workingStateStore;
    private readonly IAgentToolResultBlobStore? _toolResultBlobStore;
    private readonly IAgentContextCompactor? _contextCompactor;
    private readonly IAgentCompactionStore? _compactionStore;
    private readonly IAgentSessionToolStateStore? _sessionToolStateStore;

    /// <summary>
    /// Paging-storm guard per conversation (S.45): unlike the per-turn loop
    /// guard it survives user messages, because the observed storm spanned
    /// three turns and every reply reset the counters.
    /// </summary>
    private readonly Dictionary<Guid, PaginationGuard> _paginationGuards = new();

    public AgentOrchestrator(
        IAgentLlmClient llm,
        IToolExecutor toolExecutor,
        IToolRegistry toolRegistry,
        IAgentConversationStore conversationStore,
        IAgentAuditLog auditLog,
        IAgentProjectContextProvider projectContextProvider,
        AgentLlmSettings settings,
        AgentSessionContext sessionContext,
        AgentPromptBuilder promptBuilder,
        IAgentToolCallStore? toolCallStore = null,
        IAgentUsageStore? usageStore = null,
        IAgentWorkingStateStore? workingStateStore = null,
        IAgentToolResultBlobStore? toolResultBlobStore = null,
        IAgentContextCompactor? contextCompactor = null,
        IAgentCompactionStore? compactionStore = null,
        IAgentSessionToolStateStore? sessionToolStateStore = null)
    {
        _llm = llm ?? throw new ArgumentNullException(nameof(llm));
        _toolExecutor = toolExecutor ?? throw new ArgumentNullException(nameof(toolExecutor));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _conversationStore = conversationStore ?? throw new ArgumentNullException(nameof(conversationStore));
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _projectContextProvider = projectContextProvider
            ?? throw new ArgumentNullException(nameof(projectContextProvider));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _sessionContext = sessionContext ?? throw new ArgumentNullException(nameof(sessionContext));
        _promptBuilder = promptBuilder ?? throw new ArgumentNullException(nameof(promptBuilder));
        _toolCallStore = toolCallStore;
        _usageStore = usageStore;
        _workingStateStore = workingStateStore;
        _toolResultBlobStore = toolResultBlobStore;
        _contextCompactor = contextCompactor;
        _compactionStore = compactionStore;
        _sessionToolStateStore = sessionToolStateStore
            ?? (conversationStore as IAgentSessionToolStateStore);
    }

    public async Task<AgentTurnResult> RunTurnAsync(
        Guid conversationId,
        string userText,
        IReadOnlyList<AgentAttachment> attachments,
        IProgress<AgentProgress>? progress,
        CancellationToken ct)
    {
        var turnStartedAt = Stopwatch.GetTimestamp();
        var usage = AgentUsage.Empty;
        var estimatedPromptTokens = 0;
        var lastContextTokens = 0;
        var lastContextLimit = 0;
        string? lastRequestId = null;
        WorkingState? workingState = null;
        string? persistedToolStateSignature = null;

        try
        {
            var projectContext = await _projectContextProvider.GetAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(_sessionContext.DocumentId)
                && !string.Equals(
                    _sessionContext.DocumentId,
                    projectContext.DocumentId,
                    StringComparison.Ordinal)
                && _sessionContext.ApprovalMode != AgentApprovalMode.ConfirmWrites)
            {
                // The bypass / read-only choice is bound to one document: switching the
                // active document must never inherit a relaxed confirmation policy.
                _sessionContext.ApprovalMode = AgentApprovalMode.ConfirmWrites;
                SmartConLogger.Info(
                    "Agent approval mode reset to ConfirmWrites because the active document changed");
            }

            _sessionContext.DocumentId = projectContext.DocumentId;
            var conversationChanged = _sessionContext.ConversationId != Guid.Empty
                && _sessionContext.ConversationId != conversationId;
            _sessionContext.ConversationId = conversationId;
            if (conversationChanged)
            {
                // Loaded packs belong to the previous conversation: never leak its
                // tool set into a different chat.
                _sessionContext.ResetToolSet();
            }

            if (conversationChanged || !_sessionContext.ToolSetFrozen)
                await RestoreSessionToolStateAsync(conversationId, ct).ConfigureAwait(false);

            persistedToolStateSignature = BuildSessionToolStateSignature();

            var userMessage = AgentMessage.User(userText, attachments);

            // The cached state belongs to the previous conversation: never
            // leak its goal/constraints into a different chat.
            if (conversationChanged)
                _sessionContext.WorkingState = null;

            workingState = await PrepareWorkingStateAsync(
                    conversationId, userText, projectContext, ct)
                .ConfigureAwait(false);

            // The turn context is appended to the history once per turn, before
            // the raw user message. It belongs to the append-only history, so
            // the prefix of the previous request stays cacheable; the per-round
            // status further down is ephemeral and is never persisted.
            await EnsureSessionContextAsync(conversationId, projectContext, ct)
                .ConfigureAwait(false);

            await _conversationStore
                .AppendMessageAsync(
                    conversationId,
                    AgentMessage.System(AgentSystemPrompt.BuildTurnContext(
                        projectContext, _sessionContext.ApprovalMode, workingState)),
                    ct)
                .ConfigureAwait(false);

            await _conversationStore
                .AppendMessageAsync(conversationId, userMessage, ct)
                .ConfigureAwait(false);

            var history = await _conversationStore
                .GetMessagesAsync(conversationId, ct)
                .ConfigureAwait(false);
            var rawHistory = history.ToList();
            var persistedMessageCount = history.Count;
            var checkpoint = await LoadCheckpointAsync(conversationId, ct).ConfigureAwait(false);
            var baseRowId = 0;
            IReadOnlyList<AgentMessage> effectiveHistory = history;
            if (checkpoint is not null && AgentCompactionHash.Validate(checkpoint, history))
            {
                baseRowId = checkpoint.ToRowId;
                effectiveHistory = history.Skip(checkpoint.ToRowId).ToList();
            }
            else if (checkpoint is not null)
            {
                SmartConLogger.Warn(
                    "Agent context: ignored checkpoint " + checkpoint.Id +
                    " because its source prefix changed [Action: the raw history is used; " +
                    "the next turn can create a fresh checkpoint]");
            }

            // No message-count cap: dropping the oldest messages silently is what
            // made a long chat lose its first instruction. The compactor replaces
            // the old prefix with a checkpoint and keeps a token-bounded tail.
            var working = EnsureToolCallPairs(effectiveHistory);
            if (baseRowId > 0)
            {
                working.Insert(0, AgentMessage.System(
                    "<conversation_checkpoint>\n" + checkpoint!.Summary +
                    "\n</conversation_checkpoint>"));
                SmartConLogger.Info(
                    "Agent context: restored checkpoint " + checkpoint!.Id +
                    " (" + checkpoint.ToRowId + " messages covered)");
            }

            var systemMessage = AgentMessage.System(_promptBuilder.BuildStatic());
            var staticHash = AgentPromptHash.ComputeStatic(systemMessage.Content ?? string.Empty);
            var definitions = ResolveToolDefinitions(userText, ct);
            SetActiveToolNames(definitions);
            persistedToolStateSignature = await PersistSessionToolStateIfChangedAsync(
                    conversationId, persistedToolStateSignature, CancellationToken.None)
                .ConfigureAwait(false);
            var toolSetHash = AgentPromptHash.ComputeToolSet(definitions);

            var lastActualPromptTokens = 0;
            var lastRequestedWorkingCount = 0;
            AgentCompactionResult? lastCompaction = null;
            string? lastCompactionId = null;

            Func<IReadOnlyList<AgentMessage>, int> rawEstimator = messages =>
                _sessionContext.TokenCalibration.Apply(
                    AgentTokenEstimator.EstimateRequest(
                        systemMessage.Content, messages, definitions));

            Func<IReadOnlyList<AgentMessage>, int> estimator = messages =>
            {
                var calibrated = rawEstimator(messages);

                // The provider's last prompt_tokens is the floor: a local
                // estimate that came 20-30 % short must not let the next request
                // cross the trigger unnoticed. It applies only before
                // compaction; the compactor measures the shrunken prompt with
                // rawEstimator.
                if (lastActualPromptTokens > 0 && messages.Count > lastRequestedWorkingCount)
                {
                    var floor = lastActualPromptTokens;
                    for (var index = lastRequestedWorkingCount; index < messages.Count; index++)
                        floor += AgentTokenEstimator.Estimate(messages[index]);
                    if (floor > calibrated)
                        calibrated = floor;
                }

                return calibrated;
            };

            var projected = await ProjectHistoryAsync(
                    working, workingState, conversationId, baseRowId, rawHistory,
                    estimator, rawEstimator, ct)
                .ConfigureAwait(false);
            working = projected.Messages;
            UnmarkSkillPacksOutsideProjection(projected);
            if (projected.Changed)
                lastCompaction = projected;
            if (projected.Record is not null)
                lastCompactionId = projected.Record.Id;

            var allowCheckpoint = true;
            var toolCallCount = 0;
            var loopGuard = new LoopGuard();
            var storms = new ToolStormTracker();
            var pagination = PaginationGuardFor(conversationId);
            var resultCache = new Dictionary<string, CachedToolResult>(StringComparer.Ordinal);
            var loopAborted = false;

            // No round or time cap: the turn runs until the model stops, the user
            // presses Stop (ct) or the loop guard aborts a repeating call pattern.
            for (var round = 1; ; round++)
            {
                ct.ThrowIfCancellationRequested();
                var elapsedMinutes = ElapsedMinutes(turnStartedAt);

                if (_sessionContext.PendingToolNames.Count > 0)
                {
                    var previousHash = toolSetHash;
                    definitions = ApplyPendingToolSet();
                    persistedToolStateSignature = await PersistSessionToolStateIfChangedAsync(
                            conversationId, persistedToolStateSignature, CancellationToken.None)
                        .ConfigureAwait(false);
                    toolSetHash = AgentPromptHash.ComputeToolSet(definitions);
                    SmartConLogger.Info(
                        "Agent tool set changed: " + definitions.Count + " tools, " +
                        previousHash.Substring(0, 8) + " -> " + toolSetHash.Substring(0, 8) +
                        ", cache invalidated");
                }

                var reserveTokens = AgentContextStatus.EstimatedTokens + 160;

                var compaction = await CompactContextAsync(
                        working, workingState, conversationId, baseRowId, reserveTokens,
                        rawHistory, allowCheckpoint, estimator, rawEstimator, ct)
                    .ConfigureAwait(false);
                working = compaction.Messages;
                UnmarkSkillPacksOutsideProjection(compaction);
                if (compaction.Changed)
                {
                    lastCompaction = compaction;
                    if (compaction.Record is not null)
                        lastCompactionId = compaction.Record.Id;

                    // Результаты до компакции уже сжаты/удалены из контекста —
                    // сбрасываем локальный трекер шторма и внутриходовый кэш дублей.
                    storms.ForgetResults();
                    resultCache.Clear();

                    // Сообщённый провайдером prompt_tokens описывает промпт до
                    // компакции и больше не задаёт нижнюю границу для сжатого списка.
                    lastActualPromptTokens = 0;
                    lastRequestedWorkingCount = 0;
                }

                if (compaction.CoveredToRowId > baseRowId)
                    baseRowId = compaction.CoveredToRowId;

                if (compaction.Fallback
                    && !compaction.Summarized
                    && compaction.DroppedCount > 0)
                {
                    // The in-memory tail no longer maps to a contiguous raw
                    // prefix; a checkpoint created from it would be invalid.
                    allowCheckpoint = false;
                }

                // The panel shows the working window (500k by default), not the internal
// trigger: compaction starts at window - MaxOutputTokens - status reserve.
                // With an explicit lower threshold (env), show that trigger instead.
                var contextLimit = _settings.ContextThreshold >= 0.999
                    ? _settings.ContextWindowTokens
                    : (int)(Math.Max(
                                 1000,
                                 _settings.ContextWindowTokens
                                 - reserveTokens
                                 - Math.Max(0, _settings.MaxOutputTokens)) *
                             Math.Max(0.3, Math.Min(_settings.ContextThreshold, 1.0)));
                // Measured on the same working set the compactor triggers on;
                // the turn context/status reserve is internal headroom.
                var contextTokens = rawEstimator(working);
                lastContextTokens = contextTokens;
                lastContextLimit = contextLimit;

                var messages = new List<AgentMessage>(working.Count + 1) { systemMessage };
                messages.AddRange(working);

                messages.Add(AgentContextStatus.BuildMessage(
                    round, elapsedMinutes, contextTokens, contextLimit, lastCompaction));
                progress?.Report(AgentProgress.ContextUsage(
                    contextTokens, contextLimit, lastCompaction));
                var roundCompaction = lastCompaction;
                lastCompaction = null;

                var requestedWorkingCount = working.Count;
                // Системное сообщение уже лежит в messages[0], повторно не суммируем.
                var estimatedPrompt = AgentTokenEstimator.EstimateRequest(
                    null, messages, definitions);
                var calibrated = _sessionContext.TokenCalibration.Apply(estimatedPrompt);
                estimatedPromptTokens += estimatedPrompt;
                SmartConLogger.Debug(
                    "Agent prompt estimate: raw=" + estimatedPrompt +
                    ", calibrated=" + calibrated +
                    ", messages=" + working.Count +
                    ", tools=" + definitions.Count);

                progress?.Report(AgentProgress.Status(
                    round == 1
                        ? LanguageManager.GetString("Agent_Status_Thinking") ?? "Thinking…"
                        : LanguageManager.GetString("Agent_Status_Continuing") ?? "Continuing…"));

                RoundCompletion roundResult;
                try
                {
                    roundResult = await RequestRoundCompletionAsync(
                        messages,
                        definitions,
                        conversationId,
                        round,
                        elapsedMinutes,
                        contextTokens,
                        contextLimit,
                        roundCompaction,
                        estimatedPrompt,
                        staticHash,
                        toolSetHash,
                        progress,
                        ct).ConfigureAwait(false);
                }
                catch (AgentLlmException ex) when (ex.IsContextLengthExceeded)
                {
                    var emergency = await RunEmergencyOverflowCompactionAsync(
                            working, workingState, conversationId, baseRowId, reserveTokens,
                            rawHistory, allowCheckpoint, contextTokens, estimatedPrompt, round,
                            estimator, rawEstimator, ct)
                        .ConfigureAwait(false);
                    if (!emergency.Changed)
                        throw;

                    working = emergency.Messages;
                    UnmarkSkillPacksOutsideProjection(emergency);
                    storms.ForgetResults();
                    resultCache.Clear();
                    lastActualPromptTokens = 0;
                    lastRequestedWorkingCount = 0;
                    if (emergency.CoveredToRowId > baseRowId)
                        baseRowId = emergency.CoveredToRowId;
                    if (emergency.Fallback && !emergency.Summarized && emergency.DroppedCount > 0)
                        allowCheckpoint = false;

                    contextTokens = rawEstimator(working);
                    lastContextTokens = contextTokens;
                    messages = new List<AgentMessage>(working.Count + 1) { systemMessage };
                    messages.AddRange(working);
                    messages.Add(AgentContextStatus.BuildMessage(round, elapsedMinutes, contextTokens, contextLimit, emergency));
                    progress?.Report(AgentProgress.ContextUsage(contextTokens, contextLimit, emergency));
                    estimatedPrompt = AgentTokenEstimator.EstimateRequest(null, messages, definitions);

                    roundResult = await RequestRoundCompletionAsync(
                        messages, definitions, conversationId, round, elapsedMinutes, contextTokens,
                        contextLimit, emergency, estimatedPrompt, staticHash, toolSetHash, progress, ct).ConfigureAwait(false);
                }

                var completion = roundResult.Completion;
                usage = Add(usage, roundResult.Usage);
                lastRequestId = roundResult.RequestId ?? lastRequestId;
                if (roundResult.HasActualPromptTokens)
                {
                    lastActualPromptTokens = roundResult.PromptTokens;
                    lastRequestedWorkingCount = requestedWorkingCount;
                }
                else
                {
                    // No usage: the previous floor no longer describes this request.
                    lastActualPromptTokens = 0;
                }

                var persistedCompletion =
                    completion.Message.WithSessionIndex(persistedMessageCount + 1);
                persistedMessageCount++;
                working.Add(persistedCompletion);
                rawHistory.Add(persistedCompletion);
                await _conversationStore
                    .AppendMessageAsync(conversationId, persistedCompletion, ct)
                    .ConfigureAwait(false);

                if (persistedCompletion.ToolCalls.Count == 0)
                {
                    var finalText = persistedCompletion.Content ?? string.Empty;
                    progress?.Report(new AgentProgress
                    {
                        Kind = AgentProgressKind.TurnCompleted,
                        Text = finalText,
                        Usage = usage,
                        ToolCallCount = toolCallCount
                    });

                    await WriteUsageAsync(
                        conversationId, usage, "ok", turnStartedAt,
                        lastRequestId, estimatedPromptTokens, lastContextTokens, lastContextLimit, ct,
                        lastCompactionId).ConfigureAwait(false);

                    return new AgentTurnResult
                    {
                        FinalText = finalText,
                        ToolCallCount = toolCallCount,
                        Rounds = round,
                        Usage = usage
                    };
                }

                foreach (var toolCall in persistedCompletion.ToolCalls)
                {
                    ct.ThrowIfCancellationRequested();
                    toolCallCount++;

                    var startedAt = Stopwatch.GetTimestamp();
                    ToolResult result;
                    string? reuseHandle = null;
                    if (loopAborted)
                    {
                        result = LoopAbortedResult(toolCall.Name);
                    }
                    else
                    {
                        var argumentsJson = toolCall.ArgumentsJson ?? "{}";
                        var exempt = IsLoopGuardExempt(toolCall.Name);
                        var guard = loopGuard.BeforeCall(toolCall.Name, argumentsJson, exempt);
                        if (guard.Action == LoopGuardAction.Abort)
                        {
                            loopAborted = true;
                            SmartConLogger.Info(
                                "Agent loop guard aborted the turn: tool=" + toolCall.Name +
                                ", identicalCalls=" + guard.IdenticalCalls);
                            result = LoopAbortedResult(toolCall.Name);
                        }
                        else if (guard.Action == LoopGuardAction.Block)
                        {
                            SmartConLogger.Info(
                                "Agent loop guard blocked the tool call: tool=" + toolCall.Name +
                                ", identicalCalls=" + guard.IdenticalCalls);
                            result = ToolResult.Fail(
                                "loop_detected",
                                guard.Hint ?? DefaultLoopBlockedHint,
                                data: JsonSerializer.SerializeToElement(new
                                {
                                    identicalCalls = guard.IdenticalCalls
                                }));
                        }
                        else
                        {
                            // Кэш идентичных повторов проверяем ДО PaginationGuard, чтобы дубли
                            // не накручивали счётчик пагинации и корректно блокировались кэшем.
                            if (TryServeCachedResult(
                                    resultCache, toolCall, argumentsJson,
                                    out var cached))
                            {
                                cached.Served++;
                                if (cached.Served >= 2)
                                {
                                    SmartConLogger.Info(
                                        "Agent duplicate-call guard blocked the tool call: tool=" +
                                        toolCall.Name + ", repeats=" + (cached.Served + 1));
                                    result = ToolResult.Fail(
                                        "duplicate_call",
                                        "This exact call already ran twice in this turn and its " +
                                        "result is unchanged — it is refused now. [Action: do not " +
                                        "call it again; the result is already in the conversation " +
                                        "above (read_tool_result pages the stored payload). Move on " +
                                        "to the next step of the task — for a fill task that is " +
                                        "the set_parameters dry run]");
                                }
                                else
                                {
                                    reuseHandle = string.IsNullOrEmpty(cached.Handle)
                                        ? null
                                        : cached.Handle;
                                    result = cached.Result.WithWarnings(new[]
                                    {
                                        "Identical repeated call in this turn: the result below is " +
                                        "the same one you already received. Do not repeat it again — " +
                                        "the next identical call will be refused; read the stored " +
                                        "result with read_tool_result or move on to the next step."
                                    });
                                }
                            }
                            else
                            {
                                // PaginationGuard защищает только от read-штормов; постраничную запись (Write/Destructive) не блокируем.
                                var isWriteTool = _toolRegistry.TryGet(toolCall.Name, out var registeredTool)
                                                  && registeredTool!.Definition.Risk != AgentToolRisk.Read;
                                var paging = pagination.BeforeCall(toolCall.Name, argumentsJson, isWriteTool);
                                if (paging.Action == PaginationGuardAction.Block)
                                {
                                    SmartConLogger.Info(
                                        "Agent pagination guard blocked the tool call: tool=" +
                                        toolCall.Name + ", sameObjectReads=" + paging.Calls);
                                    result = ToolResult.Fail(
                                        "pagination_loop",
                                        paging.Hint!,
                                        data: JsonSerializer.SerializeToElement(new
                                        {
                                            sameObjectReads = paging.Calls
                                        }));
                                }
                                else
                                {
                                    result = await ExecuteObservedToolAsync(
                                            loopGuard, storms, toolCall, argumentsJson, exempt, round, ct)
                                        .ConfigureAwait(false);
                                    if (paging.Action == PaginationGuardAction.Warn && result.Success)
                                        result = result.WithWarnings(new[] { paging.Hint! });
                                }
                            }
                        }
                    }

                    // Defense in depth (DB-01): the wire tool message carries
                    // only tool_call_id, so the payload names its own tool.
                    result = result.WithToolName(toolCall.Name);

                    if (workingState is not null)
                        AgentWorkingStateUpdater.ObserveToolResult(workingState, toolCall.Name, result);

                    var durationMs = (long)((Stopwatch.GetTimestamp() - startedAt)
                        * 1000.0 / Stopwatch.Frequency);

                    // The tool has already run: its result must be persisted even
                    // if the user pressed Stop meanwhile. Otherwise the history
                    // keeps an assistant tool_call with no result, the next turn
                    // synthesizes "not executed", and the model may repeat a write.
                    var serialization = await SerializeToolResultAsync(
                            toolCall, result, CancellationToken.None, reuseHandle)
                        .ConfigureAwait(false);
                    var serializedResult = serialization.Json;
                    TrackResultCache(resultCache, toolCall, result, serialization.Handle);
                    var toolMessage = AgentMessage
                        .ToolResult(toolCall.Id, serializedResult)
                        .WithSessionIndex(persistedMessageCount + 1);
                    persistedMessageCount++;
                    working.Add(toolMessage);
                    rawHistory.Add(toolMessage);
                    await _conversationStore
                        .AppendMessageAsync(conversationId, toolMessage, CancellationToken.None)
                        .ConfigureAwait(false);
                    MarkPackSkillsSent(result);
                    persistedToolStateSignature = await PersistSessionToolStateIfChangedAsync(
                            conversationId, persistedToolStateSignature, CancellationToken.None)
                        .ConfigureAwait(false);

                    await WriteAuditAsync(toolCall, result, projectContext, durationMs, CancellationToken.None)
                        .ConfigureAwait(false);

                    await WriteToolCallAsync(
                            toolCall, result, serializedResult, conversationId, durationMs,
                            CancellationToken.None)
                        .ConfigureAwait(false);

                    progress?.Report(new AgentProgress
                    {
                        Kind = AgentProgressKind.ToolCompleted,
                        ToolCallId = toolCall.Id,
                        ToolName = toolCall.Name,
                        Success = result.Success,
                        Error = result.ErrorCode,
                        Text = result.Message,
                        Details = AgentToolResultFormatter.Pretty(serializedResult)
                    });
                }

                if (loopAborted)
                {
                    var abortMessage =
                        (LanguageManager.GetString("Agent_Status_LoopAborted")
                         ?? "Stopped: repeated tool calls were detected") +
                        " (loop_aborted).";
                    progress?.Report(new AgentProgress
                    {
                        Kind = AgentProgressKind.TurnCompleted,
                        Text = abortMessage,
                        Usage = usage,
                        ToolCallCount = toolCallCount
                    });

                    await WriteUsageAsync(
                        conversationId, usage, "loop_aborted", turnStartedAt,
                        lastRequestId, estimatedPromptTokens, lastContextTokens, lastContextLimit, ct,
                        lastCompactionId).ConfigureAwait(false);

                    return new AgentTurnResult
                    {
                        FinalText = abortMessage,
                        ToolCallCount = toolCallCount,
                        Rounds = round,
                        Usage = usage
                    };
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await WriteUsageAsync(
                conversationId, usage, "cancelled", turnStartedAt,
                lastRequestId, estimatedPromptTokens, lastContextTokens, lastContextLimit,
                CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            await WriteUsageAsync(
                conversationId, usage, "error", turnStartedAt,
                lastRequestId, estimatedPromptTokens, lastContextTokens, lastContextLimit,
                CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        finally
        {
            await PersistSessionToolStateIfChangedAsync(
                    conversationId, persistedToolStateSignature, CancellationToken.None)
                .ConfigureAwait(false);
            if (workingState is not null && _workingStateStore is not null)
            {
                await SaveWorkingStateAsync(conversationId, workingState).ConfigureAwait(false);
            }
        }
    }
}