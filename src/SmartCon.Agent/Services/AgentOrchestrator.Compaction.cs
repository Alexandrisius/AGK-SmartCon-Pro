using SmartCon.Agent.Services.Llm;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.Agent;
using SmartCon.Core.Services.Interfaces.Agent;

namespace SmartCon.Agent.Services;

public sealed partial class AgentOrchestrator
{
    /// <summary>Masking below this saving is not worth invalidating the prompt cache.</summary>
    private const int ProjectionMinMaskSavingsTokens = 20_000;

    private async Task<AgentCompactionRecord?> LoadCheckpointAsync(
        Guid conversationId,
        CancellationToken ct)
    {
        if (_compactionStore is null)
            return null;

        try
        {
            return await _compactionStore
                .GetLatestAsync(conversationId, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "Agent context: failed to load the checkpoint: " + ex.GetType().Name +
                ": " + ex.Message +
                " [Action: the turn starts from the persisted messages instead]");
            return null;
        }
    }

    /// <summary>
    /// Turn-start projection: old tool results become recoverable digests even
    /// when the raw history is below the trigger. Without it every new turn
    /// re-sends the full unmasked history and the context jumps back to the
    /// trigger.
    /// </summary>
    private async Task<AgentCompactionResult> ProjectHistoryAsync(
        List<AgentMessage> working,
        WorkingState? workingState,
        Guid conversationId,
        int baseRowId,
        IReadOnlyList<AgentMessage> rawHistory,
        Func<IReadOnlyList<AgentMessage>, int> estimator,
        Func<IReadOnlyList<AgentMessage>, int> postEstimator,
        CancellationToken ct)
    {
        if (_contextCompactor is null)
            return new AgentCompactionResult { Messages = working };

        var result = await _contextCompactor
            .ProjectAsync(
                CreateRequest(
                    working, workingState, conversationId, baseRowId, 0,
                    rawHistory, true, estimator, postEstimator),
                ct)
            .ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Runs the context ladder before a request. With no compactor injected (unit
    /// tests) it degrades to digest masking, which is the first ladder step.
    /// </summary>
    private async Task<AgentCompactionResult> CompactContextAsync(
        List<AgentMessage> working,
        WorkingState? workingState,
        Guid conversationId,
        int baseRowId,
        int reserveTokens,
        IReadOnlyList<AgentMessage> rawHistory,
        bool allowCheckpoint,
        Func<IReadOnlyList<AgentMessage>, int> estimator,
        Func<IReadOnlyList<AgentMessage>, int> postEstimator,
        CancellationToken ct,
        int? budgetOverrideTokens = null)
    {
        if (_contextCompactor is null)
        {
            var before = estimator(working);
            var (masked, count) = AgentHistoryCompactor.Compact(
                working,
                Math.Max(
                    1000,
                    (budgetOverrideTokens ?? _settings.ContextWindowTokens)
                    - Math.Max(0, _settings.MaxOutputTokens)
                    - reserveTokens),
                _settings.ContextThreshold,
                AgentHistoryCompactor.KeepRecentToolResults,
                estimator);
            var after = estimator(masked);
            return new AgentCompactionResult
            {
                Messages = masked,
                MaskedCount = count,
                TokensBefore = before,
                TokensAfter = after
            };
        }

        var result = await _contextCompactor
            .CompactAsync(
                CreateRequest(
                    working, workingState, conversationId, baseRowId, reserveTokens,
                    rawHistory, allowCheckpoint, estimator, postEstimator, budgetOverrideTokens),
                ct)
            .ConfigureAwait(false);

        if (result.Fallback
            && result.FallbackReason != "nothing_to_summarize"
            && result.FallbackReason != "summary_disabled")
        {
            SmartConLogger.Warn(
                "Agent context: compaction fell back (" + result.FallbackReason +
                ") [Action: the turn continues with masked history; check the summary model]");
        }

        return result;
    }

    private AgentCompactionRequest CreateRequest(
        List<AgentMessage> working,
        WorkingState? workingState,
        Guid conversationId,
        int baseRowId,
        int reserveTokens,
        IReadOnlyList<AgentMessage> rawHistory,
        bool allowCheckpoint,
        Func<IReadOnlyList<AgentMessage>, int> estimator,
        Func<IReadOnlyList<AgentMessage>, int> postEstimator,
        int? budgetOverrideTokens = null) =>
        new()
        {
            Messages = working,
            ContextBudgetTokens = budgetOverrideTokens ?? _settings.ContextWindowTokens,
            Threshold = budgetOverrideTokens.HasValue ? 1.0 : _settings.ContextThreshold,
            KeepRecentToolResults = 6,
            KeepRecentMessages = 8,
            KeepRecentTokens = ComputeTailTokens(_settings),
            HardShrinkMessages = 4,
            ReserveTokens = reserveTokens,
            OutputReserveTokens = Math.Max(0, _settings.MaxOutputTokens),
            BaseRowId = baseRowId,
            MinMaskSavingsTokens = ProjectionMinMaskSavingsTokens,
            RawHistory = rawHistory,
            AllowCheckpoint = allowCheckpoint,
            SessionId = conversationId,
            WorkingState = workingState,
            SummaryModel = string.IsNullOrWhiteSpace(_settings.SummaryModel)
                ? _settings.Model
                : _settings.SummaryModel,
            Estimator = estimator,
            PostEstimator = postEstimator
        };

    /// <summary>
    /// Verbatim tail budget: 15 % of the usable window, clamped so both a small
    /// test window and a 1M-token model get a sane tail (plan §"Compaction").
    /// </summary>
    private static int ComputeTailTokens(AgentLlmSettings settings)
    {
        var usable = Math.Max(
            0,
            settings.ContextWindowTokens - Math.Max(0, settings.MaxOutputTokens));
        var tail = (int)(usable * 0.15);
        return Math.Max(2_000, Math.Min(150_000, tail));
    }

    /// <summary>
    /// Compaction can push a pack skill out of the visible history (masked into
    /// a digest or dropped with a covered prefix): the model no longer has the
    /// manual, so the "sent once" mark must go too. The next load_tool_pack or
    /// the first write of a pack tool delivers the manual again (#455).
    /// </summary>
    private void UnmarkSkillPacksOutsideProjection(AgentCompactionResult compaction)
    {
        if (compaction.Changed)
        {
            // Любая компакция могла замаскировать ранние ответы find_tools/load_tool_pack со схемами,
            // даже если ни один pack-skill не покинул проекцию — сбрасываем кэш отправленных схем.
            _sessionContext.SentToolSchemas.Clear();
        }

        if (compaction.SkillPacksToResend.Count == 0)
            return;

        var removed = new List<string>();
        foreach (var pack in compaction.SkillPacksToResend)
        {
            if (_sessionContext.SentPackSkills.Remove(pack))
                removed.Add(pack);
        }

        if (removed.Count > 0)
        {
            SmartConLogger.Info(
                "Agent pack skill(s) left the projection after compaction and will be " +
                "re-sent on the next load or write: " + string.Join(", ", removed));
        }
    }

    /// <summary>
    /// Выполняет аварийное сжатие контекста до 70% текущего объёма при получении
    /// от провайдера ошибки переполнения контекстного окна.
    /// </summary>
    private Task<AgentCompactionResult> RunEmergencyOverflowCompactionAsync(
        List<AgentMessage> working,
        WorkingState? workingState,
        Guid conversationId,
        int baseRowId,
        int reserveTokens,
        IReadOnlyList<AgentMessage> rawHistory,
        bool allowCheckpoint,
        int contextTokens,
        int estimatedPrompt,
        int round,
        Func<IReadOnlyList<AgentMessage>, int> estimator,
        Func<IReadOnlyList<AgentMessage>, int> rawEstimator,
        CancellationToken ct)
    {
        var anchorTokens = Math.Max(contextTokens, estimatedPrompt);
        var emergencyBudget = Math.Max(
            1000,
            Math.Min((int)(anchorTokens * 0.70), (int)(_settings.ContextWindowTokens * 0.70)));
        SmartConLogger.Warn(
            "Agent round " + round + ": context_length_exceeded, triggering emergency compaction " +
            "(emergencyBudget=" + emergencyBudget + ") [Action: shrinking context and retrying round once]");

        return CompactContextAsync(
            working, workingState, conversationId, baseRowId, reserveTokens,
            rawHistory, allowCheckpoint, estimator, rawEstimator, ct,
            budgetOverrideTokens: emergencyBudget);
    }
}
