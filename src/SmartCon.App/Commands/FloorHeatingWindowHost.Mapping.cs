using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Revit.FloorHeating;
using SmartCon.UI.FloorHeating;

namespace SmartCon.App.Commands;

/// <summary>
/// Часть <see cref="FloorHeatingWindowHost"/>: извлечение снимка помещений/дверей,
/// расчёт ядра + Valtec + гидравлики и очередь <see cref="IExternalEventHandler"/>.
/// </summary>
internal sealed partial class FloorHeatingWindowHost
{
    private FhUiInitPayload BuildInitPayloadLocked() => new()
    {
        DocumentTitle = _documentTitle,
        SpatialKind = _spatialKind == FhSpatialKind.Space ? "Space" : "Room",
        Settings = _settings,
        Rooms = new List<FhUiRoomSnapshot>(_rooms),
        Doors = new List<FhDoorPortal>(_doors),
        CoveringPresets = FhFloorCoveringCatalog.Presets,
        PipeTypes = _pipeTypes,
        PipeTypeInfos = _pipeTypeInfos,
        SystemTypes = _systemTypes,
        SystemTypeInfos = _systemTypeInfos,
        SuggestedSupplySystemName = _suggestedSupplySystemName,
        SuggestedReturnSystemName = _suggestedReturnSystemName,
        LastRevitSpec = _lastRevitSpec,
        LicenseStatus = ReadCurrentLicenseStatus(),
        IsDarkTheme = true
    };

    private void RefreshDocumentPipingInfo(Document doc)
    {
        var info = FloorHeatingPipeTypeManager.InspectDocumentPiping(doc);
        _pipeTypeInfos = info.PipeTypes
            .Select(p => new FhUiPipeTypeInfo(p.Name, p.IsSmartConManaged, p.HasCompatibleElbow, p.AvailableDiametersMm, p.Warning))
            .ToList();
        _pipeTypes = _pipeTypeInfos.Select(p => p.Name).ToList();
        _systemTypeInfos = info.SystemTypes
            .Select(s => new FhUiSystemTypeInfo(s.Name, s.Classification))
            .ToList();
        _systemTypes = _systemTypeInfos.Select(s => s.Name).ToList();
        _suggestedSupplySystemName = info.SuggestedSupplySystemName;
        _suggestedReturnSystemName = info.SuggestedReturnSystemName;
    }

    private void CaptureSpatialSnapshot(Document doc, List<SpatialElement> elements, FhSpatialKind kind)
    {
        _spatialKind = kind;
        _elementIds = elements.Select(e => e.Id.GetValue()).ToList();
        _lastResolvedPitches = null;

        var baseParams = new FhLayoutParams
        {
            PitchMm = 250,
            BendMode = _settings.BendMode,
            MaxLoopLengthMm = _settings.MaxLoopLengthMm,
            AllowInternalParallelism = false,
            SBendProfile = _settings.SBendProfile
        };

        var snaps = new List<FhUiRoomSnapshot>(elements.Count);
        var extractedRooms = new List<FhFloorRoom>(elements.Count);
        var idMap = new Dictionary<long, string>(elements.Count);
        for (var i = 0; i < elements.Count; i++)
        {
            var sp = elements[i];
            var fr = RevitFloorHeatingGeometryExtractor.ExtractFloorRoom(
                sp, baseParams, isHeated: true, collectorId: "C1", boundaryLocation: SpatialElementBoundaryLocation.Finish);
            extractedRooms.Add(fr);
            var eid = sp.Id.GetValue();
            idMap[eid] = fr.RoomId;
            snaps.Add(new FhUiRoomSnapshot
            {
                RoomId = fr.RoomId,
                Number = sp.Number ?? string.Empty,
                Name = sp.Name ?? fr.RoomId,
                AreaM2 = System.Math.Round(sp.Area * 0.09290304, 2),
                Boundary = fr.Boundary.Points,
                Holes = fr.Holes.Select(h => (IReadOnlyList<FhPoint>)h.Contour.Points).ToList(),
                ElementId = eid
            });

            if (!_settings.Rooms.ContainsKey(fr.RoomId))
            {
                var spaceLoadWatts = RevitFloorHeatingGeometryExtractor.TryReadSpaceHeatingLoadWatts(sp);
                _settings.Rooms[fr.RoomId] = FhRoomProfileClassifier.BuildDefaultSettings(sp.Name, spaceLoadWatts);
            }
        }

        _rooms = snaps;
        _doors = RevitFloorHeatingGeometryExtractor.DiscoverDoorPortals(
            doc, elements, idMap, extractedRooms, includeWallThickness: true).ToList();
        // Коллектор не ставится автоматически в случайную комнату —
        // если его нет в ExtensibleStorage, окно сразу просит пользователя кликнуть место на плане.
    }

