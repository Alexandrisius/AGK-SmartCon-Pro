using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Физико-математические вспомогательные расчёты <see cref="FloorHeatingHydraulicsEngine"/>:
/// свойства воды, трение Дарси–Вейсбаха (Colebrook–White), коэффициент Идельчика <c>ζ</c> плавных отводов,
/// оценка максимальной длины контура по ΔP и эквивалентные длины фитингов <c>Q8</c>.
/// </summary>
public sealed partial class FloorHeatingHydraulicsEngine
{
    /// <summary>
    /// Коэффициент местного сопротивления ζ плавного отвода по отношению <c>R / d_i</c> и углу поворота <c>α</c>
    /// (аппроксимация Идельчика для гладких пластиковых труб PEX без резкого уступа).
    /// </summary>
    public static double ComputeSmoothBendZeta(double rOverDi, double sweepDeg)
    {
        var angleFactor = System.Math.Max(0.0, System.Math.Min(2.5, sweepDeg / 90.0));
        var ratio = System.Math.Max(1.0, rOverDi);
        // Для PEX 16×2.2 (d_i = 11.6): при R=80 (R/d_i≈6.9) ζ_90 ≈ 0.16; при R=50 (R/d_i≈4.3) ζ_90 ≈ 0.21; при R=17.5 (R/d_i≈1.5) ζ_90 ≈ 0.36.
        var zeta90 = 0.13 + 0.34 / System.Math.Pow(ratio, 0.95);
        return zeta90 * angleFactor;
    }

    /// <summary>Расчёт физических свойств воды при средней температуре 5…90 °C (ρ [кг/м³], c_p [Дж/(кг·К)], ν [м²/с]).</summary>
    public static (double DensityKgM3, double SpecificHeatJPerKgK, double KinematicViscosityM2S) GetWaterProperties(double tempC)
    {
        var t = System.Math.Max(5.0, System.Math.Min(90.0, tempC));
        var rho = 1000.0 - 0.0178 * System.Math.Pow(t - 4.0, 1.7);
        var cp = 4187.0 - 0.55 * (t - 20.0) + 0.008 * System.Math.Pow(t - 20.0, 2.0);
        // Формула Пуазейля для динамической вязкости воды (точность ~1% в диапазоне 5..90 °C).
        var mu = 0.00178 / (1.0 + 0.0337 * t + 0.000221 * t * t);
        var nu = mu / rho;
        return (rho, cp, nu);
    }

    /// <summary>Коэффициент трения Дарси λ по режиму течения (ламинарный / переходный / Colebrook–White).</summary>
    public static (double Lambda, string Regime) ComputeFrictionFactor(double re, double roughnessMm, double innerDiaMm)
    {
        if (re <= 1.0) return (0.0, "Нет потока");
        if (re < 2320.0) return (64.0 / re, "Ламинарный");

        var relRough = System.Math.Max(0.0, roughnessMm / System.Math.Max(1.0, innerDiaMm));
        var lamTurb = SolveColebrookWhite(re, relRough);
        if (re >= 4000.0) return (lamTurb, "Турбулентный");

        // Плавная линейная сшивка в переходной зоне Re ∈ [2320; 4000].
        var lamLam = 64.0 / 2320.0;
        var lam4000 = SolveColebrookWhite(4000.0, relRough);
        var w = (re - 2320.0) / (4000.0 - 2320.0);
        return (lamLam + (lam4000 - lamLam) * w, "Переходный");
    }

    /// <summary>Решает неявное уравнение Colebrook–White для турбулентного коэффициента трения λ методом 6 итераций.</summary>
    private static double SolveColebrookWhite(double re, double relRough)
    {
        // Начальное приближение Swamee–Jain.
        var logArg = relRough / 3.7 + 5.74 / System.Math.Pow(re, 0.9);
        var denom = -2.0 * System.Math.Log10(logArg);
        var lam = 1.0 / (denom * denom);
        for (var i = 0; i < 6; i++)
        {
            var invSqrt = -2.0 * System.Math.Log10(relRough / 3.7 + 2.51 / (re * System.Math.Sqrt(lam)));
            lam = 1.0 / (invSqrt * invSqrt);
        }
        return lam;
    }

