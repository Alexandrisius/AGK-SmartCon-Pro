using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Реализация жёсткого построения 3D-труб, штатных отводов и U-калачей напольного отопления в Revit.
/// Все изменения документа проходят через <see cref="ITransactionService"/> (I-03),
/// между транзакциями сохраняются только числовые ID элементов (I-05).
/// Основной путь — 100% жёсткая сборка <c>Pipe + Elbow + UTurn</c> без <c>FlexPipe</c>, хорд и S-уток.
/// </summary>
public sealed partial class RevitFloorHeatingLayoutBuilder : IFloorHeatingLayoutBuilder
{
    private const double ConnectorMatchToleranceFt = 0.05; // ~15 мм допуск для стыковки концов сегментов

    private readonly ITransactionService _transactionService;
    private readonly IFloorHeatingFamilyProvider _familyProvider;

    /// <summary>Создаёт билдер раскладки тёплого пола с внедрёнными сервисами транзакций и семейств.</summary>
    public RevitFloorHeatingLayoutBuilder(
        ITransactionService transactionService,
        IFloorHeatingFamilyProvider? familyProvider = null)
    {
        _transactionService = transactionService ?? throw new ArgumentNullException(nameof(transactionService));
        _familyProvider = familyProvider ?? new RevitFloorHeatingFamilyProvider(transactionService);
    }

