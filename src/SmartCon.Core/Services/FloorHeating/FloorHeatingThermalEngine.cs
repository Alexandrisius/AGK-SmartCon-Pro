using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Движок теплотехнического расчёта водяного тёплого пола по методике Valtec:
/// аналитический послойный метод (гл. 6.3) и метод коэффициентов (гл. 6.2 / EN 1264-2 Type A),
/// а также оценка требуемой доли краевой зоны (гл. 6.4).
/// </summary>
public static class FloorHeatingThermalEngine
{
    private const double AlphaUpDefault = 10.8;   // Вт/(м²·°C), Valtec 6.2 / EN 1264-2
    private const double AlphaDownSmooth = 8.7;   // Вт/(м²·°C), гладкие перекрытия (6.3.3)
    private const double AlphaPipeInner = 400.0;  // Вт/(м²·°C), внутренняя стенка трубы (6.3.5)
    private const double GroundBaseResistance = 2.1; // м²·°C/Вт, формула (6.3.4)

    // Сетки таблиц Valtec 6.2.2 (C) и 6.2.3 (C_D).
    private static readonly double[] TablePitchCm = { 5, 10, 15, 20, 25, 30, 35 };
    private static readonly double[] TableRCov = { 0.00, 0.05, 0.10, 0.15 };

    private static readonly double[,] TableC =
    {
        { 1.069, 1.056, 1.043, 1.037 },
        { 1.063, 1.050, 1.039, 1.034 },
        { 1.057, 1.046, 1.035, 1.031 },
        { 1.051, 1.041, 1.032, 1.028 },
        { 1.045, 1.035, 1.028, 1.025 },
        { 1.040, 1.031, 1.024, 1.021 },
        { 1.034, 1.026, 1.020, 1.018 }
    };

    private static readonly double[,] TableCD =
    {
        { 1.013, 1.013, 1.012, 1.011 },
        { 1.029, 1.025, 1.022, 1.018 },
        { 1.040, 1.034, 1.029, 1.024 },
        { 1.046, 1.040, 1.035, 1.030 },
        { 1.051, 1.046, 1.041, 1.036 },
        { 1.053, 1.049, 1.044, 1.039 },
        { 1.055, 1.050, 1.045, 1.041 }
    };

