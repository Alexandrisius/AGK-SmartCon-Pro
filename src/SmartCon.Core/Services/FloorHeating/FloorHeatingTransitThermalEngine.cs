using System.Globalization;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Погонные коэффициенты теплопередачи одной транзитной трубы в конструкции пола
/// (согласованная модель Valtec 6.3 + СП 61.13330 + EN 1264-3 п. 4.1.2.1).
/// </summary>
/// <param name="UpLinearWPerMK">Погонный коэффициент теплоотдачи вверх на 1 м трубы, Вт/(м·°C).</param>
/// <param name="DownLinearWPerMK">Погонный коэффициент теплопотерь вниз на 1 м трубы, Вт/(м·°C).</param>
/// <param name="InsulationResistanceLinMKPerW">Линейное термическое сопротивление трубной изоляции, м·°C/Вт.</param>
/// <param name="EffectiveSpacingM">Эффективная ширина теплового потока на одну трубу (шаг пучка), м.</param>
/// <param name="RUpM2KPerW">Приведённое термическое сопротивление слоёв над транзитной трубой (с 1/α⁺), м²·°C/Вт.</param>
/// <param name="RDownM2KPerW">Приведённое термическое сопротивление слоёв под транзитной трубой (с 1/α⁻), м²·°C/Вт.</param>
/// <param name="PipeAndInsulResistanceLinMKPerW">Суммарное линейное сопротивление стенки трубы и её изоляции, м·°C/Вт.</param>
public sealed record FhTransitPipeThermalModel(
    double UpLinearWPerMK,
    double DownLinearWPerMK,
    double InsulationResistanceLinMKPerW,
    double EffectiveSpacingM,
    double RUpM2KPerW,
    double RDownM2KPerW,
    double PipeAndInsulResistanceLinMKPerW);

/// <summary>
/// Взаимосвязанный теплотехнический движок этажа с учётом прокладки транзитных трубопроводов:
/// рассчитывает теплоотдачу транзитов вверх/вниз (в стяжке 1-го слоя или в толще ЭППС 2-го слоя),
/// вычитает площадь и теплоотдачу транзитов из нагрузки собственных контуров проходных помещений,
/// а также итерационно вычисляет остывание теплоносителя в подводках до входа в дальние помещения.
/// </summary>
public static partial class FloorHeatingTransitThermalEngine
{
    /// <summary>
    /// Выполняет связанный теплотехнический расчёт всего этажа:
    /// учитывает площадь вырезов транзитов, их теплоотдачу в проходные помещения (в т.ч. неотапливаемые коридоры),
    /// остывание теплоносителя в подающем/обратном транзите и реальную нагрузку собственных контуров для гидравлики.
    /// </summary>
    public static (List<FhRoomThermalResult> List, Dictionary<string, FhRoomThermalResult> Map) EvaluateFloor(
        FhProjectSettings settings,
        IReadOnlyList<(string RoomId, double AreaM2)> rooms,
        FhFloorLayoutResult? layout,
        IReadOnlyDictionary<string, double>? pitchOverrides = null)
    {
        var colMap = new Dictionary<string, FhCollectorSettings>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < settings.Collectors.Count; i++)
        {
            var c = settings.Collectors[i];
            if (!string.IsNullOrWhiteSpace(c.CollectorId) && !colMap.ContainsKey(c.CollectorId))
                colMap[c.CollectorId] = c;
        }

        var layoutRoomMap = new Dictionary<string, FhFloorRoomLayout>(StringComparer.Ordinal);
        if (layout?.Rooms is not null)
        {
            for (var i = 0; i < layout.Rooms.Count; i++)
                layoutRoomMap[layout.Rooms[i].RoomId] = layout.Rooms[i];
        }

