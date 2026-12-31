namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Тип теплоносителя, циркулирующего в контурах конкретного коллектора тёплого пола
/// (проценты указаны по объёму — стандарт рефрактометров и ASHRAE/Melinder).
/// </summary>
public enum FhHeatCarrierType
{
    /// <summary>Подготовленная вода (0 % гликоля, точка замерзания 0 °C).</summary>
    Water = 0,

    /// <summary>Водный раствор пропиленгликоля 30 % об. (t_зам ≈ −13 °C).</summary>
    PropyleneGlycol30 = 1,

    /// <summary>Водный раствор пропиленгликоля 40 % об. (t_зам ≈ −21 °C).</summary>
    PropyleneGlycol40 = 2,

    /// <summary>Водный раствор пропиленгликоля 50 % об. (t_зам ≈ −34 °C).</summary>
    PropyleneGlycol50 = 3,

    /// <summary>Водный раствор этиленгликоля 30 % об. (t_зам ≈ −16 °C).</summary>
    EthyleneGlycol30 = 4,

    /// <summary>Водный раствор этиленгликоля 40 % об. (t_зам ≈ −25 °C).</summary>
    EthyleneGlycol40 = 5,

    /// <summary>Водный раствор этиленгликоля 50 % об. (t_зам ≈ −37 °C).</summary>
    EthyleneGlycol50 = 6
}

/// <summary>
/// Пользовательская запретная зона (вырез без укладки труб тёплого пола) внутри помещения —
/// например, под кухонным гарнитуром, встроенным шкафом, кроватью, холодильником или ванной.
/// Передаётся в Rust-ядро как внутреннее отверстие (<see cref="FhHole"/>) и вычитается из греющей площади комнаты.
/// </summary>
public sealed record FhManualExclusionZone
{
    /// <summary>Стабильный идентификатор зоны в рамках комнаты.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Отображаемая подпись зоны на плане (например, «Кухня», «Шкаф», «Кровать»).</summary>
    public string Label { get; init; } = "Зона без ТП";

    /// <summary>Координата X левого нижнего угла прямоугольника в системе координат плана, мм.</summary>
    public double XMm { get; init; }

    /// <summary>Координата Y левого нижнего угла прямоугольника в системе координат плана, мм.</summary>
    public double YMm { get; init; }

    /// <summary>Ширина прямоугольника по оси X, мм (минимум 200 мм).</summary>
    public double WidthMm { get; init; } = 1200.0;

    /// <summary>Глубина/высота прямоугольника по оси Y, мм (минимум 200 мм).</summary>
    public double HeightMm { get; init; } = 600.0;

    /// <summary>Опциональные настройки тёплой полосы вдоль наружной стены за зоной исключения.</summary>
    public FhWarmPerimeterBandOptions? WarmPerimeterBand { get; init; }

    /// <summary>Площадь запретной зоны, м².</summary>
    public double AreaM2 => WidthMm > 0.0 && HeightMm > 0.0 ? (WidthMm * HeightMm) / 1_000_000.0 : 0.0;

    /// <summary>Преобразует прямоугольник в замкнутый контур (4 вершины против часовой стрелки) для передачи в ядро.</summary>
    public FhContour ToContour() => new(new[]
    {
        new FhPoint(XMm, YMm),
        new FhPoint(XMm + WidthMm, YMm),
        new FhPoint(XMm + WidthMm, YMm + HeightMm),
        new FhPoint(XMm, YMm + HeightMm)
    });
}