    /// <summary>
    /// Выполняет теплотехнический расчёт одного помещения (как прямую задачу по Q_тр, так и
    /// обратную по средней температуре теплоносителя коллектора <paramref name="supplyTempC"/>/<paramref name="returnTempC"/>).
    /// </summary>
    public static FhRoomThermalResult CalculateRoom(
        string roomId,
        double areaM2,
        FhRoomDesignSettings room,
        FhFloorPieSettings pie,
        FhProjectSettings project,
        double supplyTempC,
        double returnTempC)
    {
        var safeArea = System.Math.Max(0.01, areaM2);
        var reqWatts = room.HeatLossMode == FhHeatLossMode.TotalWatts
            ? System.Math.Max(0.0, room.HeatLossValue)
            : System.Math.Max(0.0, room.HeatLossValue) * safeArea;
        var qReq = reqWatts / safeArea;

        var covPreset = FhFloorCoveringCatalog.GetOrDefault(room.CoveringPresetId);
        var rCovering = System.Math.Max(0.0, room.CustomCoveringResistance ?? covPreset.ThermalResistance);
        var pitchM = Clamp(room.PitchMm / 1000.0, 0.05, 0.40);
        var dOuterM = Clamp(project.PipeOuterDiameterMm / 1000.0, 0.008, 0.032);
        var wallM = Clamp(project.PipeWallThicknessMm / 1000.0, 0.0005, dOuterM * 0.4);
        var dInnerM = System.Math.Max(0.004, dOuterM - 2.0 * wallM);
        var lambdaPipe = System.Math.Max(0.05, project.PipeLambda);
        var lambdaScreed = System.Math.Max(0.1, pie.ScreedLambda);
        var screedAboveM = System.Math.Max(0.01, pie.ScreedAbovePipeMm / 1000.0);

        var tIndoor = room.IndoorTempC;
        var tBelow = ResolveBelowTempC(pie);
        var tFluidAvg = ComputeLogMeanTempDiff(supplyTempC, returnTempC, tIndoor) + tIndoor;

        // Термическое сопротивление дополнительных слоёв над стяжкой + чистовое покрытие.
        var rExtraAbove = SumLayerResistance(pie.ExtraLayersAbove);
        var rAboveLayers = screedAboveM / lambdaScreed + rExtraAbove + rCovering;
        var rDown = ComputeDownwardResistance(pie);
        var rPipe = ComputePipeWallResistance(dInnerM, dOuterM, lambdaPipe);

        double qUpActual;
        double qDownActual;
        double tPipeWall;
        double tFluidRequired;
        double alphaUpUsed;
        var noteList = new List<string>(2);

        if (project.ThermalMethod == FhThermalMethod.ValtecCoefficients)
        {
            var kH = ComputeValtecCoefficientKH(
                pitchM, screedAboveM, lambdaScreed, rExtraAbove + rCovering, dOuterM, wallM, lambdaPipe, noteList);
            var dtLogActual = ComputeLogMeanTempDiff(supplyTempC, returnTempC, tIndoor);
            qUpActual = System.Math.Max(0.0, kH * dtLogActual);
            alphaUpUsed = AlphaUpDefault;
            var rUpTotal = rAboveLayers + 1.0 / alphaUpUsed;
            tPipeWall = tIndoor + qUpActual * rUpTotal;
            qDownActual = System.Math.Max(0.0, (tPipeWall - tBelow) / rDown);
            tFluidRequired = kH > 1e-6 ? tIndoor + qReq / kH : tIndoor;
        }
        else
        {
            // Аналитический метод Valtec 6.3 (исправленная формула 6.3.16 с учётом t_0 и итерацией α⁺).
            alphaUpUsed = AlphaUpDefault;
            var rUpTotal = rAboveLayers + 1.0 / alphaUpUsed;
            qUpActual = 0.0;
            tPipeWall = tIndoor;
            for (var iter = 0; iter < 6; iter++)
            {
                rUpTotal = rAboveLayers + 1.0 / alphaUpUsed;
                // q = [R⁻(t₀ − t⁺) + R⁺(t₀ − t⁻)] / [R⁺·R⁻ + b·R_тр·(R⁺ + R⁻)]
                var num = rDown * (tFluidAvg - tIndoor) + rUpTotal * (tFluidAvg - tBelow);
                var den = rUpTotal * rDown + pitchM * rPipe * (rUpTotal + rDown);
                var qTotal = den > 1e-12 ? num / den : 0.0;
                tPipeWall = tFluidAvg - qTotal * pitchM * rPipe;
                qUpActual = System.Math.Max(0.0, (tPipeWall - tIndoor) / rUpTotal);
                alphaUpUsed = qUpActual > 1.0 ? Clamp(7.325 * System.Math.Pow(qUpActual, 0.09), 6.0, 14.0) : AlphaUpDefault;
            }
            qDownActual = System.Math.Max(0.0, (tPipeWall - tBelow) / rDown);

            // Прямая задача (Valtec 6.3.6–6.3.9): какая средняя t₀ нужна для q⁺_тр.
            var alphaReq = qReq > 1.0 ? Clamp(7.325 * System.Math.Pow(qReq, 0.09), 6.0, 14.0) : AlphaUpDefault;
            var rUpReq = rAboveLayers + 1.0 / alphaReq;
            var tPipeReq = tIndoor + qReq * rUpReq;
            var qDownReq = (tPipeReq - tBelow) / rDown;
            tFluidRequired = tPipeReq + (qReq + qDownReq) * pitchM * rPipe;
        }

        // Распределение температуры на поверхности пола (Valtec 6.3.10–6.3.13):
        // геометрический угол β увеличивает только термическое сопротивление СЛОЁВ НАД трубой (без 1/α⁺).
        var rUpFinal = rAboveLayers + 1.0 / alphaUpUsed;
        var tFloorAvg = tIndoor + qUpActual / alphaUpUsed;
        var sumExtraAboveM = SumThicknessMeters(pie.ExtraLayersAbove);
        var tanBeta = (2.0 * screedAboveM + dOuterM + 2.0 * sumExtraAboveM) / pitchM;
        var sinBeta = tanBeta / System.Math.Sqrt(1.0 + tanBeta * tanBeta);
        var rLayersMax = rAboveLayers / System.Math.Max(0.35, sinBeta);
        var rTotalMax = rLayersMax + 1.0 / alphaUpUsed;
        // Температура поверхности в точке над трубой (t_п.max) и в середине между трубами (t_п.min):
        var tFloorMin = tIndoor + System.Math.Max(0.0, (tPipeWall - tIndoor) / (rTotalMax * alphaUpUsed));
        if (tFloorMin > tFloorAvg) tFloorMin = tFloorAvg;
        var tFloorMax = tFloorAvg + (tFloorAvg - tFloorMin);
        if (tFloorMax > tPipeWall) tFloorMax = tPipeWall;

        // Проверка краевой зоны по Valtec 6.4 (если пол не покрывает Q_тр при допустимой t_п.max).
        var qMainLimit = AlphaUpDefault * System.Math.Max(0.0, room.MaxSurfaceTempC - tIndoor);
        if (qReq > qMainLimit + 0.5 && qMainLimit > 0.0)
        {
            var qEdgeLimit = AlphaUpDefault * System.Math.Max(0.0, (room.MaxSurfaceTempC + 5.0) - tIndoor);
            if (qEdgeLimit > qMainLimit)
            {
                var edgePct = Clamp((1.0 - (qEdgeLimit - qReq) / (qEdgeLimit - qMainLimit)) * 100.0, 0.0, 100.0);
                // При уже минимальном шаге (≤ 100 мм) не советуем «уменьшение шага», предлагаем повышение подачи или доп. прибор.
                var tail = room.PitchMm <= 100.5
                    ? ", повышение температуры подачи или дополнительный прибор (полотенцесушитель/радиатор)."
                    : " или уменьшение шага.";
                noteList.Add("Для покрытия теплопотерь нужна краевая зона (~" +
                    edgePct.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + "% площади)" + tail);
            }
        }

        const double maxAxisTempC = 35.0; // СП 60.13330.2020 п. 14.18: по оси трубы в жилых зданиях ≤ 35 °C
        var coversHeat = qUpActual + 0.5 >= qReq;
        var exceedsAvgTemp = tFloorAvg > room.MaxSurfaceTempC + 0.05;
        var exceedsAxisTemp = tFloorMax > maxAxisTempC + 0.05;
        var exceedsTemp = exceedsAvgTemp || exceedsAxisTemp;
        if (exceedsAvgTemp)
            noteList.Add("Средняя температура пола превышает предел " + room.MaxSurfaceTempC.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " °C.");
        if (exceedsAxisTemp)
            noteList.Add("Температура поверхности по оси трубы (" + tFloorMax.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " °C) превышает предел 35.0 °C (СП 60.13330.2020, п. 14.18).");

        return new FhRoomThermalResult
        {
            RoomId = roomId,
            AreaM2 = System.Math.Round(safeArea, 2),
            RequiredHeatWatts = System.Math.Round(reqWatts, 1),
            RequiredSpecificWPerM2 = System.Math.Round(qReq, 1),
            ActualUpwardWPerM2 = System.Math.Round(qUpActual, 1),
            DownwardLossWPerM2 = System.Math.Round(qDownActual, 1),
            ActualUpwardWatts = System.Math.Round(qUpActual * safeArea, 1),
            DownwardLossWatts = System.Math.Round(qDownActual * safeArea, 1),
            RequiredFluidAvgTempC = System.Math.Round(tFluidRequired, 1),
            CollectorFluidAvgTempC = System.Math.Round(tFluidAvg, 1),
            PipeWallTempC = System.Math.Round(tPipeWall, 1),
            FloorMaxTempC = System.Math.Round(tFloorMax, 1),
            FloorAvgTempC = System.Math.Round(tFloorAvg, 1),
            FloorMinTempC = System.Math.Round(tFloorMin, 1),
            ResistanceUp = System.Math.Round(rUpFinal, 4),
            ResistanceDown = System.Math.Round(rDown, 4),
            CoversHeatLoss = coversHeat,
            ExceedsMaxSurfaceTemp = exceedsTemp,
            ExceedsPipeAxisTemp = exceedsAxisTemp,
            SelectedPitchMm = room.PitchMm,
            Note = noteList.Count > 0 ? string.Join(" ", noteList) : null
        };
    }

