using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Физические свойства теплоносителя при заданной температуре.
/// </summary>
/// <param name="DensityKgM3">Плотность ρ, кг/м³.</param>
/// <param name="SpecificHeatJPerKgK">Удельная массовая теплоёмкость c_p, Дж/(кг·К).</param>
/// <param name="KinematicViscosityM2S">Кинематическая вязкость ν = μ / ρ, м²/с.</param>
/// <param name="DynamicViscosityPaS">Динамическая вязкость μ, Па·с.</param>
public sealed record FhFluidProperties(
    double DensityKgM3,
    double SpecificHeatJPerKgK,
    double KinematicViscosityM2S,
    double DynamicViscosityPaS);

/// <summary>
/// Инженерный справочник теплофизических свойств теплоносителей для систем напольного отопления и снеготаяния:
/// вода и водные растворы пропиленгликоля / этиленгликоля 30–50 % по объёму.
/// Табличные узлы соответствуют корреляциям ASHRAE / Melinder (IIR 2010 / CoolProp).
/// Плотность и теплоёмкость интерполируются линейно по температуре, динамическая вязкость —
/// логарифмически (по закону Аррениуса <c>ln μ(T)</c>), что обеспечивает точность &lt; 1–2 % во всём рабочем диапазоне.
/// </summary>
public static class FloorHeatingFluidCatalog
{
    private readonly record struct TablePoint(double TempC, double DensityKgM3, double SpecificHeatJPerKgK, double DynamicViscosityPaS);

    // Пропиленгликоль (% по объёму, ASHRAE / Melinder IIR 2010).
    private static readonly TablePoint[] Propylene30 =
    [
        new(-10.0, 1039.4, 3766.0, 0.01220),
        new(0.0, 1036.2, 3793.0, 0.00723),
        new(10.0, 1032.5, 3820.0, 0.00457),
        new(20.0, 1028.3, 3848.0, 0.00307),
        new(30.0, 1023.6, 3875.0, 0.00218),
        new(40.0, 1018.4, 3903.0, 0.00162),
        new(60.0, 1006.4, 3958.0, 0.00101),
        new(80.0, 992.5, 4012.0, 0.00069)
    ];

    private static readonly TablePoint[] Propylene40 =
    [
        new(-20.0, 1051.9, 3570.0, 0.04370),
        new(0.0, 1045.1, 3636.0, 0.01220),
        new(10.0, 1040.9, 3669.0, 0.00729),
        new(20.0, 1036.2, 3702.0, 0.00462),
        new(30.0, 1031.0, 3735.0, 0.00314),
        new(40.0, 1025.3, 3768.0, 0.00225),
        new(60.0, 1012.3, 3834.0, 0.00132),
        new(80.0, 997.4, 3900.0, 0.00086)
    ];

    private static readonly TablePoint[] Propylene50 =
    [
        new(-20.0, 1060.5, 3378.0, 0.07430),
        new(0.0, 1052.7, 3455.0, 0.01880),
        new(10.0, 1048.0, 3493.0, 0.01070),
        new(20.0, 1042.9, 3532.0, 0.00660),
        new(30.0, 1037.2, 3571.0, 0.00434),
        new(40.0, 1031.0, 3609.0, 0.00303),
        new(60.0, 1017.0, 3686.0, 0.00172),
        new(80.0, 1001.0, 3763.0, 0.00113)
    ];

    // Этиленгликоль (% по объёму, ASHRAE / Melinder IIR 2010).
    private static readonly TablePoint[] Ethylene30 =
    [
        new(-10.0, 1054.5, 3560.0, 0.00620),
        new(0.0, 1052.0, 3588.0, 0.00415),
        new(10.0, 1048.8, 3617.0, 0.00292),
        new(20.0, 1045.2, 3645.0, 0.00216),
        new(30.0, 1041.3, 3674.0, 0.00166),
        new(40.0, 1036.8, 3702.0, 0.00133),
        new(60.0, 1026.4, 3759.0, 0.00091),
        new(80.0, 1014.5, 3816.0, 0.00066)
    ];

    private static readonly TablePoint[] Ethylene40 =
    [
        new(-20.0, 1072.0, 3334.0, 0.01560),
        new(0.0, 1066.8, 3401.0, 0.00595),
        new(10.0, 1063.5, 3435.0, 0.00406),
        new(20.0, 1059.7, 3468.0, 0.00293),
        new(30.0, 1055.4, 3502.0, 0.00222),
        new(40.0, 1050.6, 3535.0, 0.00174),
        new(60.0, 1039.6, 3602.0, 0.00117),
        new(80.0, 1027.0, 3669.0, 0.00083)
    ];