    /// <summary>
    /// Оценивает максимальную допустимую полную длину одной петли (мм), при которой потери давления
    /// (линейные по полной длине + типовые местные <c>Σζ ≈ 7</c> + клапан <c>Kv</c>) не превышают <paramref name="maxDropKpa"/>.
    /// Если задан <paramref name="estimatedTransitLengthM"/>, тепловая нагрузка считается только по греющей части
    /// внутри помещения (<c>L_полная − L_транзит</c>), а гидравлические потери — по полной длине трубы.
    /// </summary>
    public static double EstimateMaxLoopLengthMmByPressureDrop(
        double maxDropKpa,
        double specificHeatLoadWPerM2,
        double pitchMm,
        double pipeOuterDiameterMm,
        double pipeWallThicknessMm,
        double roughnessMm,
        double supplyTempC,
        double returnTempC,
        double valveKv,
        double downwardLossFactor = 1.05,
        double minLengthMm = 40_000.0,
        double maxLengthMm = 200_000.0,
        double estimatedTransitLengthM = 0.0,
        FhHeatCarrierType heatCarrier = FhHeatCarrierType.Water)
    {
        if (maxDropKpa <= 1.0 || specificHeatLoadWPerM2 <= 1.0 || pitchMm <= 20.0)
            return maxLengthMm;

        var dInnerMm = System.Math.Max(4.0, pipeOuterDiameterMm - 2.0 * pipeWallThicknessMm);
        var avgTempC = 0.5 * (supplyTempC + returnTempC);
        var deltaTC = System.Math.Max(1.0, supplyTempC - returnTempC);
        var pitchM = pitchMm / 1000.0;
        var kv = valveKv > 0.05 ? valveKv : 1.2;
        var transitM = System.Math.Max(0.0, estimatedTransitLengthM);

        // Бинарный поиск L ∈ [minLengthMm, maxLengthMm] по тому же ComputeSingle (единый источник формул).
        var loM = minLengthMm / 1000.0;
        var hiM = maxLengthMm / 1000.0;
        for (var iter = 0; iter < 28; iter++)
        {
            var midM = 0.5 * (loM + hiM);
            // Греющий участок внутри помещения — без холодных/транзитных подводок от коллектора.
            var heatedM = System.Math.Max(System.Math.Min(midM, 10.0), midM - transitM);
            var loopWatts = heatedM * pitchM * specificHeatLoadWPerM2 * downwardLossFactor;
            var res = ComputeSingle(
                "C1", string.Empty, 0,
                midM, 0.0, 0.0, 0.0, 0.0,
                0, 0, 0, 0,
                sumZeta: 7.0,
                heatWatts: loopWatts,
                avgTempC: avgTempC,
                deltaTC: deltaTC,
                dInnerMm: dInnerMm,
                roughnessMm: roughnessMm,
                valveKv: kv,
                heatCarrier: heatCarrier);
            if (res.TotalPressureDropKpa <= maxDropKpa)
                loM = midM;
            else
                hiM = midM;
        }
        return System.Math.Round(loM * 1000.0, 0);
    }

    /// <summary>
    /// Вычисляет готовые эквивалентные длины отводов (45° / 90°) и U-калача (180°) в миллиметрах (<c>Q8</c>)
    /// по единой формуле Идельчика и Colebrook–White для текущего диаметра трубы, режима гибки
    /// и индивидуального теплоносителя коллектора (включая водные растворы гликолей 30–50 %).
    /// Ориентиры для воды 38.5 °C при <c>v = 0.40 м/с</c>:
    /// PEX 16×2.2 Manual5d → 30 / 61 / 122 мм, Jig3d → 36 / 72 / 144 мм;
    /// PEX 20×2.8 Manual5d → 40 / 80 / 160 мм, Jig3d → 47 / 95 / 190 мм.
    /// </summary>
    public static (double Elbow45Mm, double Elbow90Mm, double UTurn180Mm) ComputeFittingEquivalentLengthsMm(
        double pipeOuterDiameterMm,
        double pipeWallThicknessMm,
        double roughnessMm,
        FhBendMode bendMode,
        double? customMinBendRadiusMm = null,
        FhHeatCarrierType heatCarrier = FhHeatCarrierType.Water,
        double avgTempC = 38.5,
        double typicalVelocityMs = 0.40)
    {
        var dOuterMm = System.Math.Max(8.0, pipeOuterDiameterMm);
        var dInnerMm = System.Math.Max(4.0, dOuterMm - 2.0 * pipeWallThicknessMm);
        var bendRadiusMm = bendMode switch
        {
            FhBendMode.Jig3d => 3.0 * dOuterMm,
            FhBendMode.Custom when customMinBendRadiusMm is > 1.0 => customMinBendRadiusMm.Value,
            _ => 5.0 * dOuterMm
        };

        var fluid = FloorHeatingFluidCatalog.GetProperties(heatCarrier, avgTempC);
        var v = System.Math.Max(0.05, typicalVelocityMs);
        var dInnerM = dInnerMm / 1000.0;
        var re = v * dInnerM / fluid.KinematicViscosityM2S;
        var (lambda, _) = ComputeFrictionFactor(re, roughnessMm, dInnerMm);
        if (lambda <= 1e-6)
            lambda = 0.035;

        var dOverLambdaMm = dInnerMm / lambda;
        var rOverDi = bendRadiusMm / dInnerMm;
        var eq45 = System.Math.Round(ComputeSmoothBendZeta(rOverDi, 45.0) * dOverLambdaMm, 1);
        var eq90 = System.Math.Round(ComputeSmoothBendZeta(rOverDi, 90.0) * dOverLambdaMm, 1);
        var eq180 = System.Math.Round(ComputeSmoothBendZeta(rOverDi, 180.0) * dOverLambdaMm, 1);
        return (eq45, eq90, eq180);
    }
}