    /// <summary>
    /// Выполняет раздельный теплотехнический расчёт помещения по EN 1264-3 при наличии рантовой (краевой) зоны:
    /// <c>Q = q(p_edge) · A_R + q(p_main) · A_A</c>, с допуском средней температуры поверхности до <c>35 °C</c>
    /// в рантовой зоне и <c>room.MaxSurfaceTempC</c> в зоне пребывания людей.
    /// При отсутствии рантовой зоны (<paramref name="perimeterAreaM2"/> &lt;= 1e-4) побитово совпадает с <see cref="CalculateRoom"/>.
    /// </summary>
    public static FhRoomThermalResult CalculateRoomWithPerimeterZone(
        string roomId,
        double areaM2,
        FhRoomDesignSettings room,
        FhFloorPieSettings pie,
        FhProjectSettings project,
        double supplyTempC,
        double returnTempC,
        double perimeterAreaM2,
        double perimeterPitchMm)
    {
        var safeArea = System.Math.Max(0.01, areaM2);
        var perimArea = Clamp(perimeterAreaM2, 0.0, safeArea);
        if (perimArea <= 1e-4 || perimeterPitchMm < 50.0)
            return CalculateRoom(roomId, areaM2, room, pie, project, supplyTempC, returnTempC);

        var coreArea = System.Math.Max(0.0, safeArea - perimArea);
        var reqTotalW = room.HeatLossMode == FhHeatLossMode.TotalWatts
            ? System.Math.Max(0.0, room.HeatLossValue)
            : System.Math.Max(0.0, room.HeatLossValue) * safeArea;
        var qReq = reqTotalW / safeArea;

        // Основная зона (предел температуры — заданный для помещения, обычно 29 °C).
        var coreRes = CalculateRoom(
            roomId,
            System.Math.Max(0.01, coreArea > 1e-4 ? coreArea : safeArea),
            room with { HeatLossMode = FhHeatLossMode.SpecificWPerM2, HeatLossValue = qReq },
            pie, project, supplyTempC, returnTempC);

        // Рантовая зона (EN 1264-3: допустимая средняя температура поверхности до 35 °C).
        var perimRoom = room with
        {
            PitchMm = perimeterPitchMm,
            MaxSurfaceTempC = System.Math.Max(room.MaxSurfaceTempC, 35.0),
            HeatLossMode = FhHeatLossMode.SpecificWPerM2,
            HeatLossValue = qReq
        };
        var perimRes = CalculateRoom(roomId, perimArea, perimRoom, pie, project, supplyTempC, returnTempC);

        var totalUpW = perimRes.ActualUpwardWPerM2 * perimArea + coreRes.ActualUpwardWPerM2 * coreArea;
        var totalDownW = perimRes.DownwardLossWPerM2 * perimArea + coreRes.DownwardLossWPerM2 * coreArea;
        var avgUpWPerM2 = totalUpW / safeArea;
        var avgDownWPerM2 = totalDownW / safeArea;
        var weightedAvgTemp = (perimRes.FloorAvgTempC * perimArea + coreRes.FloorAvgTempC * coreArea) / safeArea;
        var weightedReqFluidTemp = (perimRes.RequiredFluidAvgTempC * perimArea + coreRes.RequiredFluidAvgTempC * coreArea) / safeArea;
        var combinedMaxTemp = coreArea > 1e-4 ? System.Math.Max(perimRes.FloorMaxTempC, coreRes.FloorMaxTempC) : perimRes.FloorMaxTempC;
        var combinedMinTemp = coreArea > 1e-4 ? coreRes.FloorMinTempC : perimRes.FloorMinTempC;

        const double maxEdgeTempC = 35.0;
        var coversHeat = totalUpW + 0.5 >= reqTotalW;
        var coreExceedsAvg = coreArea > 1e-4 && coreRes.FloorAvgTempC > room.MaxSurfaceTempC + 0.05;
        var perimExceedsAvg = perimRes.FloorAvgTempC > maxEdgeTempC + 0.05;
        var exceedsAxis = combinedMaxTemp > 35.0 + 0.05;
        var exceedsTemp = coreExceedsAvg || perimExceedsAvg || exceedsAxis;

        var notes = new List<string>(2);
        if (coreExceedsAvg)
            notes.Add("В основной зоне средняя температура пола превышает предел " + room.MaxSurfaceTempC.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " °C.");
        if (perimExceedsAvg)
            notes.Add("В рантовой зоне средняя температура пола (" + perimRes.FloorAvgTempC.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " °C) превышает предел 35.0 °C (EN 1264-3).");
        if (exceedsAxis)
            notes.Add("Температура поверхности по оси трубы (" + combinedMaxTemp.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " °C) превышает предел 35.0 °C.");

        var baseResult = coreArea > 1e-4 ? coreRes : perimRes;
        return baseResult with
        {
            AreaM2 = System.Math.Round(safeArea, 2),
            RequiredHeatWatts = System.Math.Round(reqTotalW, 1),
            RequiredSpecificWPerM2 = System.Math.Round(qReq, 1),
            ActualUpwardWPerM2 = System.Math.Round(avgUpWPerM2, 1),
            DownwardLossWPerM2 = System.Math.Round(avgDownWPerM2, 1),
            ActualUpwardWatts = System.Math.Round(totalUpW, 1),
            DownwardLossWatts = System.Math.Round(totalDownW, 1),
            RequiredFluidAvgTempC = System.Math.Round(weightedReqFluidTemp, 1),
            FloorAvgTempC = System.Math.Round(weightedAvgTemp, 1),
            FloorMaxTempC = System.Math.Round(combinedMaxTemp, 1),
            FloorMinTempC = System.Math.Round(combinedMinTemp, 1),
            CoversHeatLoss = coversHeat,
            ExceedsMaxSurfaceTemp = exceedsTemp,
            ExceedsPipeAxisTemp = exceedsAxis,
            PerimeterZoneAreaM2 = System.Math.Round(perimArea, 2),
            CoreZoneAreaM2 = System.Math.Round(coreArea, 2),
            PerimeterZonePitchMm = perimeterPitchMm,
            PerimeterZoneFloorAvgTempC = System.Math.Round(perimRes.FloorAvgTempC, 1),
            PerimeterZoneUpwardWPerM2 = System.Math.Round(perimRes.ActualUpwardWPerM2, 1),
            Note = notes.Count > 0 ? string.Join(" ", notes) : null
        };
    }