        // Собираем статистику длин транзитных труб по каждой проходной комнате и число контуров на комнату.
        var roomAreaMap = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var roomSettingsMap = new Dictionary<string, FhRoomDesignSettings>(rooms.Count, StringComparer.Ordinal);
        var roomColMap = new Dictionary<string, FhCollectorSettings?>(rooms.Count, StringComparer.Ordinal);
        var roomCircuitCount = new Dictionary<string, int>(rooms.Count, StringComparer.Ordinal);

        for (var i = 0; i < rooms.Count; i++)
        {
            var (roomId, areaM2) = rooms[i];
            roomAreaMap[roomId] = System.Math.Max(0.01, areaM2);
            var rs = settings.Rooms.TryGetValue(roomId, out var found) ? found : new FhRoomDesignSettings();
            if (pitchOverrides is not null && pitchOverrides.TryGetValue(roomId, out var ovPitch) && ovPitch >= 50.0)
                rs = rs with { PitchMm = ovPitch };
            roomSettingsMap[roomId] = rs;

            layoutRoomMap.TryGetValue(roomId, out var lrm);
            var assignedColId = rs.CollectorId ?? lrm?.CollectorId;
            FhCollectorSettings? col = null;
            if (assignedColId is not null) colMap.TryGetValue(assignedColId, out col);
            col ??= settings.Collectors.FirstOrDefault();
            roomColMap[roomId] = col;
            roomCircuitCount[roomId] = System.Math.Max(1, lrm?.Circuits.Count ?? 1);
        }

        // Суммарная длина всех транзитных труб внутри каждой проходной комнаты (подача + обратка, м).
        // Ядро Q7 (ForeignTransitLengthMm) считает ТОЛЬКО чужие транзиты (pass.room_id != transit.room_id),
        // поэтому собственные входные проходы всегда добираем из layout.Transits, не отключая их глобальным флагом.
        var transitLenInRoomM = new Dictionary<string, double>(StringComparer.Ordinal);
        var hasTransits = layout is { Success: true, Transits.Count: > 0 };
        if (hasTransits)
        {
            var foreignByPassagesM = new Dictionary<string, double>(StringComparer.Ordinal);
            var ownByPassagesM = new Dictionary<string, double>(StringComparer.Ordinal);
            for (var i = 0; i < layout!.Transits.Count; i++)
            {
                var tr = layout.Transits[i];
                for (var p = 0; p < tr.Passages.Count; p++)
                {
                    var pas = tr.Passages[p];
                    var lenM = (SumPrimitivesLengthMm(pas.Supply) + SumPrimitivesLengthMm(pas.Return)) / 1000.0;
                    if (lenM <= 1e-4) continue;
                    var targetDict = string.Equals(pas.RoomId, tr.RoomId, StringComparison.Ordinal)
                        ? ownByPassagesM
                        : foreignByPassagesM;
                    targetDict[pas.RoomId] = targetDict.TryGetValue(pas.RoomId, out var prev) ? prev + lenM : lenM;
                }
            }

            var seenRooms = new HashSet<string>(ownByPassagesM.Keys, StringComparer.Ordinal);
            seenRooms.UnionWith(foreignByPassagesM.Keys);
            foreach (var lrm in layoutRoomMap.Values)
            {
                if (lrm.ForeignTransitLengthMm > 0.01)
                    seenRooms.Add(lrm.RoomId);
            }

            foreach (var rid in seenRooms)
            {
                var ownM = ownByPassagesM.TryGetValue(rid, out var om) ? om : 0.0;
                var foreignM = layoutRoomMap.TryGetValue(rid, out var lrm) && lrm.ForeignTransitLengthMm > 0.01
                    ? lrm.ForeignTransitLengthMm / 1000.0
                    : (foreignByPassagesM.TryGetValue(rid, out var fm) ? fm : 0.0);
                var totalM = ownM + foreignM;
                if (totalM > 1e-4)
                    transitLenInRoomM[rid] = totalM;
            }
        }