    private (FhUiComputeResponse Response, FhFloorRoutingOutput? Output) ComputeInternal(
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        IReadOnlyList<FhDoorPortal> doorsSnap,
        FhRevitSpecSummary? revitSpec,
        bool prepareRevitPlan = false,
        CancellationToken cancellationToken = default)
    {
        if (roomsSnap.Count == 0)
        {
            return (new FhUiComputeResponse
            {
                CoreSuccess = false,
                Diagnostics = new[] { new FhDiagnostic(FhDiagnosticSeverity.Warning, "NO_ROOMS", "Не выбрано ни одного помещения.") }
            }, null);
        }

        var swTotal = System.Diagnostics.Stopwatch.StartNew();
        var colMap = new Dictionary<string, FhCollectorSettings>(StringComparer.OrdinalIgnoreCase);
        for (var ci = 0; ci < settings.Collectors.Count; ci++)
        {
            var cItem = settings.Collectors[ci];
            if (!string.IsNullOrWhiteSpace(cItem.CollectorId) && !colMap.ContainsKey(cItem.CollectorId))
                colMap[cItem.CollectorId] = cItem;
        }

        var roomAreas = new List<(string RoomId, double AreaM2)>(roomsSnap.Count);
        for (var i = 0; i < roomsSnap.Count; i++)
            roomAreas.Add((roomsSnap[i].RoomId, roomsSnap[i].AreaM2));

        // Предварительный автоподбор шага трубы (250 → 200 → 150 → 100 мм) для помещений с AutoPitch = true.
        var resolvedPitches = FloorHeatingAutoPitchEngine.SelectInitialPitches(settings, roomAreas);

        // Проход 1: запускаем ядро с честным пользовательским MaxLoopLengthMm и подобранными шагами.
        var swPass1 = System.Diagnostics.Stopwatch.StartNew();
        var graph = BuildFloorGraph(settings, roomsSnap, doorsSnap, pitchOverrides: resolvedPitches);
        FhFloorRoutingOutput output;
        try
        {
            output = _adapter.RouteFloor(graph, prepareRevitPlan: prepareRevitPlan, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var excDiags = new[] { new FhDiagnostic(FhDiagnosticSeverity.Error, "CORE_EXCEPTION", ex.Message) };
            var dumpPath = TrySaveFailureDump(graph, settings, roomsSnap, excDiags);
            SmartConLogger.Warn(
                "FloorHeating UI compute failed: " + ex.Message +
                (dumpPath is not null ? " [Dump=" + dumpPath + "]" : "") +
                " [Action: проверьте параметры коллектора и границы помещений]");
            return (new FhUiComputeResponse
            {
                CoreSuccess = false,
                IsFullyRigid = false,
                Diagnostics = excDiags
            }, null);
        }
        swPass1.Stop();

        var (thermalList, thermalByRoom) = ComputeThermalMap(settings, roomsSnap, output, resolvedPitches);

        // Уточнение шага после 1-го прохода: если вычет зоны транзитов или остывание подачи создали дефицит
        // в AutoPitch-комнате (напр., проходной санузел), сужаем шаг и пересчитываем маршрут до гидравлики.
        if (output.Layout.Success)
        {
            var (refinedPitches, pitchChanged) = FloorHeatingAutoPitchEngine.RefinePitchesAfterLayout(
                settings, roomAreas, thermalByRoom, resolvedPitches, output.Layout);
            if (pitchChanged)
            {
                var refinedGraph = BuildFloorGraph(settings, roomsSnap, doorsSnap, pitchOverrides: refinedPitches);
                try
                {
                    var refinedOut = _adapter.RouteFloor(refinedGraph, prepareRevitPlan: prepareRevitPlan, cancellationToken);
                    if (refinedOut.Layout.Success)
                    {
                        resolvedPitches = refinedPitches;
                        graph = refinedGraph;
                        output = refinedOut;
                        (thermalList, thermalByRoom) = ComputeThermalMap(settings, roomsSnap, output, resolvedPitches);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    SmartConLogger.Debug("FloorHeating AutoPitch post-transit refine skipped: " + ex.Message);
                }
            }
        }

        var hydraulics = output.RevitPlan is not null
            ? FloorHeatingHydraulicsEngine.EvaluateFloor(output.RevitPlan, settings, thermalByRoom, output.Layout)
            : FloorHeatingHydraulicsEngine.EvaluateFloorPreview(output.Layout, settings, thermalByRoom);

        // Точный пакетный подбор числа контуров по фактическому ΔP из EvaluateFloor (погрешность 0 кПа):
        // поднимаем сразу ВСЕ комнаты с реальным ΔP > MaxLoopPressureDropKpa за один повторный проход ядра
        // (вместо 3–4 последовательных проходов по одной комнате), не трогая ручные ForcedCircuitCount
        // и не превышая MaxCircuits коллектора.
        var dpExtraDiags = new List<FhDiagnostic>();
        var dpPasses = 0;
        var swDp = System.Diagnostics.Stopwatch.StartNew();
        if (settings.LimitLoopByPressureDrop && output.Layout.Success && hydraulics.Count > 0 && settings.MaxLoopPressureDropKpa > 1.0)
        {
            var forcedOverrides = new Dictionary<string, int>(StringComparer.Ordinal);
            var maxDpLimit = settings.MaxLoopPressureDropKpa;
            for (var iter = 0; iter < 2; iter++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var overRooms = hydraulics
                    .Where(h => h.TotalPressureDropKpa > maxDpLimit + 0.05)
                    .Where(h => !settings.Rooms.TryGetValue(h.RoomId, out var rs) || !rs.ForcedCircuitCount.HasValue)
                    .GroupBy(h => h.RoomId, StringComparer.Ordinal)
                    .Select(g => new
                    {
                        RoomId = g.Key,
                        CollectorId = g.First().CollectorId,
                        CurrentCount = hydraulics.Count(x => string.Equals(x.RoomId, g.Key, StringComparison.Ordinal)),
                        MaxDp = g.Max(x => x.TotalPressureDropKpa)
                    })
                    .OrderByDescending(x => x.MaxDp)
                    .ToList();
                if (overRooms.Count == 0) break;

                // Считаем остаток свободных выходов на каждом коллекторе и распределяем их самым нагруженным комнатам.
                var usedByCol = hydraulics
                    .GroupBy(h => h.CollectorId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                var batchChanges = new Dictionary<string, int>(StringComparer.Ordinal);
                var blockedByCap = new List<(string RoomName, string CollectorId, double MaxDp, int Used, int Cap)>();
                foreach (var rm in overRooms)
                {
                    colMap.TryGetValue(rm.CollectorId, out var col);
                    var colCap = col?.MaxCircuits ?? int.MaxValue;
                    var used = usedByCol.TryGetValue(rm.CollectorId, out var u) ? u : 0;
                    var roomName = roomsSnap.FirstOrDefault(r => r.RoomId == rm.RoomId)?.Name ?? rm.RoomId;
                    if (used + 1 > colCap)
                    {
                        blockedByCap.Add((roomName, rm.CollectorId, rm.MaxDp, used, colCap));
                        continue;
                    }

                    // Если превышение сильное (ΔP / ΔP_max > 3.2), сразу пробуем +2 (но только если есть порты).
                    var step = rm.MaxDp / maxDpLimit > 3.2 && used + 2 <= colCap ? 2 : 1;
                    batchChanges[rm.RoomId] = rm.CurrentCount + step;
                    usedByCol[rm.CollectorId] = used + step;
                }

                if (batchChanges.Count == 0)
                {
                    foreach (var b in blockedByCap)
                    {
                        dpExtraDiags.Add(new FhDiagnostic(
                            FhDiagnosticSeverity.Warning,
                            "DP_LIMIT_EXCEEDED",
                            "В помещении '" + b.RoomName + "' фактическое ΔP = " + b.MaxDp.ToString("0.0", CultureInfo.InvariantCulture) +
                            " кПа > " + maxDpLimit.ToString("0", CultureInfo.InvariantCulture) +
                            " кПа, но на коллекторе '" + b.CollectorId + "' нет свободного выхода для деления контура (" +
                            b.Used + "/" + b.Cap + ")."));
                    }
                    break;
                }

                var trialOverrides = new Dictionary<string, int>(forcedOverrides, StringComparer.Ordinal);
                foreach (var kv in batchChanges) trialOverrides[kv.Key] = kv.Value;

                var candGraph = BuildFloorGraph(settings, roomsSnap, doorsSnap, trialOverrides, resolvedPitches);
                FhFloorRoutingOutput? candOutput = null;
                try
                {
                    candOutput = _adapter.RouteFloor(candGraph, prepareRevitPlan: prepareRevitPlan, cancellationToken);
                    dpPasses++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    SmartConLogger.Debug("FloorHeating ΔP batch refine skipped: " + ex.Message);
                }

                // Резервный вариант: если пакетное деление не прошло (например, узкая дверь),
                // пробуем добавить +1 только самой нагруженной комнате.
                var candInvalid = candOutput is null || !candOutput.Layout.Success || (prepareRevitPlan && candOutput.RevitPlan is null);
                if (candInvalid && batchChanges.Count > 1)
                {
                    var top = overRooms.First(r => batchChanges.ContainsKey(r.RoomId));
                    trialOverrides = new Dictionary<string, int>(forcedOverrides, StringComparer.Ordinal)
                    {
                        [top.RoomId] = top.CurrentCount + 1
                    };
                    candGraph = BuildFloorGraph(settings, roomsSnap, doorsSnap, trialOverrides, resolvedPitches);
                    try
                    {
                        candOutput = _adapter.RouteFloor(candGraph, prepareRevitPlan: prepareRevitPlan, cancellationToken);
                        dpPasses++;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        SmartConLogger.Debug("FloorHeating ΔP single refine skipped: " + ex.Message);
                        candOutput = null;
                    }
                }

                if (candOutput is null || !candOutput.Layout.Success || (prepareRevitPlan && candOutput.RevitPlan is null))
                {
                    var worst = overRooms[0];
                    var worstName = roomsSnap.FirstOrDefault(r => r.RoomId == worst.RoomId)?.Name ?? worst.RoomId;
                    dpExtraDiags.Add(new FhDiagnostic(
                        FhDiagnosticSeverity.Warning,
                        "DP_LIMIT_EXCEEDED",
                        "В помещении '" + worstName + "' фактическое ΔP = " + worst.MaxDp.ToString("0.0", CultureInfo.InvariantCulture) +
                        " кПа > " + maxDpLimit.ToString("0", CultureInfo.InvariantCulture) +
                        " кПа, но добавить ещё контур не удалось (ограничение проёма или коллектора)."));
                    break;
                }

                forcedOverrides = trialOverrides;
                var (candThermalList, candThermalByRoom) = ComputeThermalMap(settings, roomsSnap, candOutput, resolvedPitches);
                var candHydraulics = candOutput.RevitPlan is not null
                    ? FloorHeatingHydraulicsEngine.EvaluateFloor(candOutput.RevitPlan, settings, candThermalByRoom, candOutput.Layout)
                    : FloorHeatingHydraulicsEngine.EvaluateFloorPreview(candOutput.Layout, settings, candThermalByRoom);
                output = candOutput;
                graph = candGraph;
                thermalList = candThermalList;
                thermalByRoom = candThermalByRoom;
                hydraulics = candHydraulics;
            }
        }
        swDp.Stop();

        lock (_stateLock)
            _lastResolvedPitches = new Dictionary<string, double>(resolvedPitches, StringComparer.Ordinal);

        var swSvg = System.Diagnostics.Stopwatch.StartNew();
        var svgCircuits = BuildSvgDrawData(output.Layout);
        swSvg.Stop();

        swTotal.Stop();
        var firstDiag = output.Layout.Diagnostics.Count > 0 ? output.Layout.Diagnostics[0].Code : "none";
        var failDumpPath = !output.Layout.Success && settings.Collectors.Count > 0
            ? TrySaveFailureDump(graph, settings, roomsSnap, output.Layout.Diagnostics)
            : null;
        var totalQ8Elbows = output.Layout.Rooms.Sum(r => r.Circuits.Sum(c => c.ElbowCount));
        var totalQ8UTurns = output.Layout.Rooms.Sum(r => r.Circuits.Sum(c => c.UTurnCount));
        var totalQ8Angle = output.Layout.Rooms.Sum(r => r.Circuits.Sum(c => c.TotalTurnAngleDeg));
        var q7ForeignRooms = output.Layout.Rooms.Count(r => r.ForeignTransitLengthMm > 0.01);
        var planSBendSlots = output.Layout.Rooms.Sum(r => r.Circuits.Sum(c => c.SBendSlots?.Count ?? 0));
        SmartConLogger.Info(
            "FloorHeating UI compute: ok=" + output.Layout.Success +
            ", rigid=" + (output.RevitPlan?.IsFullyRigidRevitBuild ?? false) +
            ", mode=" + settings.RoutingMode +
            ", profile=" + settings.SBendProfile +
            ", planSBends=" + planSBendSlots +
            ", cols=" + settings.Collectors.Count +
            ", q8Elbows=" + totalQ8Elbows +
            ", q8UTurns=" + totalQ8UTurns +
            ", q8Angle=" + totalQ8Angle.ToString("0.0", CultureInfo.InvariantCulture) +
            ", q7ForeignRooms=" + q7ForeignRooms +
            ", pass1Ms=" + swPass1.ElapsedMilliseconds +
            ", dpPasses=" + dpPasses +
            ", dpMs=" + swDp.ElapsedMilliseconds +
            ", svgMs=" + swSvg.ElapsedMilliseconds +
            ", totalMs=" + swTotal.ElapsedMilliseconds +
            ", pens=" + output.Layout.WallPenetrations.Count +
            ", diags=" + output.Layout.Diagnostics.Count +
            " (" + firstDiag + ")" +
            (failDumpPath is not null ? " dump=" + failDumpPath : ""));

        // Детально логируем причины non-rigid плана (ok=True && !rigid) для быстрой диагностики ядра.
        if (output.Layout.Success && output.RevitPlan is { IsFullyRigidRevitBuild: false } nonRigidPlan)
        {
            LogNonRigidPlanDetails(nonRigidPlan, graph, settings, roomsSnap);
        }

        var specTotals = new FhUiSpecTotals
        {
            StraightPipeM = System.Math.Round(hydraulics.Sum(h => h.StraightPipeLengthM), 2),
            ElbowsM = System.Math.Round(hydraulics.Sum(h => h.ElbowsLengthM), 2),
            ElbowCount = hydraulics.Sum(h => h.ElbowCount),
            UTurnsM = System.Math.Round(hydraulics.Sum(h => h.UTurnsLengthM), 2),
            UTurnCount = hydraulics.Sum(h => h.UTurnCount),
            PlanSBendsM = System.Math.Round(hydraulics.Sum(h => h.SBendsLengthM), 2),
            PlanSBendCount = hydraulics.Sum(h => h.PlanSBendCount),
            VerticalSBendsM = System.Math.Round(hydraulics.Sum(h => h.VerticalSBendsLengthM), 2),
            VerticalSBendCount = hydraulics.Sum(h => h.VerticalSBendCount),
            TotalM = System.Math.Round(hydraulics.Sum(h => h.TotalLengthM), 2)
        };

        var continued = new Dictionary<string, string>(StringComparer.Ordinal);
        var perimZonesByRoom = new Dictionary<string, IReadOnlyList<FhPerimeterZoneGeometry>>(StringComparer.Ordinal);
        for (var i = 0; i < output.Layout.Rooms.Count; i++)
        {
            var rm = output.Layout.Rooms[i];
            if (!string.IsNullOrEmpty(rm.ContinuedFromRoomId))
                continued[rm.RoomId] = rm.ContinuedFromRoomId!;
            if (rm.PerimeterZones is { Count: > 0 })
                perimZonesByRoom[rm.RoomId] = rm.PerimeterZones;
        }

        var fwdDirs = output.Layout.CollectorForwardDirs is not null
            ? output.Layout.CollectorForwardDirs.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
            : new Dictionary<string, FhPoint>(StringComparer.Ordinal);

        var diagnostics = new List<FhDiagnostic>(output.Layout.Diagnostics.Count + 2);
        for (var i = 0; i < output.Layout.Diagnostics.Count; i++)
        {
            var d = output.Layout.Diagnostics[i];
            // Разброс длин контуров — предупреждение (регулируется расходомерами), а не блокирующая ошибка.
            if (string.Equals(d.Code, "FLOOR_ROOM_BALANCE", StringComparison.Ordinal))
                diagnostics.Add(d with { Severity = FhDiagnosticSeverity.Warning });
            else
                diagnostics.Add(d);
        }
        diagnostics.AddRange(dpExtraDiags);
        AppendBalanceWarnings(diagnostics, output.Layout, roomsSnap);

        return (new FhUiComputeResponse
        {
            CoreSuccess = output.Layout.Success,
            IsFullyRigid = output.RevitPlan?.IsFullyRigidRevitBuild ?? output.Layout.PreviewIsFullyRigid ?? false,
            CalcTimeMs = output.CalcTimeMs,
            Diagnostics = diagnostics,
            ContinuedRooms = continued,
            CollectorForwardDirs = fwdDirs,
            WallPenetrations = output.Layout.WallPenetrations,
            PerimeterZonesByRoom = perimZonesByRoom,
            Circuits = svgCircuits,
            ThermalResults = thermalList,
            Hydraulics = hydraulics,
            SpecTotals = specTotals,
            RevitSpec = revitSpec,
            LicenseStatus = FhLicenseErrorCodes.IsLicenseError(output.RevitPrepareError) ? ReadCurrentLicenseStatus() : null,
            LicenseErrorCode = FhLicenseErrorCodes.IsLicenseError(output.RevitPrepareError)
                ? FhLicenseErrorCodes.ExtractCode(output.RevitPrepareError)
                : null
        }, output);
    }

    /// <summary>
    /// Формирует понятные неблокирующие предупреждения о разбалансировке контуров (отклонение > 5 % от среднего)
    /// по каждому многоконтурному помещению, так как ядро вызывается с <c>MaxAllowedSpreadPct = null</c>.
    /// </summary>
    private static void AppendBalanceWarnings(
        List<FhDiagnostic> diagnostics,
        FhFloorLayoutResult layout,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap)
    {
        if (diagnostics.Any(d => string.Equals(d.Code, "FLOOR_ROOM_BALANCE", StringComparison.Ordinal)))
            return;

        const double warnSpreadPct = 5.0;
        var transitMap = new Dictionary<(string RoomId, int CircuitIndex), double>();
        for (var i = 0; i < layout.Transits.Count; i++)
        {
            var t = layout.Transits[i];
            transitMap[(t.RoomId, t.CircuitIndex)] = t.LengthMm;
        }

        for (var i = 0; i < layout.Rooms.Count; i++)
        {
            var rm = layout.Rooms[i];
            if (rm.Circuits.Count <= 1) continue;

            var lengths = new double[rm.Circuits.Count];
            for (var c = 0; c < rm.Circuits.Count; c++)
            {
                var cir = rm.Circuits[c];
                // Берём активную + внутреннюю длину и прибавляем реальный внешний транзит из layout.Transits (без двойного учёта).
                var extMm = transitMap.TryGetValue((rm.RoomId, cir.CircuitIndex), out var trLen)
                    ? trLen
                    : cir.ExternalTransitLengthMm;
                lengths[c] = cir.ActiveLengthMm + cir.InternalTransitLengthMm + extMm;
            }

            var minMm = lengths.Min();
            var maxMm = lengths.Max();
            var avgMm = lengths.Average();
            if (avgMm <= 1e-6) continue;

            var spreadPct = 100.0 * (maxMm - minMm) / (2.0 * avgMm);
            if (spreadPct <= warnSpreadPct) continue;

            var roomName = roomsSnap.FirstOrDefault(r => string.Equals(r.RoomId, rm.RoomId, StringComparison.Ordinal))?.Name ?? rm.RoomId;
            var ruCulture = CultureInfo.GetCultureInfo("ru-RU");
            var hasQ8 = rm.Circuits.All(c => c.EquivalentHydraulicLengthMm > 0.0);
            var q8Suffix = string.Empty;
            if (hasQ8)
            {
                var hydMinM = rm.Circuits.Min(c => c.EquivalentHydraulicLengthMm) / 1000.0;
                var hydMaxM = rm.Circuits.Max(c => c.EquivalentHydraulicLengthMm) / 1000.0;
                var elbows = rm.Circuits.Sum(c => c.ElbowCount);
                var uTurns = rm.Circuits.Sum(c => c.UTurnCount);
                q8Suffix = " Гидравлическая длина L_hyd: " + hydMinM.ToString("0.0", ruCulture) + "–" +
                           hydMaxM.ToString("0.0", ruCulture) + " м (отводов: " + elbows + ", калачей: " + uTurns + ").";
            }
            var msg = "В помещении «" + roomName + "» разброс длин контуров составляет ±" +
                      spreadPct.ToString("0.0", ruCulture) + "% (от " +
                      (minMm / 1000.0).ToString("0.0", ruCulture) + " до " +
                      (maxMm / 1000.0).ToString("0.0", ruCulture) + " м)." + q8Suffix +
                      " Построение разрешено — выровняйте расходы расходомерами на коллекторе или измените шаг/число контуров.";
            diagnostics.Add(new FhDiagnostic(
                FhDiagnosticSeverity.Warning,
                "FLOOR_ROOM_BALANCE",
                msg,
                MeasuredValue: System.Math.Round(spreadPct, 2),
                LimitValue: warnSpreadPct));
        }
    }

    private static FhRevitSpecSummary? TryReadExistingSpec(Document doc)
    {
        try
        {
            var s = FloorHeatingRevitQuantityReader.ReadSummary(doc, ActiveGenerationTag);
            return s.PipeCount > 0 ? s : null;
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("Skip reading existing FloorHeating spec: " + ex.Message);
            return null;
        }
    }

    private sealed class ActionExternalEventHandler : IExternalEventHandler
    {
        private readonly Queue<(Action<UIApplication> Run, Action Cancel)> _queue = new();
        private readonly object _lock = new();

        public void Enqueue(Action<UIApplication> action, Action cancel)
        {
            lock (_lock) _queue.Enqueue((action, cancel));
        }

        public void CancelPending()
        {
            List<Action> toCancel;
            lock (_lock)
            {
                toCancel = _queue.Select(x => x.Cancel).ToList();
                _queue.Clear();
            }
            for (var i = 0; i < toCancel.Count; i++) toCancel[i]();
        }

        public void Execute(UIApplication app)
        {
            while (true)
            {
                (Action<UIApplication> Run, Action Cancel)? next = null;
                lock (_lock)
                {
                    if (_queue.Count > 0) next = _queue.Dequeue();
                }
                if (next is null) break;
                next.Value.Run(app);
            }
        }

        public string GetName() => "SmartCon.FloorHeating.ExternalEvent";
    }
}
