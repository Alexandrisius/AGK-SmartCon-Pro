using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Движок автоматического подбора экономичного шага укладки трубы (<c>250 → 200 → 150 → 100 мм</c>)
/// по теплотехническому балансу помещения (Valtec 6.3 / СП 60.13330.2020) с учётом покрытия,
/// температуры воздуха, вычета зоны транзитов и остывания теплоносителя.
/// </summary>
public static class FloorHeatingAutoPitchEngine
{
    /// <summary>Стандартный ряд шагов укладки от самого экономичного (крупного) к самому частому, мм.</summary>
    public static readonly double[] CandidatePitchesMm = { 250.0, 200.0, 150.0, 100.0 };

    /// <summary>
    /// Выполняет предварительный подбор шага трубы для всех отапливаемых помещений с <see cref="FhRoomDesignSettings.AutoPitch"/>
    /// до запуска маршрутизатора ядра (по расчётной температуре коллектора, покрытию и удельным потерям).
    /// </summary>
    public static Dictionary<string, double> SelectInitialPitches(
        FhProjectSettings settings,
        IReadOnlyList<(string RoomId, double AreaM2)> rooms)
    {
        var result = new Dictionary<string, double>(rooms.Count, StringComparer.Ordinal);
        var colMap = BuildCollectorMap(settings);

        for (var i = 0; i < rooms.Count; i++)
        {
            var (roomId, areaM2) = rooms[i];
            var rs = settings.Rooms.TryGetValue(roomId, out var found) ? found : new FhRoomDesignSettings();
            if (!rs.IsHeated || !rs.AutoPitch)
            {
                result[roomId] = rs.PitchMm;
                continue;
            }

            var col = ResolveCollector(settings, colMap, rs.CollectorId);
            var t1 = col?.SupplyTempC ?? 42.0;
            var t2 = col?.ReturnTempC ?? 35.0;
            // Вычитаем ручные зоны без ТП из эффективной площади уже на 1-м проходе, сохраняя полную тепловую нагрузку комнаты.
            var fullArea = System.Math.Max(0.25, areaM2);
            var exclArea = FloorHeatingTransitThermalEngine.SumManualExclusionsAreaM2(rs.ManualExclusions);
            var ownArea = System.Math.Max(fullArea * 0.10, fullArea - exclArea);
            var roomForAuto = exclArea > 0.01 && rs.HeatLossMode == FhHeatLossMode.SpecificWPerM2
                ? rs with { HeatLossMode = FhHeatLossMode.TotalWatts, HeatLossValue = System.Math.Max(0.0, rs.HeatLossValue) * fullArea }
                : rs;
            result[roomId] = ChooseBestPitchForRoom(roomId, ownArea, roomForAuto, settings, t1, t2, maxPitchMm: 250.0);
        }

        return result;
    }