        // Площадь пола, занятая пучками транзитов (только для однослойной схемы; в 2 слоях транзиты под утеплителем).
        var transitAreaM2 = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var effectiveAreaM2 = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        for (var i = 0; i < rooms.Count; i++)
        {
            var roomId = rooms[i].RoomId;
            var fullArea = roomAreaMap[roomId];
            var trArea = 0.0;
            var hasQ7Area = false;
            if (settings.RoutingMode == FhFloorRoutingMode.SingleLayerCutout &&
                hasTransits &&
                transitLenInRoomM.TryGetValue(roomId, out var lenInRm) && lenInRm > 0.05)
            {
                if (layoutRoomMap.TryGetValue(roomId, out var lrm))
                {
                    // Предпочитаем точную площадь объединения вырезов Q7 от ядра, без повторного расчёта полигонов в C#.
                    if (lrm.ForeignTransitAreaM2 > 0.001)
                    {
                        trArea = lrm.ForeignTransitAreaM2;
                        hasQ7Area = true;
                    }
                    else if (lrm.TransitChannels.Count > 0)
                    {
                        for (var h = 0; h < lrm.TransitChannels.Count; h++)
                            trArea += ComputePolygonAreaM2(lrm.TransitChannels[h].Contour.Points);
                    }
                }
                if (!hasQ7Area && trArea <= 0.05)
                    trArea = lenInRm * 0.065;
                trArea = System.Math.Min(fullArea * 0.85, trArea);
            }
            transitAreaM2[roomId] = trArea;
            var exclArea = SumManualExclusionsAreaM2(roomSettingsMap[roomId].ManualExclusions);
            // Для микро-помещений или больших вырезов сохраняем пропорциональный минимум, чтобы EffectiveHeatedAreaM2 не вырождалась в 0.
            effectiveAreaM2[roomId] = System.Math.Max(fullArea * 0.10, fullArea - trArea - exclArea);
        }

        // Итерационное сведение (3 обновления транзитов + финальный пересчёт собственных контуров).
        var supplyTempInRoom = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var returnTempInRoom = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var transitGainUp = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var transitLossPerLoop = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var transitSupplyCooling = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var ownDesignWattsMap = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var roomFullReqWattsMap = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var roomTransitBEffMap = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var loopMassFlowKgS = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var baseThermal = new Dictionary<string, FhRoomThermalResult>(rooms.Count, StringComparer.Ordinal);

        for (var i = 0; i < rooms.Count; i++)
        {
            var id = rooms[i].RoomId;
            var col = roomColMap[id];
            supplyTempInRoom[id] = col?.SupplyTempC ?? 42.0;
            returnTempInRoom[id] = col?.ReturnTempC ?? 35.0;
        }

        var belowTempC = ResolveBelowTempC(settings.Pie);
        // При наличии транзитов делаем 3 шага обновления транзитов и 4-й финальный расчёт собственных контуров,
        // чтобы t₀ треб. и заметки краевой зоны точно отражали итоговый приток тепла от транзитов.
        var totalPasses = hasTransits ? 4 : 1;