    private static readonly TablePoint[] Ethylene50 =
    [
        new(-20.0, 1087.5, 3125.0, 0.02350),
        new(0.0, 1081.1, 3203.0, 0.00828),
        new(10.0, 1077.5, 3242.0, 0.00551),
        new(20.0, 1073.3, 3281.0, 0.00388),
        new(30.0, 1068.7, 3319.0, 0.00287),
        new(40.0, 1063.7, 3358.0, 0.00221),
        new(60.0, 1052.0, 3435.0, 0.00144),
        new(80.0, 1038.8, 3512.0, 0.00101)
    ];

    /// <summary>
    /// Возвращает плотность, теплоёмкость и вязкость выбранного теплоносителя при температуре <paramref name="tempC"/>.
    /// </summary>
    public static FhFluidProperties GetProperties(FhHeatCarrierType carrier, double tempC)
    {
        if (carrier == FhHeatCarrierType.Water)
        {
            var (rho, cp, nu) = FloorHeatingHydraulicsEngine.GetWaterProperties(tempC);
            return new FhFluidProperties(rho, cp, nu, nu * rho);
        }

        var table = carrier switch
        {
            FhHeatCarrierType.PropyleneGlycol30 => Propylene30,
            FhHeatCarrierType.PropyleneGlycol40 => Propylene40,
            FhHeatCarrierType.PropyleneGlycol50 => Propylene50,
            FhHeatCarrierType.EthyleneGlycol30 => Ethylene30,
            FhHeatCarrierType.EthyleneGlycol40 => Ethylene40,
            FhHeatCarrierType.EthyleneGlycol50 => Ethylene50,
            _ => Propylene40
        };

        return InterpolateTable(table, tempC);
    }

    /// <summary>Возвращает человекочитаемое название теплоносителя для интерфейса и отчётов.</summary>
    public static string GetDisplayName(FhHeatCarrierType carrier) => carrier switch
    {
        FhHeatCarrierType.PropyleneGlycol30 => "Пропиленгликоль 30% (−13 °C)",
        FhHeatCarrierType.PropyleneGlycol40 => "Пропиленгликоль 40% (−21 °C)",
        FhHeatCarrierType.PropyleneGlycol50 => "Пропиленгликоль 50% (−34 °C)",
        FhHeatCarrierType.EthyleneGlycol30 => "Этиленгликоль 30% (−16 °C)",
        FhHeatCarrierType.EthyleneGlycol40 => "Этиленгликоль 40% (−25 °C)",
        FhHeatCarrierType.EthyleneGlycol50 => "Этиленгликоль 50% (−37 °C)",
        _ => "Вода"
    };

    /// <summary>Возвращает ориентировочную температуру начала кристаллизации теплоносителя, °C.</summary>
    public static double GetFreezePointC(FhHeatCarrierType carrier) => carrier switch
    {
        FhHeatCarrierType.PropyleneGlycol30 => -13.1,
        FhHeatCarrierType.PropyleneGlycol40 => -21.5,
        FhHeatCarrierType.PropyleneGlycol50 => -33.7,
        FhHeatCarrierType.EthyleneGlycol30 => -15.7,
        FhHeatCarrierType.EthyleneGlycol40 => -24.8,
        FhHeatCarrierType.EthyleneGlycol50 => -37.1,
        _ => 0.0
    };

    /// <summary>
    /// Выполняет кусочно-линейную интерполяцию плотности/теплоёмкости и логарифмическую интерполяцию вязкости по таблице.
    /// </summary>
    private static FhFluidProperties InterpolateTable(TablePoint[] table, double tempC)
    {
        if (tempC <= table[0].TempC)
            return ToProps(table[0]);

        var last = table.Length - 1;
        if (tempC >= table[last].TempC)
            return ToProps(table[last]);

        for (var i = 0; i < last; i++)
        {
            var a = table[i];
            var b = table[i + 1];
            if (tempC <= b.TempC)
            {
                var w = (tempC - a.TempC) / (b.TempC - a.TempC);
                var rho = a.DensityKgM3 + (b.DensityKgM3 - a.DensityKgM3) * w;
                var cp = a.SpecificHeatJPerKgK + (b.SpecificHeatJPerKgK - a.SpecificHeatJPerKgK) * w;
                var mu = System.Math.Exp(
                    System.Math.Log(a.DynamicViscosityPaS) * (1.0 - w) +
                    System.Math.Log(b.DynamicViscosityPaS) * w);
                return new FhFluidProperties(rho, cp, mu / rho, mu);
            }
        }

        return ToProps(table[last]);
    }

    /// <summary>Преобразует табличный узел в структуру <see cref="FhFluidProperties"/>.</summary>
    private static FhFluidProperties ToProps(TablePoint pt) =>
        new(pt.DensityKgM3, pt.SpecificHeatJPerKgK, pt.DynamicViscosityPaS / pt.DensityKgM3, pt.DynamicViscosityPaS);
}
