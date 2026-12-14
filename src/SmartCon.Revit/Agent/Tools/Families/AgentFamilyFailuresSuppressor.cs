using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;

namespace SmartCon.Revit.Agent.Tools.Families;

/// <summary>
/// One failure auto-resolved on the family write path.
/// </summary>
internal readonly record struct AgentSuppressedFailure(string FailureName, string Description, string Resolution);

/// <summary>
/// Suppresses known benign Revit failure prompts on the family write path
/// (live v18: «Семейство больше не соответствует свойствам системы.
/// Отсоединить семейство от системы?» blocked a migration job for minutes —
/// the owner always confirms it manually and the work continues).
/// <para>
/// The failure rides the failure framework and never reaches
/// <see cref="AgentFamilyDialogSuppressor"/>. The suppression hooks BOTH
/// failure-processing phases: the <see cref="Application.FailuresProcessing"/>
/// event (phase 2) and a registered <see cref="IFailuresProcessor"/> (phase 3).
/// The system-disconnect failure could NOT be resolved in phases 1–2 for the
/// "cancel" intent (Autodesk forum, Doc.LoadFamily thread), and phase 3 is the
/// documented fallback for errors — the processor resolves the whitelisted
/// failures with their resolution and returns ProceedWithCommit, which keeps
/// the prompt off the screen and the load running.
/// <para>
/// The failure exists under SEVERAL FailureDefinitionIds depending on the
/// Revit version (live v18: R23 fired SystemsFailures.FamilyDoesntMatchSystemProperties
/// while the whitelist held only FamilyFailures…Disconnected — the prompt
/// still appeared). The ids are collected through reflection, so unknown
/// versions compile and resolve safely.
/// </para>
/// </para>
/// </summary>
internal sealed class AgentFamilyFailuresSuppressor : IDisposable
{
    private readonly Application _application;
    private readonly EventHandler<FailuresProcessingEventArgs> _handler;
    private readonly Processor _processor = new();

    private AgentFamilyFailuresSuppressor(Application application)
    {
        _application = application;
        _handler = OnFailuresProcessing;
        _application.FailuresProcessing += _handler;
    }

    // NOTE: Application.RegisterFailuresProcessor (phase 3) was evaluated and
    // REJECTED: it is static, has no unregister and replaces the standard
    // Revit error dialog for the whole session — every failure of every
    // USER operation would end in our processor instead of a dialog.
    // Phase 2 (the FailuresProcessing event) resolves the whitelisted
    // failures with their Disconnect resolution; the whitelist below now
    // covers every id variant the failure uses across versions.

    /// <summary>Subscribes for the lifetime of the returned scope: every
    /// transaction committed while it is alive (the family edit, the internal
    /// LoadFamily transaction of the load-back) is processed with the
    /// whitelisted resolutions.</summary>
    internal static AgentFamilyFailuresSuppressor Begin(Document doc)
    {
        return new AgentFamilyFailuresSuppressor(doc.Application);
    }

    internal IReadOnlyList<AgentSuppressedFailure> Suppressed => _processor.Suppressed;

    internal int WhitelistMatches => _processor.WhitelistMatches;

    /// <summary>Human-readable warning lines for outcomes and job reports.</summary>
    internal List<string> WarningLines()
    {
        var lines = new List<string>();
        foreach (var failure in _processor.Suppressed)
        {
            lines.Add(
                "Revit failure auto-resolved while editing the family: '" +
                failure.FailureName + "' — \"" + failure.Description + "\" (" +
                failure.Resolution + ").");
        }

        return lines;
    }

    public void Dispose()
    {
        _application.FailuresProcessing -= _handler;
    }

    private void OnFailuresProcessing(object? sender, FailuresProcessingEventArgs args)
    {
        // Phase 2 of the failures processing (event shape): run the same
        // resolution over the accessor and raise the processing result when
        // something was resolved — otherwise Revit still shows the prompt.
        var result = _processor.Process(args.GetFailuresAccessor());
        if (result != FailureProcessingResult.Continue)
        {
            args.SetProcessingResult(result);
        }
    }

    /// <summary>
    /// Известные безопасные сбои отсоединения систем, разрешаемые через ResolveFailure (собираются через reflection для совместимости R19–R26).
    /// </summary>
    private static Dictionary<FailureDefinitionId, string>? _disconnectWhitelistedIds;

    /// <summary>
    /// Безопасные предупреждения открытия/регенерации семейства (включая UnstableConstraintInFamily),
    /// которые гасятся исключительно через DeleteWarning без удаления геометрических зависимостей.
    /// </summary>
    private static Dictionary<FailureDefinitionId, string>? _warningOnlyWhitelistedIds;