        for (var iter = 0; iter < totalPasses; iter++)
        {
            // 1. Теплотехнический расчёт собственных контуров каждой отапливаемой комнаты на эффективной t₁_вх и A_собств.
            for (var i = 0; i < rooms.Count; i++)
            {
                var id = rooms[i].RoomId;
                var rs = roomSettingsMap[id];
                if (!rs.IsHeated) continue;

                var fullArea = roomAreaMap[id];
                var ownArea = effectiveAreaM2[id];
                var col = roomColMap[id];
                var t1Col = col?.SupplyTempC ?? 42.0;
                var t2Col = col?.ReturnTempC ?? 35.0;
                var deltaTCol = System.Math.Max(1.0, t1Col - t2Col);

                var t1Eff = supplyTempInRoom[id];
                var t2Eff = returnTempInRoom[id];

                // Полная требуемая тепловая нагрузка комнаты и остаток, который нужно догреть собственным контуром.
                var reqTotalW = rs.HeatLossMode == FhHeatLossMode.TotalWatts
                    ? System.Math.Max(0.0, rs.HeatLossValue)
                    : System.Math.Max(0.0, rs.HeatLossValue) * fullArea;
                roomFullReqWattsMap[id] = reqTotalW;

                var gainFromTransitsW = transitGainUp.TryGetValue(id, out var gTr) ? gTr : 0.0;
                var ownReqW = System.Math.Max(0.0, reqTotalW - gainFromTransitsW);

                // Передаём в базовый Valtec-движок именно остаточную нагрузку ownReqW на площади ownArea,
                // чтобы t₀ треб. и проверка краевой зоны (Valtec 6.4) не завышались из-за вычета зоны транзитов.
                // При наличии рантовых зон (EN 1264-3) считаем раздельно: Q = q(p_edge)·A_R + q(p_main)·A_A.
                var roomForOwn = rs with
                {
                    HeatLossMode = FhHeatLossMode.TotalWatts,
                    HeatLossValue = ownReqW
                };

                var perimAreaM2 = 0.0;
                var perimPitchMm = 0.0;
                if (layoutRoomMap.TryGetValue(id, out var lrmForPerim) && lrmForPerim.PerimeterZones is { Count: > 0 } pZones)
                {
                    var weightedPitch = 0.0;
                    for (var pzIdx = 0; pzIdx < pZones.Count; pzIdx++)
                    {
                        var pz = pZones[pzIdx];
                        if (pz.AreaM2 <= 0.0 || pz.PitchMm < 50.0) continue;
                        perimAreaM2 += pz.AreaM2;
                        weightedPitch += pz.PitchMm * pz.AreaM2;
                    }
                    if (perimAreaM2 > 1e-4)
                        perimPitchMm = weightedPitch / perimAreaM2;
                }
                else if (lrmForPerim is not null && lrmForPerim.Circuits.Count > 0 && rs.EdgePerimeterZones is { Count: > 0 })
                {
                    var circuitPerimArea = lrmForPerim.Circuits.Sum(c => c.PerimeterZoneAreaM2 ?? 0.0);
                    if (circuitPerimArea > 1e-4)
                    {
                        perimAreaM2 = circuitPerimArea;
                        var rawPitch = rs.EdgePerimeterZones.Where(e => e.WidthMm > 150.0 && e.PitchMm >= 50.0)
                            .Select(e => e.PitchMm)
                            .DefaultIfEmpty(100.0)
                            .Min();
                        perimPitchMm = rs.PitchMm > 50.0
                            ? System.Math.Max(50.0, System.Math.Min(rawPitch, rs.PitchMm - 50.0))
                            : 50.0;
                    }
                }

                var calc = perimAreaM2 > 1e-4 && perimPitchMm >= 50.0
                    ? FloorHeatingThermalEngine.CalculateRoomWithPerimeterZone(
                        id, ownArea, roomForOwn, settings.Pie, settings, t1Eff, t2Eff, perimAreaM2, perimPitchMm)
                    : FloorHeatingThermalEngine.CalculateRoom(
                        id, ownArea, roomForOwn, settings.Pie, settings, t1Eff, t2Eff);
                baseThermal[id] = calc;

                var ownCapUpW = calc.ActualUpwardWPerM2 * ownArea;

                // Контур физически не может отдать в комнату больше, чем его теплоотдача на площади A_own при t₁_вх/t₂.
                var ownUpDesignW = reqTotalW > 0.5
                    ? System.Math.Min(ownReqW, ownCapUpW)
                    : ownCapUpW;
                var ownDownW = calc.DownwardLossWPerM2 * ownArea;
                var ownTotalW = ownUpDesignW + ownDownW;
                ownDesignWattsMap[id] = ownTotalW;

                var nCirc = roomCircuitCount[id];
                var extTrLoss = transitLossPerLoop.TryGetValue(id, out var eLoss) ? eLoss : 0.0;
                var loopTotalW = ownTotalW / nCirc + extTrLoss;

                var fluidProps = FloorHeatingFluidCatalog.GetProperties(
                    col?.HeatCarrier ?? FhHeatCarrierType.Water,
                    0.5 * (t1Col + t2Col));
                loopMassFlowKgS[id] = System.Math.Max(MinLoopMassFlowKgS, loopTotalW / (fluidProps.SpecificHeatJPerKgK * deltaTCol));
            }

            if (!hasTransits || iter == totalPasses - 1) break;

            // 2. Проход по всем транзитам этажа: теплоотдача в проходные комнаты + остывание к целевым комнатам.
            transitGainUp.Clear();
            roomTransitBEffMap.Clear();
            var targetLossSum = new Dictionary<string, double>(StringComparer.Ordinal);
            var targetCoolingSupSum = new Dictionary<string, double>(StringComparer.Ordinal);
            var targetCoolingRetSum = new Dictionary<string, double>(StringComparer.Ordinal);
            var targetTransitCount = new Dictionary<string, int>(StringComparer.Ordinal);

            // Предрасчитываем физическую модель транзитной трубы для каждой проходной комнаты.
            var roomTransitModel = new Dictionary<string, FhTransitPipeThermalModel>(StringComparer.Ordinal);
            foreach (var kv in transitLenInRoomM)
            {
                var pRoomId = kv.Key;
                var pRs = roomSettingsMap.TryGetValue(pRoomId, out var foundRs) ? foundRs : new FhRoomDesignSettings();
                var pCov = FhFloorCoveringCatalog.GetOrDefault(pRs.CoveringPresetId);
                var rCov = System.Math.Max(0.0, pRs.CustomCoveringResistance ?? pCov.ThermalResistance);
                var bEff = settings.RoutingMode == FhFloorRoutingMode.SingleLayerCutout
                    ? (transitAreaM2.TryGetValue(pRoomId, out var aTr) && aTr > 0.05
                        ? Clamp(aTr / kv.Value, 0.055, 0.16)
                        : 0.075)
                    : 0.10;
                roomTransitBEffMap[pRoomId] = bEff;
                roomTransitModel[pRoomId] = BuildTransitPipeModel(settings.Pie, settings, rCov, bEff);
            }

            for (var i = 0; i < layout!.Transits.Count; i++)
            {
                var tr = layout.Transits[i];
                var targetId = tr.RoomId;
                colMap.TryGetValue(tr.CollectorId, out var col);
                col ??= settings.Collectors.FirstOrDefault();
                var t1Col = col?.SupplyTempC ?? 42.0;
                var t2Col = col?.ReturnTempC ?? 35.0;
                var cp = FloorHeatingFluidCatalog.GetProperties(
                    col?.HeatCarrier ?? FhHeatCarrierType.Water,
                    0.5 * (t1Col + t2Col)).SpecificHeatJPerKgK;
                var mDot = loopMassFlowKgS.TryGetValue(targetId, out var mf) ? mf : 0.025;

                // Подача идёт от коллектора (Passages[0]) к целевой комнате (Passages[last]) по экспоненте остывания.
                var tSup = t1Col;
                var circuitTransitLossW = 0.0;
                for (var p = 0; p < tr.Passages.Count; p++)
                {
                    var pas = tr.Passages[p];
                    var supLenM = SumPrimitivesLengthMm(pas.Supply) / 1000.0;
                    if (supLenM <= 1e-4) continue;
                    if (!roomTransitModel.TryGetValue(pas.RoomId, out var model)) continue;

                    var tRoomP = roomSettingsMap.TryGetValue(pas.RoomId, out var pRs) ? pRs.IndoorTempC : 20.0;
                    var (tSupNext, qUp, qDown) = ComputeExponentialSegmentHeatTransfer(
                        model, tSup, supLenM, tRoomP, belowTempC, mDot, cp);
                    transitGainUp[pas.RoomId] = (transitGainUp.TryGetValue(pas.RoomId, out var cur) ? cur : 0.0) + System.Math.Max(0.0, qUp);
                    circuitTransitLossW += System.Math.Max(0.0, qUp + qDown);
                    tSup = tSupNext;
                }

                // Обратка идёт от целевой комнаты (Passages[last]) обратно к коллектору (Passages[0]).
                var tRet = returnTempInRoom.TryGetValue(targetId, out var prevRet) ? prevRet : t2Col;
                var retDropSum = 0.0;
                for (var p = tr.Passages.Count - 1; p >= 0; p--)
                {
                    var pas = tr.Passages[p];
                    var retLenM = SumPrimitivesLengthMm(pas.Return) / 1000.0;
                    if (retLenM <= 1e-4) continue;
                    if (!roomTransitModel.TryGetValue(pas.RoomId, out var model)) continue;

                    var tRoomP = roomSettingsMap.TryGetValue(pas.RoomId, out var pRs) ? pRs.IndoorTempC : 20.0;
                    var (tRetNext, qUp, qDown) = ComputeExponentialSegmentHeatTransfer(
                        model, tRet, retLenM, tRoomP, belowTempC, mDot, cp);
                    transitGainUp[pas.RoomId] = (transitGainUp.TryGetValue(pas.RoomId, out var cur) ? cur : 0.0) + System.Math.Max(0.0, qUp);
                    circuitTransitLossW += System.Math.Max(0.0, qUp + qDown);
                    retDropSum += System.Math.Max(0.0, tRet - tRetNext);
                    tRet = tRetNext;
                }

                targetLossSum[targetId] = (targetLossSum.TryGetValue(targetId, out var ls) ? ls : 0.0) + circuitTransitLossW;
                targetCoolingSupSum[targetId] = (targetCoolingSupSum.TryGetValue(targetId, out var cs) ? cs : 0.0) + System.Math.Max(0.0, t1Col - tSup);
                targetCoolingRetSum[targetId] = (targetCoolingRetSum.TryGetValue(targetId, out var cr) ? cr : 0.0) + retDropSum;
                targetTransitCount[targetId] = (targetTransitCount.TryGetValue(targetId, out var cnt) ? cnt : 0) + 1;
            }

            // Обновляем входные температуры комнат и потери на контур без искусственного потолка (ограничение только физическое).
            foreach (var kv in targetTransitCount)
            {
                var targetId = kv.Key;
                var cnt = System.Math.Max(1, kv.Value);
                var col = roomColMap.TryGetValue(targetId, out var c) ? c : settings.Collectors.FirstOrDefault();
                var t1Col = col?.SupplyTempC ?? 42.0;
                var t2Col = col?.ReturnTempC ?? 35.0;
                var tRoomTarget = roomSettingsMap.TryGetValue(targetId, out var targetRs) ? targetRs.IndoorTempC : 20.0;
                var maxPhysicalCool = System.Math.Max(0.0, t1Col - (tRoomTarget + 0.5));

                var coolSup = Clamp(targetCoolingSupSum[targetId] / cnt, 0.0, maxPhysicalCool);
                var t1EffRoom = t1Col - coolSup;
                var coolRet = Clamp(targetCoolingRetSum[targetId] / cnt, 0.0, System.Math.Max(0.0, t1EffRoom - t2Col - 0.5));
                var t2EffRoom = t1EffRoom > t2Col + 0.5
                    ? System.Math.Min(t1EffRoom - 0.5, t2Col + coolRet)
                    : System.Math.Max(tRoomTarget + 0.2, t1EffRoom - System.Math.Max(1.0, (t1Col - t2Col) * 0.4));

                transitSupplyCooling[targetId] = coolSup;
                transitLossPerLoop[targetId] = targetLossSum[targetId] / cnt;
                supplyTempInRoom[targetId] = t1EffRoom;
                returnTempInRoom[targetId] = t2EffRoom;
            }
        }