    /// <summary>
    /// Логарифмическая разность температур теплоносителя и воздуха (Valtec 6.2.2) с защитой от малых ΔT.
    /// </summary>
    public static double ComputeLogMeanTempDiff(double tSupply, double tReturn, double tIndoor)
    {
        var d1 = tSupply - tIndoor;
        var d2 = tReturn - tIndoor;
        if (d1 <= 0.05 || d2 <= 0.05) return System.Math.Max(0.0, 0.5 * (d1 + d2));
        if (System.Math.Abs(d1 - d2) < 0.05) return 0.5 * (d1 + d2);
        return (d1 - d2) / System.Math.Log(d1 / d2);
    }

    /// <summary>Приведённое термическое сопротивление стенки трубы R_тр, м²·°C/Вт (Valtec 6.3.5).</summary>
    public static double ComputePipeWallResistance(double dInnerM, double dOuterM, double lambdaPipe)
    {
        var convective = 1.0 / (System.Math.PI * AlphaPipeInner * dInnerM);
        var conductive = System.Math.Log(dOuterM / dInnerM) / (2.0 * System.Math.PI * lambdaPipe);
        return convective + conductive;
    }

    /// <summary>Приведённое термическое сопротивление слоёв под трубой R⁻ (Valtec 6.3.3 и 6.3.4).</summary>
    public static double ComputeDownwardResistance(FhFloorPieSettings pie)
    {
        if (pie.IsOnGround)
        {
            var insul = 0.0;
            for (var i = 0; i < pie.LayersBelow.Count; i++)
            {
                var l = pie.LayersBelow[i];
                if (l.ThicknessMm > 0 && l.Lambda > 1e-4 && l.Lambda < 1.2)
                    insul += (l.ThicknessMm / 1000.0) / l.Lambda;
            }
            return GroundBaseResistance + insul;
        }
        return SumLayerResistance(pie.LayersBelow) + 1.0 / AlphaDownSmooth;
    }