    /// <summary>
    /// Возвращает карту сбоев отсоединения от систем, разрешаемых через DetachElements/default resolution.
    /// </summary>
    private static Dictionary<FailureDefinitionId, string> DisconnectWhitelistedIds()
    {
        if (_disconnectWhitelistedIds is not null)
            return _disconnectWhitelistedIds;

        _disconnectWhitelistedIds = CollectFailureIds(new[]
        {
            (containerName: "SystemsFailures", propertyNames: new[]
            {
                "FamilyDoesntMatchSystemProperties",
                "FamilyDoesntMatchSystemPropertiesWasDisconnected"
            }),
            (containerName: "FamilyFailures", propertyNames: new[]
            {
                "FamilyDoesntMatchSystemPropertiesDisconnected"
            }),
            // Ошибки «Не удалось сохранить элементы присоединенными» при EditFamily/регенерации
            // (разрешаются через DetachElements / default resolution с отчётом auto-resolved).
            (containerName: "JoinElementsFailures", propertyNames: new[]
            {
                "CannotKeepJoined",
                "CannotJoinElements",
                "CannotJoinElementsError",
                "CannotJoinElementsStructural",
                "CannotJoinElementsStructuralError",
                "CannotJoinElementsMultiPlaneError",
                "CannotKeepReferenceOfJoinedElement",
                "JoiningDisjoint"
            })
        });
        return _disconnectWhitelistedIds;
    }

    /// <summary>
    /// Возвращает карту безопасных предупреждений семейства, для которых допустим только DeleteWarning (без изменения геометрии).
    /// </summary>
    private static Dictionary<FailureDefinitionId, string> WarningOnlyWhitelistedIds()
    {
        if (_warningOnlyWhitelistedIds is not null)
            return _warningOnlyWhitelistedIds;

        _warningOnlyWhitelistedIds = CollectFailureIds(new[]
        {
            (containerName: "DimensionFailures", propertyNames: new[]
            {
                "UnstableConstraintInFamily",
                "RegenConstraintUnsatisfiedWarn",
                "EqualityConstraintsUnsatisfiedWarn"
            }),
            (containerName: "SketchFailures", propertyNames: new[]
            {
                "LineSlightlyOffAxis"
            }),
            (containerName: "InaccurateFailures", propertyNames: new[]
            {
                "InaccurateLine"
            }),
            // Предупреждения о соединённой геометрии при открытии семейства — гасятся только через DeleteWarning.
            (containerName: "JoinElementsFailures", propertyNames: new[]
            {
                "CannotJoinElementsWarn",
                "CannotKeepReferenceOfJoinedElementWarning",
                "JoiningDisjointWarn"
            })
        });
        return _warningOnlyWhitelistedIds;
    }

    /// <summary>
    /// Собирает идентификаторы BuiltInFailures через reflection, чтобы отсутствующие в конкретной версии Revit свойства безопасно пропускались.
    /// </summary>
    private static Dictionary<FailureDefinitionId, string> CollectFailureIds(
        (string containerName, string[] propertyNames)[] specs)
    {
        var ids = new Dictionary<FailureDefinitionId, string>();
        foreach (var (containerName, propertyNames) in specs)
        {
            var container = Type.GetType(
                "Autodesk.Revit.DB.BuiltInFailures+" + containerName + ", RevitAPI");
            if (container is null)
                continue;

            foreach (var propertyName in propertyNames)
            {
                try
                {
                    if (container.GetProperty(propertyName)?.GetValue(null) is FailureDefinitionId id
                        && !ids.ContainsKey(id))
                    {
                        ids[id] = propertyName;
                    }
                }
                catch (Exception)
                {
                    // В данной версии Revit этого свойства нет — пропускаем.
                }
            }
        }

        return ids;
    }

    private sealed class Processor
    {
        public List<AgentSuppressedFailure> Suppressed { get; } = new();

        public int WhitelistMatches { get; private set; }