        // 3. Финальная сборка результатов по всем отапливаемым помещениям и проходным неотапливаемым помещениям.
        var list = new List<FhRoomThermalResult>(rooms.Count);
        var map = new Dictionary<string, FhRoomThermalResult>(rooms.Count, StringComparer.Ordinal);
        var ru = CultureInfo.InvariantCulture;

        for (var i = 0; i < rooms.Count; i++)
        {
            var id = rooms[i].RoomId;
            var fullArea = roomAreaMap[id];
            var rs = roomSettingsMap[id];
            var trArea = transitAreaM2[id];
            var ownArea = effectiveAreaM2[id];
            var gainUpW = transitGainUp.TryGetValue(id, out var gUp) ? gUp : 0.0;
            var trPipeM = transitLenInRoomM.TryGetValue(id, out var tLen) ? tLen : 0.0;
            var coolSup = transitSupplyCooling.TryGetValue(id, out var cSup) ? cSup : 0.0;
            var effSupC = supplyTempInRoom[id];
            var extTrLossW = transitLossPerLoop.TryGetValue(id, out var eLoss) ? eLoss : 0.0;

            // Оценка температуры поверхности пола непосредственно над зоной транзитов (согласована с модельным bEff).
            var bEffRoom = roomTransitBEffMap.TryGetValue(id, out var savedB) ? savedB : 0.10;
            var trZoneEffectiveArea = trPipeM > 0.05 ? trPipeM * bEffRoom : trArea;
            var trFloorTempC = trZoneEffectiveArea > 0.05 && gainUpW > 0.5
                ? rs.IndoorTempC + (gainUpW / trZoneEffectiveArea) / AlphaUpDefault
                : 0.0;

            if (!rs.IsHeated)
            {
                if (gainUpW < 0.5 && trPipeM < 0.1) continue;

                var overTr = trFloorTempC > rs.MaxSurfaceTempC + 0.5;
                var note = overTr
                    ? "Над пучком транзитов расчётная температура пола " + trFloorTempC.ToString("F1", ru) +
                      " °C > " + rs.MaxSurfaceTempC.ToString("F1", ru) +
                      " °C — рекомендуется теплоизоляция транзитов (Энергофлекс 6–9 мм) или 2-слойная разводка."
                    : null;

                var passRes = new FhRoomThermalResult
                {
                    RoomId = id,
                    IsHeated = false,
                    AreaM2 = System.Math.Round(fullArea, 2),
                    TransitAreaM2 = System.Math.Round(trArea, 2),
                    EffectiveHeatedAreaM2 = 0.0,
                    TransitHeatGainUpWatts = System.Math.Round(gainUpW, 1),
                    TransitPipeLengthInRoomM = System.Math.Round(trPipeM, 1),
                    TransitFloorMaxTempC = System.Math.Round(trFloorTempC, 1),
                    TotalActualUpwardWatts = System.Math.Round(gainUpW, 1),
                    ActualUpwardWPerM2 = System.Math.Round(gainUpW / fullArea, 1),
                    ActualUpwardWatts = System.Math.Round(gainUpW, 1),
                    CoversHeatLoss = true,
                    ExceedsMaxSurfaceTemp = overTr,
                    TransitOverheatWarning = overTr,
                    Note = note
                };
                list.Add(passRes);
                map[id] = passRes;
                continue;
            }

            var calc = baseThermal[id];
            var fullReqW = roomFullReqWattsMap.TryGetValue(id, out var fq) ? fq : calc.RequiredHeatWatts;
            var ownUpW = calc.ActualUpwardWPerM2 * ownArea;
            var totalUpW = ownUpW + gainUpW;
            var covers = totalUpW + 0.5 >= fullReqW;
            var overheatSurf = trFloorTempC > rs.MaxSurfaceTempC + 0.5;
            var overheatRoom = fullReqW > 50.0 && gainUpW > fullReqW * 1.15;
            var trWarn = overheatSurf || overheatRoom;

            var notes = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(calc.Note)) notes.Add(calc.Note!);
            if (overheatSurf)
            {
                notes.Add("Над пучком транзитов расчётная температура пола " + trFloorTempC.ToString("F1", ru) +
                          " °C > " + rs.MaxSurfaceTempC.ToString("F1", ru) +
                          " °C — рекомендуется усилить изоляцию транзитов (Энергофлекс 6–9 мм) или перейти на 2 слоя.");
            }
            if (overheatRoom)
            {
                notes.Add("Проходящие транзиты отдают +" + gainUpW.ToString("F0", ru) +
                          " Вт (выше теплопотерь комнаты " + fullReqW.ToString("F0", ru) + " Вт).");
            }