    private static double ComputeValtecCoefficientKH(
        double pitchM,
        double screedAboveM,
        double lambdaScreed,
        double rCovering,
        double dOuterM,
        double wallM,
        double lambdaPipe,
        List<string> notes)
    {
        var pitchCm = pitchM * 100.0;
        if (pitchCm > 37.5 || screedAboveM > 0.065 || rCovering > 0.155 || dOuterM > 0.022)
            notes.Add("Параметры выходят за область таблиц Valtec 6.2 (применена экстраполяция).");

        // (6.2.4) K_пл
        var kPl = 0.1376 / (0.0926 + 0.045 / lambdaScreed + rCovering);
        // (6.2.5) K_b
        var kB = System.Math.Pow(System.Math.Max(0.5, 1.23 - 0.4 * System.Math.Pow(rCovering, 0.75)), pitchM / 0.075);
        // (6.2.6) K_c
        var cVal = BilinearSample(TableC, TablePitchCm, TableRCov, pitchCm, rCovering);
        var kC = System.Math.Pow(cVal, 4.5 - 100.0 * screedAboveM);
        // (6.2.7) K_D
        var cdVal = BilinearSample(TableCD, TablePitchCm, TableRCov, pitchCm, rCovering);
        var kD = System.Math.Pow(cdVal, 250.0 * dOuterM - 5.0);
        // (6.2.3) K_тр
        var dInnerM = System.Math.Max(0.004, dOuterM - 2.0 * wallM);
        var wallTerm = System.Math.Log(dOuterM / dInnerM) / (2.0 * lambdaPipe) - 0.41;
        var kTr = 6.7 / (1.0 + 2.347 * kPl * kB * kC * kD * pitchM * wallTerm);
        return System.Math.Max(0.1, kTr * kPl * kB * kC * kD);
    }