        /// <summary>
        /// Обрабатывает сообщения FailuresAccessor в фазе 2 (Application.FailuresProcessing):
        /// сбои систем разрешает через ResolveFailure, безопасные предупреждения геометрии гасит через DeleteWarning без удаления зависимостей.
        /// </summary>
        public FailureProcessingResult Process(FailuresAccessor accessor)
        {
            var messages = accessor.GetFailureMessages();
            if (messages.Count == 0)
            {
                return FailureProcessingResult.Continue;
            }

            var disconnectWhitelisted = DisconnectWhitelistedIds();
            var warningWhitelisted = WarningOnlyWhitelistedIds();
            var resolvedDisconnect = false;
            var dismissedWhitelistedWarning = false;
            var blocked = false;
            var warningsToDismiss = new List<FailureMessageAccessor>();

            // Первый проход: разрешаем whitelisted-сбои систем, гасим whitelisted-предупреждения геометрии и фиксируем неизвестные сбои.
            foreach (var message in messages)
            {
                var failureId = message.GetFailureDefinitionId();
                if (disconnectWhitelisted.TryGetValue(failureId, out var disconnectName))
                {
                    WhitelistMatches++;
                    resolvedDisconnect |= ResolveWhitelisted(accessor, message, disconnectName);
                    continue;
                }

                if (warningWhitelisted.TryGetValue(failureId, out var warningName))
                {
                    WhitelistMatches++;
                    if (DismissWhitelistedWarning(accessor, message, warningName))
                    {
                        dismissedWhitelistedWarning = true;
                        continue;
                    }

                    blocked = true;
                    continue;
                }

                if (message.GetSeverity() == FailureSeverity.Warning)
                {
                    warningsToDismiss.Add(message);
                    continue;
                }

                // Диагностика неподавленной ошибки семейства в лог, чтобы видеть точный Guid при отказе EditFamily/LoadFamily.
                SmartCon.Core.Logging.SmartConLogger.Debug(
                    "AgentFamilyFailuresSuppressor: unwhitelisted failure severity=" +
                    message.GetSeverity() + " guid=" + failureId.Guid + " text=\"" +
                    (message.GetDescriptionText() ?? string.Empty) + "\"");
                blocked = true;
            }

            if (!resolvedDisconnect && !dismissedWhitelistedWarning)
            {
                // Ни одного нашего сбоя нет — оставляем все предупреждения нетронутыми.
                return FailureProcessingResult.Continue;
            }

            foreach (var warning in warningsToDismiss)
            {
                if (Suppressed.Count <= 50)
                {
                    Suppressed.Add(new AgentSuppressedFailure(
                        "warning-dismissed",
                        warning.GetDescriptionText() ?? string.Empty,
                        "dismissed by the same commit"));
                }

                try
                {
                    accessor.DeleteWarning(warning);
                }
                catch (Exception)
                {
                    // Предупреждение остаётся для стандартной обработки.
                }
            }

            // Для DeleteWarning без ResolveFailure достаточно Continue (предупреждения уже удалены из accessor).
            // Для ResolveFailure требуется ProceedWithCommit, иначе Revit покажет диалог повторно.
            if (blocked)
            {
                return FailureProcessingResult.Continue;
            }

            return resolvedDisconnect
                ? FailureProcessingResult.ProceedWithCommit
                : FailureProcessingResult.Continue;
        }

        /// <summary>
        /// Гасит безопасное предупреждение геометрии семейства строго через DeleteWarning, не удаляя геометрические зависимости.
        /// </summary>
        private bool DismissWhitelistedWarning(
            FailuresAccessor accessor,
            FailureMessageAccessor message,
            string failureName)
        {
            var description = message.GetDescriptionText() ?? string.Empty;
            var severity = message.GetSeverity();
            if (severity != FailureSeverity.Warning)
            {
                SmartCon.Core.Logging.SmartConLogger.Warn(
                    "Whitelisted family warning '" + failureName + "' arrived with severity " +
                    severity + " (guid=" + message.GetFailureDefinitionId().Guid +
                    ", text=\"" + description + "\") — refusing to remove constraints automatically " +
                    "[Action: inspect the family constraints manually in the Family Editor]");
                return false;
            }

            try
            {
                accessor.DeleteWarning(message);
                if (Suppressed.Count <= 50)
                {
                    Suppressed.Add(new AgentSuppressedFailure(
                        failureName,
                        description,
                        "warning dismissed (constraints kept)"));
                }

                SmartCon.Core.Logging.SmartConLogger.Debug(
                    "AgentFamilyFailuresSuppressor: dismissed warning '" + failureName +
                    "' without modifying constraints");
                return true;
            }
            catch (Exception ex)
            {
                SmartCon.Core.Logging.SmartConLogger.Warn(
                    "Whitelisted family warning '" + failureName + "' could not be dismissed: " +
                    ex.GetType().Name + ": " + ex.Message +
                    " [Action: inspect the family in the Family Editor]");
                return false;
            }
        }

        private bool ResolveWhitelisted(
            FailuresAccessor accessor,
            FailureMessageAccessor message,
            string failureName)
        {
            try
            {
                // The disconnect failure carries a single resolution; prefer
                // the explicit detach type when the failure offers it (the
                // Autodesk preprocessor pattern), fall back to the default.
                if (message.HasResolutionOfType(FailureResolutionType.DetachElements))
                {
                    message.SetCurrentResolutionType(FailureResolutionType.DetachElements);
                }

                accessor.ResolveFailure(message);
                Suppressed.Add(new AgentSuppressedFailure(
                    failureName,
                    message.GetDescriptionText() ?? string.Empty,
                    "disconnect confirmed (default)"));
                return true;
            }
            catch (ArgumentException)
            {
                // "failure does not have any resolutions" (an empty test
                // document) or "default resolution not permitted" — for a
                // warning, DeleteWarning presses the default button, which is
                // the same manual confirm; for an error there is nothing to
                // press in this phase and the registered FailuresProcessor
                // (phase 3) takes the next pass.
                if (message.GetSeverity() == FailureSeverity.Warning)
                {
                    try
                    {
                        accessor.DeleteWarning(message);
                        Suppressed.Add(new AgentSuppressedFailure(
                            failureName,
                            message.GetDescriptionText() ?? string.Empty,
                            "dismissed (default)"));
                        return true;
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                SmartCon.Core.Logging.SmartConLogger.Warn(
                    "Whitelisted failure could not be resolved with its default " +
                    "resolution: " + ex.GetType().Name + ": " + ex.Message +
                    " [Action: the standard Revit prompt is shown; answer it manually]");
                return false;
            }
        }
    }
}