            var enriched = calc with
            {
                IsHeated = true,
                AreaM2 = System.Math.Round(fullArea, 2),
                RequiredHeatWatts = System.Math.Round(fullReqW, 1),
                RequiredSpecificWPerM2 = System.Math.Round(fullReqW / fullArea, 1),
                ActualUpwardWatts = System.Math.Round(ownUpW, 1),
                DownwardLossWatts = System.Math.Round(calc.DownwardLossWPerM2 * ownArea, 1),
                CoversHeatLoss = covers,
                ExceedsMaxSurfaceTemp = calc.ExceedsMaxSurfaceTemp || overheatSurf,
                TransitAreaM2 = System.Math.Round(trArea, 2),
                EffectiveHeatedAreaM2 = System.Math.Round(ownArea, 2),
                TransitHeatGainUpWatts = System.Math.Round(gainUpW, 1),
                TransitPipeLengthInRoomM = System.Math.Round(trPipeM, 1),
                TransitFloorMaxTempC = System.Math.Round(trFloorTempC, 1),
                TransitSupplyCoolingC = System.Math.Round(coolSup, 2),
                EffectiveSupplyTempC = System.Math.Round(effSupC, 1),
                TotalActualUpwardWatts = System.Math.Round(totalUpW, 1),
                OwnLoopsDesignHeatWatts = System.Math.Round(ownDesignWattsMap[id], 1),
                ExternalTransitLossPerLoopWatts = System.Math.Round(extTrLossW, 1),
                TransitOverheatWarning = trWarn,
                Note = notes.Count > 0 ? string.Join(" ", notes) : null
            };
            list.Add(enriched);
            map[id] = enriched;
        }

        return (list, map);
    }

    /// <summary>Вычисляет площадь замкнутого полигона в мм по формуле Гаусса и возвращает результат в м².</summary>
    public static double ComputePolygonAreaM2(IReadOnlyList<FhPoint> points)
    {
        if (points is null || points.Count < 3) return 0.0;
        var sum = 0.0;
        for (var i = 0; i < points.Count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return System.Math.Abs(sum) * 0.5 / 1_000_000.0;
    }

    /// <summary>Суммирует геометрическую длину всех примитивов участка трассы в мм.</summary>
    private static double SumPrimitivesLengthMm(IReadOnlyList<FhPathPrimitive>? prims)
    {
        if (prims is null || prims.Count == 0) return 0.0;
        var total = 0.0;
        for (var i = 0; i < prims.Count; i++) total += prims[i].LengthMm;
        return total;
    }

    /// <summary>Суммирует площади валидных (≥ 150×150 мм) пользовательских зон без тёплого пола в помещении, м².</summary>
    internal static double SumManualExclusionsAreaM2(IReadOnlyList<FhManualExclusionZone>? exclusions)
    {
        if (exclusions is null || exclusions.Count == 0) return 0.0;
        var sum = 0.0;
        for (var i = 0; i < exclusions.Count; i++)
        {
            var ex = exclusions[i];
            if (ex is null || ex.WidthMm < 150.0 || ex.HeightMm < 150.0) continue;
            sum += ex.AreaM2;
        }
        return sum;
    }
}