    /// <inheritdoc />
    public FhLayoutBuildResult BuildFromJson(Document doc, string layoutJson, FhBuildOptions? options = null)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        var layout = FloorHeatingJsonSerializer.DeserializeResult(layoutJson);
        return Build(doc, layout, options);
    }

    /// <inheritdoc />
    public FhLayoutBuildResult Build(Document doc, FhRoomLayoutResult layout, FhBuildOptions? options = null)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (layout is null) throw new ArgumentNullException(nameof(layout));

        var opts = options ?? new FhBuildOptions();
        var globalIssues = new List<FhBuildIssue>();
        var circuitResults = new List<FhCircuitBuildResult>(layout.Circuits.Count);
        using var measure = SmartConLogger.Measure("FloorHeatingBuild");

        if (!TryResolveDocumentTypes(doc, opts, out var pipeTypeId, out var supplySystemTypeId, out var returnSystemTypeId, out var levelId, out var flexPipeTypeId, globalIssues))
        {
            return new FhLayoutBuildResult { Success = false, Issues = globalIssues, ElapsedMs = measure.GetElapsedMilliseconds() };
        }

        var plans = FloorHeatingRevitPlanBuilder.BuildPlans(layout, opts);
        for (var i = 0; i < plans.Count; i++)
        {
            circuitResults.Add(BuildFloorCircuit(
                doc, plans[i].CircuitIndex, "C1", plans[i].ZoneId,
                new[] { plans[i] }, verticalTransitions: null,
                pipeTypeId!, supplySystemTypeId!, returnSystemTypeId, levelId!, flexPipeTypeId, opts));
        }

        return AggregateResult(circuitResults, globalIssues, measure.GetElapsedMilliseconds());
    }

    /// <inheritdoc />
    public FhLayoutBuildResult BuildFloorPlan(Document doc, FhRevitFloorPlan floorPlan, FhBuildOptions? options = null)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (floorPlan is null) throw new ArgumentNullException(nameof(floorPlan));

        var opts = options ?? new FhBuildOptions();
        var globalIssues = new List<FhBuildIssue>();
        using var measure = SmartConLogger.Measure("FloorHeatingFloorBuild");

        if (opts.RequireFullyRigidBuild && opts.SpecialBendMode != FhSpecialBendMode.UTurnFamily)
        {
            var msg = "Режим '" + opts.SpecialBendMode + "' запрещён при RequireFullyRigidBuild=true (требуется UTurnFamily).";
            globalIssues.Add(new FhBuildIssue(FhBuildIssueKind.NonRigidBuildRejected, -1, msg));
            SmartConLogger.Warn(msg + " [Action: переключите SpecialBendMode на UTurnFamily или отключите RequireFullyRigidBuild]");
            return new FhLayoutBuildResult { Success = false, Issues = globalIssues, ElapsedMs = measure.GetElapsedMilliseconds() };
        }

        if (opts.RequireFullyRigidBuild && !floorPlan.IsFullyRigidRevitBuild)
        {
            var msg = "План этажа не прошёл проверку жёсткой сборки (IsFullyRigidRevitBuild=false).";
            globalIssues.Add(new FhBuildIssue(FhBuildIssueKind.NonRigidBuildRejected, -1, msg));
            SmartConLogger.Warn(msg + " [Action: исправьте проблемные узлы в ядре или выгрузите JSON-дамп на стенд]");
            return new FhLayoutBuildResult { Success = false, Issues = globalIssues, ElapsedMs = measure.GetElapsedMilliseconds() };
        }

        if (!TryResolveDocumentTypes(doc, opts, out var pipeTypeId, out var supplySystemTypeId, out var returnSystemTypeId, out var levelId, out var flexPipeTypeId, globalIssues))
        {
            return new FhLayoutBuildResult { Success = false, Issues = globalIssues, ElapsedMs = measure.GetElapsedMilliseconds() };
        }

        var circuitResults = new List<FhCircuitBuildResult>(floorPlan.Circuits.Count);
        for (var c = 0; c < floorPlan.Circuits.Count; c++)
        {
            var circuit = floorPlan.Circuits[c];
            var circuitOpts = opts with { PipeDiameterMm = circuit.PipeOuterDiameterMm };
            var runPlans = new List<FhCircuitBuildPlan>(circuit.Runs.Count);
            for (var r = 0; r < circuit.Runs.Count; r++)
            {
                var run = circuit.Runs[r];
                runPlans.Add(FloorHeatingRevitPlanBuilder.BuildCircuitPlan(run.Path, circuitOpts, run.ElevationMm));
            }

            var transitions = circuit.Transitions.Count > 0
                ? circuit.Transitions.Select(t => FloorHeatingRevitPlanBuilder.BuildFloorTransitionPlan(t, circuitOpts)).ToArray()
                : null;

            circuitResults.Add(BuildFloorCircuit(
                doc, circuit.CircuitIndex, circuit.CollectorId, circuit.RoomId,
                runPlans, transitions, pipeTypeId!, supplySystemTypeId!, returnSystemTypeId, levelId!, flexPipeTypeId, circuitOpts));
        }

        PlaceWallPenetrationSleeves(doc, floorPlan.WallPenetrations, opts);
        return AggregateResult(circuitResults, globalIssues, measure.GetElapsedMilliseconds());
    }

    /// <summary>
    /// Задокументированный хук расстановки защитных гильз проходных отверстий (<see cref="FhWallPenetration"/>)
    /// под будущее загружаемое <c>.rfa</c>-семейство. Пока семейства гильзы в поставке нет, фиксирует сводку
    /// проходок в журнале; проектировщик получает ведомость отверстий и CSV во вкладке «Спецификация».
    /// </summary>
    private static void PlaceWallPenetrationSleeves(
        Document doc,
        IReadOnlyList<FhWallPenetration>? penetrations,
        FhBuildOptions opts)
    {
        if (doc is null || penetrations is null || penetrations.Count == 0)
            return;

        SmartConLogger.Info(
            "FloorHeating WallPenetrations: запланировано " +
            penetrations.Count.ToString(CultureInfo.InvariantCulture) +
            " проходных гильз в стенах (расстановка 3D-семейства гильз будет подключена при добавлении .rfa; ведомость доступна во вкладке «Спецификация»).");
    }

    /// <summary>
    /// Отладочное построение этажа напрямую из <see cref="FhFloorLayoutResult"/> (даже если ядро
    /// вернуло <c>Success = false</c> на аудите вроде <c>G50=4</c>, но уже посчитало контуры и транзиты).
    /// </summary>
    public FhLayoutBuildResult BuildFromFloorLayout(Document doc, FhFloorLayoutResult layout, FhBuildOptions? options = null)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (layout is null) throw new ArgumentNullException(nameof(layout));

        var opts = options ?? new FhBuildOptions();
        var globalIssues = new List<FhBuildIssue>();
        using var measure = SmartConLogger.Measure("FloorHeatingFloorPreviewBuild");

        if (!TryResolveDocumentTypes(doc, opts, out var pipeTypeId, out var supplySystemTypeId, out var returnSystemTypeId, out var levelId, out var flexPipeTypeId, globalIssues))
            return new FhLayoutBuildResult { Success = false, Issues = globalIssues, ElapsedMs = measure.GetElapsedMilliseconds() };

        var circuitResults = new List<FhCircuitBuildResult>();
        var transitByKey = layout.Transits
            .GroupBy(t => (t.CollectorId ?? "C1", t.RoomId, t.CircuitIndex))
            .ToDictionary(g => g.Key, g => g.First());

        for (var rm = 0; rm < layout.Rooms.Count; rm++)
        {
            var room = layout.Rooms[rm];
            var roomCollectorId = room.CollectorId ?? "C1";
            for (var c = 0; c < room.Circuits.Count; c++)
            {
                var circuit = room.Circuits[c];
                var runPlans = new List<FhCircuitBuildPlan>
                {
                    FloorHeatingRevitPlanBuilder.BuildCircuitPlan(circuit, opts, elevationMm: 0.0)
                };

                // Добавляем транзитные подводки (подача и обратка) на отметке -ElevationShiftMm в двухслойной схеме.
                if (transitByKey.TryGetValue((roomCollectorId, room.RoomId, circuit.CircuitIndex), out var transit))
                {
                    var transitZ = -transit.ElevationShiftMm;
                    var tIdx = 0;
                    foreach (var passage in transit.Passages)
                    {
                        if (passage.Supply.Count > 0)
                        {
                            var supLayout = new FhCircuitLayout(
                                circuit.CircuitIndex, room.RoomId + "_TS" + tIdx,
                                passage.Supply, passage.Supply[0].Start, passage.Supply[passage.Supply.Count - 1].End,
                                passage.Supply.Sum(p => p.LengthMm), 0.0, 0.0)
                            {
                                SBendSlots = passage.SupplySBendSlots
                            };
                            runPlans.Add(FloorHeatingRevitPlanBuilder.BuildCircuitPlan(supLayout, opts, transitZ));
                        }
                        if (passage.Return.Count > 0)
                        {
                            var retLayout = new FhCircuitLayout(
                                circuit.CircuitIndex, room.RoomId + "_TR" + tIdx,
                                passage.Return, passage.Return[0].Start, passage.Return[passage.Return.Count - 1].End,
                                passage.Return.Sum(p => p.LengthMm), 0.0, 0.0)
                            {
                                SBendSlots = passage.ReturnSBendSlots
                            };
                            runPlans.Add(FloorHeatingRevitPlanBuilder.BuildCircuitPlan(retLayout, opts, transitZ));
                        }
                        tIdx++;
                    }
                }

                circuitResults.Add(BuildFloorCircuit(
                    doc, circuit.CircuitIndex, roomCollectorId, room.RoomId,
                    runPlans, verticalTransitions: null,
                    pipeTypeId!, supplySystemTypeId!, returnSystemTypeId, levelId!, flexPipeTypeId, opts));
            }
        }

        return AggregateResult(circuitResults, globalIssues, measure.GetElapsedMilliseconds());
    }

    /// <inheritdoc />
    public int ClearGenerated(Document doc, string generationTag)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (string.IsNullOrWhiteSpace(generationTag)) return 0;

        // Основной механизм — скрытый маркер ExtensibleStorage (не занимает Comments пользователя).
        var idsToDelete = FloorHeatingElementMarker.FindElementIdsByTag(doc, generationTag);
        var seen = new HashSet<long>(idsToDelete.Select(id => id.GetValue()));

        var legacyIds = new List<ElementId>();
        CollectTaggedElements(doc, typeof(Pipe), generationTag, legacyIds);
        CollectTaggedElements(doc, typeof(FlexPipe), generationTag, legacyIds);
        CollectTaggedReferencePlanes(doc, generationTag, legacyIds);

        using (var fittings = new FilteredElementCollector(doc)
                   .OfCategory(BuiltInCategory.OST_PipeFitting)
                   .WhereElementIsNotElementType())
        {
            foreach (var elem in fittings)
            {
                if (HasTag(elem, generationTag))
                    legacyIds.Add(elem.Id);
            }
        }

        for (var i = 0; i < legacyIds.Count; i++)
        {
            if (seen.Add(legacyIds[i].GetValue()))
                idsToDelete.Add(legacyIds[i]);
        }

        if (idsToDelete.Count == 0) return 0;

        var deleted = 0;
        var committed = _transactionService.RunInTransaction(doc, "SmartCon: удаление контуров ТП", d =>
        {
            deleted = d.Delete(idsToDelete).Count;
        });

        if (!committed)
        {
            SmartConLogger.Warn(
                "Транзакция удаления контуров ТП была откачена для тега '" + generationTag +
                "' [Action: проверьте, не заблокированы ли элементы рабочими наборами или группами]");
            return 0;
        }

        SmartConLogger.Info("Удалены ранее сгенерированные элементы ТП: " + deleted);
        return deleted;
    }

    /// <summary>
    /// Строит весь контур (все горизонтальные части <c>Runs[]</c> и 3D-переходы <c>Transitions[]</c>)
    /// в одной транзакции, чтобы сохранить исходный <paramref name="circuitIndex"/>, единый тег и подключить
    /// вертикальные переходы через два штатных отвода к трубам всех отметок.
    /// При разных системах подачи и обратки разделяет контур ровно в центре петли под вставку маркера <c>AGK_Тёплый пол</c>.
    /// </summary>
    private FhCircuitBuildResult BuildFloorCircuit(
        Document doc,
        int circuitIndex,
        string collectorId,
        string zoneId,
        IReadOnlyList<FhCircuitBuildPlan> runPlans,
        IReadOnlyList<FhSBendInstancePlan>? verticalTransitions,
        ElementId pipeTypeId,
        ElementId supplySystemTypeId,
        ElementId? returnSystemTypeId,
        ElementId levelId,
        ElementId? flexPipeTypeId,
        FhBuildOptions opts)
    {
        var issues = new List<FhBuildIssue>();
        var analyticalLengthMm = 0.0;
        for (var r = 0; r < runPlans.Count; r++)
        {
            issues.AddRange(runPlans[r].Issues);
            analyticalLengthMm += runPlans[r].AnalyticalLengthMm;
        }

        var createdIds = new List<long>();
        var pipesCreated = 0;
        var elbowsCreated = 0;
        var uTurnsCreated = 0;
        var flexCreated = 0;
        var actualLengthMm = 0.0;
        long? markerSupplyPipeId = null;
        long? markerReturnPipeId = null;

        // Разделяем контур на подачу и обратку только если задана отдельная система обратки и в документе загружен маркер-разделитель.
        var wantSplit = returnSystemTypeId is not null &&
                        returnSystemTypeId != supplySystemTypeId &&
                        FloorHeatingLoopMarkerPlacer.IsMarkerFamilyLoaded(doc);
        var (splitRunIdx, splitSegSeqIdx) = wantSplit
            ? SelectMarkerSplitTarget(runPlans)
            : (-1, -1);

        var levelElevationFt = GetLevelElevationFt(doc, levelId);
        var upperBaseZFt = levelElevationFt + FloorHeatingRevitPlanBuilder.MmToFeet(opts.ElevationOffsetMm);
        var diameterFt = FloorHeatingRevitPlanBuilder.MmToFeet(opts.PipeDiameterMm);
        var circuitTag = opts.GenerationTag + "|" + collectorId + "|C" + circuitIndex.ToString(CultureInfo.InvariantCulture);
        var tagCtx = new FhTagContext(opts.GenerationTag, collectorId, circuitIndex, circuitTag, opts.WriteLegacyCommentTag);

        var runStartPipeMaps = new List<Dictionary<int, ElementId>>(runPlans.Count);
        var runEndPipeMaps = new List<Dictionary<int, ElementId>>(runPlans.Count);
        var allCircuitPipeIds = new List<ElementId>();

        var committed = _transactionService.RunInTransaction(doc, "SmartCon: построение контура ТП #" + circuitIndex, d =>
        {
            // Сначала создаём прямые трубы всех горизонтальных частей контура, чтобы затем состыковать и вертикальные переходы.
            for (var r = 0; r < runPlans.Count; r++)
            {
                var plan = runPlans[r];
                var pipeZFt = upperBaseZFt + FloorHeatingRevitPlanBuilder.MmToFeet(plan.ElevationMm);
                var segmentStartPipeIds = new Dictionary<int, ElementId>(plan.Segments.Count);
                var segmentEndPipeIds = new Dictionary<int, ElementId>(plan.Segments.Count);
                runStartPipeMaps.Add(segmentStartPipeIds);
                runEndPipeMaps.Add(segmentEndPipeIds);

                // Определяем режим систем для данного Run относительно точки раздела в центре петли.
                // Переводим хвостовые Runs (r > splitRunIdx) в обратку ТОЛЬКО если центральный сплит реально состоялся.
                var splitApplied = markerSupplyPipeId.HasValue && markerReturnPipeId.HasValue;
                var runSystemMode = splitRunIdx < 0
                    ? 0
                    : (r < splitRunIdx ? 0 : (r > splitRunIdx ? (splitApplied ? 1 : 0) : 2));
                var runSplitSeq = runSystemMode == 2 ? splitSegSeqIdx : -1;
                var effectiveRunSystemId = runSystemMode == 1 ? returnSystemTypeId! : supplySystemTypeId;

                pipesCreated += CreateStraightPipes(
                    d, plan, effectiveRunSystemId, returnSystemTypeId, pipeTypeId, levelId, pipeZFt, diameterFt,
                    tagCtx, runSplitSeq, segmentStartPipeIds, segmentEndPipeIds, createdIds, issues,
                    out var splitSupId, out var splitRetId);

                if (splitSupId.HasValue && splitRetId.HasValue)
                {
                    markerSupplyPipeId = splitSupId;
                    markerReturnPipeId = splitRetId;
                }

                foreach (var pipeId in segmentStartPipeIds.Values)
                    allCircuitPipeIds.Add(pipeId);
                foreach (var kv in segmentEndPipeIds)
                {
                    if (!segmentStartPipeIds.TryGetValue(kv.Key, out var startId) || startId != kv.Value)
                        allCircuitPipeIds.Add(kv.Value);
                }

                if (opts.SpecialBendMode == FhSpecialBendMode.FlexPipe)
                    flexCreated += CreateSpecialFlexPipes(d, plan, effectiveRunSystemId, flexPipeTypeId, levelId, pipeZFt, diameterFt, tagCtx, createdIds, issues);
            }

            d.Regenerate();

            for (var r = 0; r < runPlans.Count; r++)
            {
                var plan = runPlans[r];
                var pipeZFt = upperBaseZFt + FloorHeatingRevitPlanBuilder.MmToFeet(plan.ElevationMm);
                var startPipeIds = runStartPipeMaps[r];
                var endPipeIds = runEndPipeMaps[r];
                var hintByPair = BuildElbowHintMap(plan.ElbowHints);

                if (opts.CreateElbows)
                    elbowsCreated += CreateElbows(d, plan, levelId, pipeZFt, opts, tagCtx, startPipeIds, endPipeIds, hintByPair, createdIds, issues);

                if (opts.SpecialBendMode == FhSpecialBendMode.UTurnFamily)
                    uTurnsCreated += PlaceUTurnFamilies(d, plan, levelId, pipeZFt, opts, tagCtx, startPipeIds, endPipeIds, createdIds, issues);
            }

            if (opts.SpecialBendMode == FhSpecialBendMode.UTurnFamily &&
                opts.CreateElbows &&
                verticalTransitions is { Count: > 0 })
            {
                var (pAdd, eAdd) = PlaceVerticalDualElbows(
                    d, verticalTransitions, pipeTypeId, supplySystemTypeId, levelId, upperBaseZFt, diameterFt,
                    opts, tagCtx, circuitIndex, allCircuitPipeIds, createdIds, issues);
                pipesCreated += pAdd;
                elbowsCreated += eAdd;
            }

            d.Regenerate();
            actualLengthMm = MeasureCreatedLengthMm(d, createdIds);
        });

        if (!committed)
        {
            issues.Add(new FhBuildIssue(
                FhBuildIssueKind.PipeCreationFailed,
                circuitIndex,
                "Транзакция построения контура #" + circuitIndex + " была откачена Revit."));
            SmartConLogger.Warn(
                "Транзакция построения контура ТП #" + circuitIndex +
                " была откачена [Action: проверьте геометрию контура и активные ограничения документа]");
            return new FhCircuitBuildResult
            {
                CircuitIndex = circuitIndex,
                CollectorId = collectorId,
                ZoneId = zoneId,
                AnalyticalLengthMm = analyticalLengthMm,
                Issues = issues
            };
        }

        return new FhCircuitBuildResult
        {
            CircuitIndex = circuitIndex,
            CollectorId = collectorId,
            ZoneId = zoneId,
            PipesCreated = pipesCreated,
            ElbowsCreated = elbowsCreated,
            UTurnsCreated = uTurnsCreated,
            FlexPipesCreated = flexCreated,
            AnalyticalLengthMm = analyticalLengthMm,
            ActualRevitLengthMm = actualLengthMm,
            CreatedElementIds = createdIds,
            MarkerSupplyPipeId = markerSupplyPipeId,
            MarkerReturnPipeId = markerReturnPipeId,
            Issues = issues
        };
    }

    private static FhLayoutBuildResult AggregateResult(
        List<FhCircuitBuildResult> circuits,
        List<FhBuildIssue> globalIssues,
        double elapsedMs)
    {
        var totalPipes = circuits.Sum(c => c.PipesCreated);
        var totalElbows = circuits.Sum(c => c.ElbowsCreated);
        var totalUTurns = circuits.Sum(c => c.UTurnsCreated);
        var totalFlex = circuits.Sum(c => c.FlexPipesCreated);
        var totalAnalyticalMm = circuits.Sum(c => c.AnalyticalLengthMm);
        var totalActualMm = circuits.Sum(c => c.ActualRevitLengthMm);

        var allIssues = new List<FhBuildIssue>(globalIssues);
        for (var i = 0; i < circuits.Count; i++)
            allIssues.AddRange(circuits[i].Issues);
        LogIssuesSummary(allIssues);

        SmartConLogger.Info(
            "FloorHeatingBuild finished: pipes=" + totalPipes +
            " elbows=" + totalElbows +
            " uturns=" + totalUTurns +
            " flex=" + totalFlex +
            " analyticalM=" + (totalAnalyticalMm / 1000.0).ToString("F2", CultureInfo.InvariantCulture) +
            " actualM=" + (totalActualMm / 1000.0).ToString("F2", CultureInfo.InvariantCulture) +
            " elapsedMs=" + elapsedMs.ToString("F0", CultureInfo.InvariantCulture));

        return new FhLayoutBuildResult
        {
            Success = totalPipes > 0 || totalFlex > 0 || totalUTurns > 0,
            Circuits = circuits,
            Issues = globalIssues,
            TotalPipesCreated = totalPipes,
            TotalElbowsCreated = totalElbows,
            TotalUTurnsCreated = totalUTurns,
            TotalFlexPipesCreated = totalFlex,
            TotalAnalyticalLengthMm = totalAnalyticalMm,
            TotalActualRevitLengthMm = totalActualMm,
            ElapsedMs = elapsedMs
        };
    }

    private bool TryResolveDocumentTypes(
        Document doc,
        FhBuildOptions opts,
        out ElementId? pipeTypeId,
        out ElementId? supplySystemTypeId,
        out ElementId? returnSystemTypeId,
        out ElementId? levelId,
        out ElementId? flexPipeTypeId,
        List<FhBuildIssue> globalIssues)
    {
        pipeTypeId = FloorHeatingPipeTypeManager.ResolveOrEnsurePipeTypeId(
            doc, _transactionService, _familyProvider, opts.PipeTypeName, opts.PipeDiameterMm);

        // Если явно передана система обратки — резолвим обе системы; если null — сохраняем односистемное поведение по умолчанию.
        if (opts.ReturnPipingSystemTypeName is not null)
        {
            (supplySystemTypeId, returnSystemTypeId) = FloorHeatingPipeTypeManager.ResolveOrEnsureSystemTypeIds(
                doc, _transactionService, opts.PipingSystemTypeName, opts.ReturnPipingSystemTypeName);
        }
        else
        {
            var (supId, _) = FloorHeatingPipeTypeManager.ResolveOrEnsureSystemTypeIds(
                doc, _transactionService, opts.PipingSystemTypeName, FloorHeatingPipeTypeManager.SameAsSupplyToken);
            supplySystemTypeId = supId;
            returnSystemTypeId = null;
        }

        levelId = ResolveLevelId(doc, opts.LevelName);
        flexPipeTypeId = opts.SpecialBendMode == FhSpecialBendMode.FlexPipe ? ResolveFlexPipeTypeId(doc) : null;

        if (pipeTypeId is not null && supplySystemTypeId is not null && levelId is not null)
            return true;

        var missing = BuildMissingTypeMessage(pipeTypeId, supplySystemTypeId, levelId);
        globalIssues.Add(new FhBuildIssue(FhBuildIssueKind.MissingRevitType, -1, missing));
        SmartConLogger.Warn(missing + " [Action: выберите шаблон с настроенными PipeType, PipingSystemType и Level]");
        return false;
    }
}
