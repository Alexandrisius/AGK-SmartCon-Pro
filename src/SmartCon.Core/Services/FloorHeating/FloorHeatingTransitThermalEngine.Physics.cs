using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Часть <see cref="FloorHeatingTransitThermalEngine"/>: послойно-цилиндрическая физическая модель
/// одной транзитной трубы (Valtec 6.3 + СП 61.13330 + EN 1264-3) и точное аналитическое экспоненциальное
/// решение уравнения теплообмена вдоль участка трубы.
/// </summary>
public static partial class FloorHeatingTransitThermalEngine
{
    private const double AlphaUpDefault = 10.8;    // Вт/(м²·°C), Valtec 6.2 / EN 1264-2
    private const double PeFoamLambda = 0.040;     // Вт/(м·°C), вспененный полиэтилен (Энергофлекс / Thermaflex)
    private const double CorrugatedLambda = 0.14;  // Вт/(м·°C), защитная гофра ПНД + воздушный зазор (~2 мм)
    private const double MinLoopMassFlowKgS = 0.005; // ≈ 0.3 л/мин — защита от деления на ноль при нулевой нагрузке

    /// <summary>
    /// Вычисляет линейное термическое сопротивление трубной теплоизоляции по СП 61.13330 (<c>ln(d_из/d_н)/(2πλ)</c>).
    /// </summary>
    public static double ComputeTransitInsulationResistanceLin(double pipeOuterDiameterM, FhTransitInsulation insulation)
    {
        var dOuter = System.Math.Max(0.008, pipeOuterDiameterM);
        return insulation switch
        {
            FhTransitInsulation.CorrugatedSleeve =>
                System.Math.Log((dOuter + 0.004) / dOuter) / (2.0 * System.Math.PI * CorrugatedLambda),
            FhTransitInsulation.PeFoam6mm =>
                System.Math.Log((dOuter + 0.012) / dOuter) / (2.0 * System.Math.PI * PeFoamLambda),
            FhTransitInsulation.PeFoam9mm =>
                System.Math.Log((dOuter + 0.018) / dOuter) / (2.0 * System.Math.PI * PeFoamLambda),
            _ => 0.0
        };
    }

    /// <summary>
    /// Строит физическую модель теплопередачи одной транзитной трубы вверх и вниз с учётом
    /// режима разводки (1 слой в стяжке или 2 слоя в утеплителе ЭППС) и выбранной изоляции транзитов.
    /// </summary>
    public static FhTransitPipeThermalModel BuildTransitPipeModel(
        FhFloorPieSettings pie,
        FhProjectSettings project,
        double coveringResistance,
        double effectiveSpacingM)
    {
        var bEff = Clamp(effectiveSpacingM, 0.05, 0.25);
        var dOuterM = Clamp(project.PipeOuterDiameterMm / 1000.0, 0.008, 0.032);
        var wallM = Clamp(project.PipeWallThicknessMm / 1000.0, 0.0005, dOuterM * 0.4);
        var dInnerM = System.Math.Max(0.004, dOuterM - 2.0 * wallM);
        var lambdaPipe = System.Math.Max(0.05, project.PipeLambda);
        var lambdaScreed = System.Math.Max(0.1, pie.ScreedLambda);
        var screedAboveM = System.Math.Max(0.01, pie.ScreedAbovePipeMm / 1000.0);

        var rExtraAbove = SumLayerResistance(pie.ExtraLayersAbove);
        var rUpBase = screedAboveM / lambdaScreed + rExtraAbove + System.Math.Max(0.0, coveringResistance) + 1.0 / AlphaUpDefault;
        var rDownBase = FloorHeatingThermalEngine.ComputeDownwardResistance(pie);

        var rUp = rUpBase;
        var rDown = rDownBase;

        // В режиме «2 слоя под утеплителем» транзит лежит внутри слоя утеплителя (ЭППС):
        // часть сопротивления утеплителя переносится НАД транзитную трубу, резко снижая прогрев пола сверху.
        if (project.RoutingMode == FhFloorRoutingMode.DualLayerSubSlab)
        {
            var rInsulAbove = ComputeDualLayerInsulAboveResistance(pie);
            rUp = rUpBase + rInsulAbove;
            rDown = System.Math.Max(0.15, rDownBase - rInsulAbove);
        }

        var rPipeLin = FloorHeatingThermalEngine.ComputePipeWallResistance(dInnerM, dOuterM, lambdaPipe);
        var rInsLin = ComputeTransitInsulationResistanceLin(dOuterM, pie.TransitInsulation);
        var rWallAndIns = rPipeLin + rInsLin;

        var rUpLin = rUp / bEff;
        var rDownLin = rDown / bEff;
        var invTotal = 1.0 / rWallAndIns + 1.0 / rUpLin + 1.0 / rDownLin;

        // Эффективные коэффициенты при равенстве температур сверху и снизу (для справочной сводки в UI).
        var kUp = (1.0 / (rWallAndIns * rUpLin)) / invTotal;
        var kDown = (1.0 / (rWallAndIns * rDownLin)) / invTotal;

        return new FhTransitPipeThermalModel(
            kUp, kDown, rInsLin, bEff, rUp, rDown, rWallAndIns);
    }