    /// <summary>
    /// Уточняет автоматически подобранный шаг трубы после 1-го прохода ядра, когда стали известны
    /// фактические вырезы транзитов (<c>A_собств</c>), теплоотдача транзитов (<c>Q_тр</c>) и остывание подачи (<c>Δt_под</c>).
    /// Сужает шаг только для тех <c>AutoPitch</c>-помещений, которым не хватило мощности после учёта транзитов.
    /// </summary>
    public static (Dictionary<string, double> Pitches, bool Changed) RefinePitchesAfterLayout(
        FhProjectSettings settings,
        IReadOnlyList<(string RoomId, double AreaM2)> rooms,
        IReadOnlyDictionary<string, FhRoomThermalResult> thermalByRoom,
        IReadOnlyDictionary<string, double> currentPitches,
        FhFloorLayoutResult? layout = null)
    {
        var updated = new Dictionary<string, double>(currentPitches.Count, StringComparer.Ordinal);
        foreach (var kv in currentPitches)
            updated[kv.Key] = kv.Value;
        var changed = false;
        var colMap = BuildCollectorMap(settings);
        var layoutColByRoom = new Dictionary<string, string>(StringComparer.Ordinal);
        if (layout?.Rooms is not null)
        {
            for (var i = 0; i < layout.Rooms.Count; i++)
            {
                var lrm = layout.Rooms[i];
                if (!string.IsNullOrWhiteSpace(lrm.CollectorId))
                    layoutColByRoom[lrm.RoomId] = lrm.CollectorId!;
            }
        }

        for (var i = 0; i < rooms.Count; i++)
        {
            var (roomId, fullAreaM2) = rooms[i];
            if (!settings.Rooms.TryGetValue(roomId, out var rs) || !rs.IsHeated || !rs.AutoPitch)
                continue;
            if (!thermalByRoom.TryGetValue(roomId, out var tr) || !tr.IsHeated)
                continue;
            if (tr.CoversHeatLoss)
                continue;

            var curPitch = currentPitches.TryGetValue(roomId, out var cp) ? cp : rs.PitchMm;
            // Если уже дошли до минимального шага 100 мм — дальше сужать некуда.
            if (curPitch <= 100.0 + 0.1)
                continue;

            var ownArea = tr.EffectiveHeatedAreaM2 > 0.1 ? tr.EffectiveHeatedAreaM2 : System.Math.Max(0.25, fullAreaM2);
            var residualReqW = System.Math.Max(0.0, tr.RequiredHeatWatts - tr.TransitHeatGainUpWatts);
            var assignedColId = rs.CollectorId ?? (layoutColByRoom.TryGetValue(roomId, out var lc) ? lc : null);
            var col = ResolveCollector(settings, colMap, assignedColId);
            var t1Col = col?.SupplyTempC ?? 42.0;
            var t2Col = col?.ReturnTempC ?? 35.0;
            // Учитываем остывание подачи в транзите на любых температурах (включая 0 °C и ниже для гликолевых контуров).
            var t1Eff = tr.TransitSupplyCoolingC > 1e-6 ? t1Col - tr.TransitSupplyCoolingC : t1Col;
            var t2Eff = System.Math.Min(t1Eff - 1.0, t2Col);

            var roomForResidual = rs with
            {
                HeatLossMode = FhHeatLossMode.TotalWatts,
                HeatLossValue = residualReqW
            };

            var better = ChooseBestPitchForRoom(roomId, ownArea, roomForResidual, settings, t1Eff, t2Eff, maxPitchMm: curPitch - 1.0);
            if (better < curPitch - 0.5)
            {
                updated[roomId] = better;
                changed = true;
            }
        }

        return (updated, changed);
    }

    /// <summary>
    /// Перебирает кандидаты шага (<c>250 → 200 → 150 → 100 мм</c>, не крупнее <paramref name="maxPitchMm"/>)
    /// и выбирает самый крупный (экономичный), обеспечивающий покрытие теплопотерь без перегрева пола.
    /// </summary>
    private static double ChooseBestPitchForRoom(
        string roomId,
        double areaM2,
        FhRoomDesignSettings room,
        FhProjectSettings settings,
        double supplyTempC,
        double returnTempC,
        double maxPitchMm)
    {
        double? firstCoveringWithOverheat = null;
        var smallestEvaluated = 100.0;

        for (var i = 0; i < CandidatePitchesMm.Length; i++)
        {
            var pitch = CandidatePitchesMm[i];
            if (pitch > maxPitchMm + 0.1) continue;
            smallestEvaluated = pitch;

            var trial = room with { PitchMm = pitch };
            var res = FloorHeatingThermalEngine.CalculateRoom(
                roomId, areaM2, trial, settings.Pie, settings, supplyTempC, returnTempC);

            if (res.CoversHeatLoss && !res.ExceedsMaxSurfaceTemp)
                return pitch;

            if (res.CoversHeatLoss && !firstCoveringWithOverheat.HasValue)
                firstCoveringWithOverheat = pitch;
        }

        // Если все шаги дают перегрев (например, завышена t₁ коллектора), берём самый крупный из покрывающих,
        // чтобы не усиливать перегрев лишним загущением трубы; если тепла не хватает — берём минимальный шаг 100 мм.
        return firstCoveringWithOverheat ?? smallestEvaluated;
    }

    /// <summary>Собирает словарь коллекторов по идентификатору без учёта регистра.</summary>
    private static Dictionary<string, FhCollectorSettings> BuildCollectorMap(FhProjectSettings settings)
    {
        var map = new Dictionary<string, FhCollectorSettings>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < settings.Collectors.Count; i++)
        {
            var c = settings.Collectors[i];
            if (!string.IsNullOrWhiteSpace(c.CollectorId) && !map.ContainsKey(c.CollectorId))
                map[c.CollectorId] = c;
        }
        return map;
    }

    /// <summary>Возвращает назначенный коллектор комнаты или основной коллектор этажа.</summary>
    private static FhCollectorSettings? ResolveCollector(
        FhProjectSettings settings,
        IReadOnlyDictionary<string, FhCollectorSettings> colMap,
        string? collectorId)
    {
        if (!string.IsNullOrWhiteSpace(collectorId) && colMap.TryGetValue(collectorId!, out var found))
            return found;
        return settings.Collectors.FirstOrDefault();
    }
}