    private static double ResolveBelowTempC(FhFloorPieSettings pie)
    {
        if (!pie.IsOnGround) return pie.BelowTempC;
        return pie.GroundZone switch
        {
            2 => -7.0,
            3 => 5.0,
            4 => 14.0,
            _ => pie.BelowTempC
        };
    }

    private static double SumLayerResistance(IReadOnlyList<FhFloorLayer> layers)
    {
        var sum = 0.0;
        for (var i = 0; i < layers.Count; i++)
        {
            var l = layers[i];
            if (l.ThicknessMm > 0 && l.Lambda > 1e-4)
                sum += (l.ThicknessMm / 1000.0) / l.Lambda;
        }
        return sum;
    }

    private static double SumThicknessMeters(IReadOnlyList<FhFloorLayer> layers)
    {
        var sum = 0.0;
        for (var i = 0; i < layers.Count; i++)
        {
            if (layers[i].ThicknessMm > 0) sum += layers[i].ThicknessMm / 1000.0;
        }
        return sum;
    }

    private static double BilinearSample(double[,] table, double[] rows, double[] cols, double rVal, double cVal)
    {
        var ri = FindInterval(rows, rVal, out var rt);
        var ci = FindInterval(cols, cVal, out var ct);
        var v00 = table[ri, ci];
        var v01 = table[ri, ci + 1];
        var v10 = table[ri + 1, ci];
        var v11 = table[ri + 1, ci + 1];
        var v0 = v00 + (v01 - v00) * ct;
        var v1 = v10 + (v11 - v10) * ct;
        return v0 + (v1 - v0) * rt;
    }

    private static int FindInterval(double[] axis, double x, out double t)
    {
        if (x <= axis[0]) { t = 0.0; return 0; }
        var last = axis.Length - 1;
        if (x >= axis[last]) { t = 1.0; return last - 1; }
        for (var i = 0; i < last; i++)
        {
            if (x >= axis[i] && x <= axis[i + 1])
            {
                t = (x - axis[i]) / (axis[i + 1] - axis[i]);
                return i;
            }
        }
        t = 0.0;
        return 0;
    }

    private static double Clamp(double value, double min, double max) =>
        value < min ? min : (value > max ? max : value);
}