    /// <summary>
    /// Вычисляет тепловой поток вверх и вниз (Вт/м) одной транзитной трубы при заданных
    /// температурах теплоносителя, помещения сверху и помещения/грунта снизу.
    /// </summary>
    public static (double UpWPerM, double DownWPerM) ComputeLinearHeatFlux(
        FhTransitPipeThermalModel model,
        double fluidTempC,
        double roomTempC,
        double belowTempC)
    {
        var rUpLin = model.RUpM2KPerW / model.EffectiveSpacingM;
        var rDownLin = model.RDownM2KPerW / model.EffectiveSpacingM;
        var gPipe = 1.0 / model.PipeAndInsulResistanceLinMKPerW;
        var gUp = 1.0 / rUpLin;
        var gDown = 1.0 / rDownLin;

        var tOuter = (fluidTempC * gPipe + roomTempC * gUp + belowTempC * gDown) / (gPipe + gUp + gDown);
        var qUp = System.Math.Max(0.0, (tOuter - roomTempC) * gUp);
        var qDown = System.Math.Max(0.0, (tOuter - belowTempC) * gDown);
        return (qUp, qDown);
    }

    /// <summary>
    /// Аналитический экспоненциальный расчёт остывания теплоносителя и теплоотдачи участка транзитной трубы длиной <paramref name="lengthM"/>
    /// (точное решение дифференциального уравнения теплообмена: <c>T(L) = T_экв + (T_вх − T_экв)·exp(−U·L / (ṁ·c_p))</c>).
    /// Корректно работает на любых температурах среды (включая 0 °C и отрицательные) и любых длинах транзита.
    /// </summary>
    public static (double OutTempC, double HeatUpWatts, double HeatDownWatts) ComputeExponentialSegmentHeatTransfer(
        FhTransitPipeThermalModel model,
        double inTempC,
        double lengthM,
        double roomTempC,
        double belowTempC,
        double massFlowKgS,
        double specificHeatJPerKgK)
    {
        if (lengthM <= 1e-5)
            return (inTempC, 0.0, 0.0);

        var gPipe = 1.0 / model.PipeAndInsulResistanceLinMKPerW;
        var gUp = model.EffectiveSpacingM / model.RUpM2KPerW;
        var gDown = model.EffectiveSpacingM / model.RDownM2KPerW;
        var gEnv = gUp + gDown;
        var gTotal = gPipe + gEnv;
        if (gEnv <= 1e-9 || gTotal <= 1e-9)
            return (inTempC, 0.0, 0.0);

        // Эквивалентная температура окружающей среды и суммарный линейный коэффициент теплопередачи U_лин [Вт/(м·°C)].
        var tEq = (gUp * roomTempC + gDown * belowTempC) / gEnv;
        var uLin = (gPipe * gEnv) / gTotal;
        var capWPerK = System.Math.Max(1.0, massFlowKgS * specificHeatJPerKgK);
        var ntu = (uLin * lengthM) / capWPerK;

        var outTempC = tEq + (inTempC - tEq) * System.Math.Exp(-ntu);
        // Точная среднеинтегральная температура теплоносителя на участке.
        var avgFluidTempC = ntu > 1e-5
            ? tEq + (inTempC - outTempC) / ntu
            : 0.5 * (inTempC + outTempC);

        // Среднеинтегральная температура наружной поверхности изоляции и распределение потоков вверх/вниз.
        var avgOuterTempC = (avgFluidTempC * gPipe + roomTempC * gUp + belowTempC * gDown) / gTotal;
        var heatUpW = (avgOuterTempC - roomTempC) * gUp * lengthM;
        var heatDownW = (avgOuterTempC - belowTempC) * gDown * lengthM;
        return (outTempC, heatUpW, heatDownW);
    }

    /// <summary>Вычисляет сопротивление части утеплителя (ЭППС) над транзитной трубой в режиме «2 слоя».</summary>
    private static double ComputeDualLayerInsulAboveResistance(FhFloorPieSettings pie)
    {
        if (pie.LayersBelow is null) return 0.0;
        var remMm = System.Math.Max(0.0, pie.DualLayerTransitInsulAboveMm);
        if (remMm <= 0.1) return 0.0;
        var rAbove = 0.0;
        for (var i = 0; i < pie.LayersBelow.Count && remMm > 0.01; i++)
        {
            var l = pie.LayersBelow[i];
            if (l.ThicknessMm <= 0.0 || l.Lambda <= 1e-4 || l.Lambda >= 0.15) continue;
            var takeMm = System.Math.Min(remMm, l.ThicknessMm);
            rAbove += (takeMm / 1000.0) / l.Lambda;
            remMm -= takeMm;
        }
        return rAbove;
    }

    /// <summary>Суммирует термическое сопротивление (δ/λ) переданных слоёв конструкции пола.</summary>
    private static double SumLayerResistance(IReadOnlyList<FhFloorLayer>? layers)
    {
        if (layers is null || layers.Count == 0) return 0.0;
        var sum = 0.0;
        for (var i = 0; i < layers.Count; i++)
        {
            var l = layers[i];
            if (l.ThicknessMm > 0 && l.Lambda > 1e-4) sum += (l.ThicknessMm / 1000.0) / l.Lambda;
        }
        return sum;
    }

    /// <summary>Определяет расчётную температуру под полом (перекрытие или зона по грунту Valtec 6.3.4).</summary>
    private static double ResolveBelowTempC(FhFloorPieSettings pie) =>
        !pie.IsOnGround ? pie.BelowTempC : pie.GroundZone switch { 2 => -7.0, 3 => 5.0, 4 => 14.0, _ => pie.BelowTempC };

    /// <summary>Ограничивает вещественное число заданным диапазоном [<paramref name="min"/>; <paramref name="max"/>].</summary>
    private static double Clamp(double value, double min, double max) => value < min ? min : (value > max ? max : value);
}
