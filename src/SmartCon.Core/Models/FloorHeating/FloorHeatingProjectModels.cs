using System.Text.Json.Serialization;

namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Метод теплотехнического расчёта водяного тёплого пола (по руководству Valtec, гл. 6).
/// </summary>
public enum FhThermalMethod
{
    /// <summary>Аналитический метод послойного пирога над и под трубой (Valtec 6.3).</summary>
    ValtecAnalytical = 0,

    /// <summary>Метод коэффициентов (Valtec 6.2 / EN 1264-2 Type A).</summary>
    ValtecCoefficients = 1
}

/// <summary>
/// Способ задания расчётных теплопотерь помещения.
/// </summary>
public enum FhHeatLossMode
{
    /// <summary>Удельные теплопотери на 1 м² площади помещения, Вт/м².</summary>
    SpecificWPerM2 = 0,

    /// <summary>Суммарные теплопотери помещения, Вт.</summary>
    TotalWatts = 1
}

/// <summary>
/// Режим выбора элементов Revit для расчёта (строго без смешивания категорий).
/// </summary>
public enum FhSpatialKind
{
    /// <summary>Архитектурные помещения (<c>OST_Rooms</c>).</summary>
    Room = 0,

    /// <summary>Инженерные пространства MEP (<c>OST_MEPSpaces</c>).</summary>
    Space = 1
}

/// <summary>
/// Один конструктивный слой пирога тёплого пола (над трубой или под трубой).
/// </summary>
/// <param name="Name">Читаемое наименование материала слоя.</param>
/// <param name="ThicknessMm">Толщина слоя, мм.</param>
/// <param name="Lambda">Коэффициент теплопроводности материала, Вт/(м·°C).</param>
public sealed record FhFloorLayer(
    string Name,
    double ThicknessMm,
    double Lambda);

/// <summary>
/// Пресет чистового напольного покрытия с типовым термическим сопротивлением <c>R_λ,B</c>.
/// </summary>
/// <param name="Id">Стабильный ключ пресета.</param>
/// <param name="Name">Название покрытия для интерфейса.</param>
/// <param name="ThermalResistance">Термическое сопротивление покрытия R_λ,B, м²·°C/Вт.</param>
/// <param name="DefaultMaxSurfaceTempC">Рекомендуемая предельная температура поверхности пола, °C.</param>
public sealed record FhFloorCoveringPreset(
    string Id,
    string Name,
    double ThermalResistance,
    double DefaultMaxSurfaceTempC);

/// <summary>
/// Способ теплоизоляции транзитных трубопроводов (подводок к другим помещениям).
/// </summary>
public enum FhTransitInsulation
{
    /// <summary>Без теплоизоляции — труба напрямую в стяжке (максимальный прогрев проходной зоны).</summary>
    None = 0,

    /// <summary>Защитная ПНД-гофра (~2 мм с воздушной прослойкой, λ_экв ≈ 0.14 Вт/(м·°C)).</summary>
    CorrugatedSleeve = 1,

    /// <summary>Трубная теплоизоляция из вспененного полиэтилена 6 мм (Энергофлекс, λ = 0.040 Вт/(м·°C)).</summary>
    PeFoam6mm = 2,

    /// <summary>Трубная теплоизоляция из вспененного полиэтилена 9 мм (Энергофлекс, λ = 0.040 Вт/(м·°C)).</summary>
    PeFoam9mm = 3
}

/// <summary>
/// Конструкция пирога тёплого пола для расчёта по Valtec 6.2 / 6.3.
/// </summary>
public sealed record FhFloorPieSettings
{
    /// <summary>Толщина стяжки над верхней точкой трубы δ_ст+, мм (по умолчанию 45 мм).</summary>
    public double ScreedAbovePipeMm { get; init; } = 45.0;

    /// <summary>Теплопроводность материала стяжки λ_ст, Вт/(м·°C) (цементно-песчаная 1.2…1.4).</summary>
    public double ScreedLambda { get; init; } = 1.2;

    /// <summary>Дополнительные слои над стяжкой (под чистовым покрытием: выравнивающий слой, подложка и т.п.).</summary>
    public IReadOnlyList<FhFloorLayer> ExtraLayersAbove { get; init; } = Array.Empty<FhFloorLayer>();

    /// <summary>Слои под трубой (стяжка под трубой, пеноплекс ЭППС, перекрытие, потолочная отделка).</summary>
    public IReadOnlyList<FhFloorLayer> LayersBelow { get; init; } = new[]
    {
        new FhFloorLayer("ЭППС (пеноплекс)", 50.0, 0.035),
        new FhFloorLayer("Ж/б плита перекрытия", 160.0, 1.69)
    };

    /// <summary>Признак пола по грунту (применяется формула Valtec 6.3.4: R⁻ = 2.1 + Σδ/λ для λ &lt; 1.2).</summary>
    public bool IsOnGround { get; init; }

    /// <summary>Зона пола по грунту (1: до 2 м; 2: 2–4 м → −7°C; 3: 4–6 м → +5°C; 4: &gt;6 м → +14°C).</summary>
    public int GroundZone { get; init; } = 1;

    /// <summary>Температура воздуха нижележащего помещения (или наружная для 1-й зоны по грунту), °C.</summary>
    public double BelowTempC { get; init; } = 18.0;

    /// <summary>
    /// Теплоизоляция транзитных труб (по умолчанию вспененный ПЭ 6 мм — рекомендация EN 1264-3 п. 4.1.2.1
    /// для защиты проходных помещений от перегрева и снижения остывания теплоносителя).
    /// </summary>
    public FhTransitInsulation TransitInsulation { get; init; } = FhTransitInsulation.PeFoam6mm;

    /// <summary>
    /// Толщина слоя утеплителя (ЭППС) над транзитными трубами в режиме «2 слоя под утеплителем», мм (по умолчанию 30 мм).
    /// Ограничивается сверху фактической суммарной толщиной утеплителя в <see cref="LayersBelow"/>.
    /// </summary>
    public double DualLayerTransitInsulAboveMm { get; init; } = 30.0;

    /// <summary>Создаёт стандартный пирог над межэтажным перекрытием (50 мм ЭППС + 45 мм стяжка).</summary>
    public static FhFloorPieSettings Default() => new();
}

/// <summary>
/// Настройки одного коллектора этажа (геометрия + температура + гидравлика арматуры).
/// </summary>
public sealed record FhCollectorSettings
{
    /// <summary>Уникальный идентификатор коллектора (<c>C1</c>, <c>C2</c>…).</summary>
    public string CollectorId { get; init; } = "C1";

    /// <summary>Читаемое имя шкафа для интерфейса.</summary>
    public string DisplayName { get; init; } = "Коллектор 1";

    /// <summary>Ключ помещения, в котором расположен шкаф.</summary>
    public string RoomId { get; init; } = string.Empty;

    /// <summary>Центр коллектора в мм (на стене или внутри комнаты).</summary>
    public FhPoint CenterPoint { get; init; } = new(0, 0);

    /// <summary>Ширина гребёнки (доступный створ подключения), мм.</summary>
    public double SpanMm { get; init; } = 1400.0;

    /// <summary>Шаг между соседними выводами (подача/обратка), мм.</summary>
    public double PortPitchMm { get; init; } = 50.0;

    /// <summary>Максимальное число контуров на данном коллекторе (по умолчанию 12; null — без ограничения).</summary>
    public int? MaxCircuits { get; init; } = 12;

    /// <summary>Опциональное направление выхода из шкафа (обязательно для внутреннего шкафа).</summary>
    public FhPoint? ForwardDir { get; init; }

    /// <summary>Температура подающего теплоносителя t₁, °C (по умолчанию 42 °C под смесительные клапаны 20–43 °C).</summary>
    public double SupplyTempC { get; init; } = 42.0;

    /// <summary>Расчётная температура обратки t₂, °C (задаёт целевой перепад ΔT = t₁ − t₂, по умолчанию 7 K).</summary>
    public double ReturnTempC { get; init; } = 35.0;

    /// <summary>Тип теплоносителя данного коллектора (вода или раствор пропилен-/этиленгликоля).</summary>
    public FhHeatCarrierType HeatCarrier { get; init; } = FhHeatCarrierType.Water;

    /// <summary>Пропускная способность Kv одного полностью открытого клапана/расходомера петли, м³/ч.</summary>
    public double LoopValveKv { get; init; } = 1.2;

    /// <summary>Пропускная способность Kv самого коллектора / узла подмеса на ветку (опционально, 0 — не учитывать).</summary>
    public double ManifoldBranchKv { get; init; } = 0.0;

    /// <summary>Необязательный <c>ElementId</c> существующего коллектора в модели Revit для автоподключения труб.</summary>
    public long? LinkedElementId { get; init; }

    /// <summary>Необязательный <c>UniqueId</c> существующего коллектора в модели Revit (резервная привязка).</summary>
    public string? LinkedUniqueId { get; init; }
}

/// <summary>
/// Инженерные настройки одного помещения (сохраняются в <c>ExtensibleStorage</c> проекта Revit).
/// </summary>
public sealed record FhRoomDesignSettings
{
    /// <summary>Включать ли собственный контур тёплого пола в этом помещении.</summary>
    public bool IsHeated { get; init; } = true;

    /// <summary>Отапливать ли помещение транзитами в однослойной схеме (для коридоров).</summary>
    public bool HeatByTransitsInSingleLayer { get; init; }

    /// <summary>Обогревать ли смежное листовое помещение продолжением контура родителя.</summary>
    public bool ContinueFromParentCircuit { get; init; }

    /// <summary>
    /// Опциональный RoomId конкретного смежного помещения-родителя (для проходных комнат с несколькими дверями;
    /// сохраняется в проекте, при поддержке ядра будет передан напрямую).
    /// </summary>
    public string? ContinueFromRoomId { get; init; }

    /// <summary>Режим задания теплопотерь (удельные Вт/м² или полные Вт).</summary>
    public FhHeatLossMode HeatLossMode { get; init; } = FhHeatLossMode.SpecificWPerM2;

    /// <summary>Величина теплопотерь в выбранных единицах (по умолчанию 80 Вт/м²).</summary>
    public double HeatLossValue { get; init; } = 80.0;

    /// <summary>Расчётная температура воздуха в помещении t⁺, °C.</summary>
    public double IndoorTempC { get; init; } = 20.0;

    /// <summary>Ключ выбранного чистового покрытия из <see cref="FhFloorCoveringCatalog"/>.</summary>
    public string CoveringPresetId { get; init; } = "ceramic_tile";

    /// <summary>Пользовательское сопротивление покрытия R_λ,B (если null — берётся из пресета).</summary>
    public double? CustomCoveringResistance { get; init; }

    /// <summary>Предельно допустимая средняя температура поверхности пола t_п.ср, °C (СП 60.13330.2020 п. 14.18: 29 °C постоянное / 31 °C временное; по оси трубы ≤ 35 °C).</summary>
    public double MaxSurfaceTempC { get; init; } = 29.0;

    /// <summary>Категория пребывания людей и микроклимата помещения по СП 60.13330.2020 и ГОСТ 30494-2011.</summary>
    public FhRoomOccupancyKind OccupancyKind { get; init; } = FhRoomOccupancyKind.Permanent;

    /// <summary>Шаг укладки трубы p, мм (используется при выключенном <see cref="AutoPitch"/>; варианты 100 / 150 / 200 / 250 / 300).</summary>
    public double PitchMm { get; init; } = 250.0;

    /// <summary>
    /// Автоматический подбор минимально необходимого шага трубы (250 → 200 → 150 → 100 мм) по теплотехнике
    /// с учётом покрытия, t_в, потерь, транзитов и пределов температуры поверхности пола.
    /// По умолчанию <c>false</c> для совместимости с сохранёнными проектами; для новых помещений включается классификатором.
    /// </summary>
    public bool AutoPitch { get; init; }

    /// <summary>Принудительное число контуров в помещении (null — автоподбор по MaxLoopLengthMm).</summary>
    public int? ForcedCircuitCount { get; init; }

    /// <summary>Пользовательские зоны без укладки тёплого пола (под кухней, шкафом, кроватью, ванной).</summary>
    public List<FhManualExclusionZone> ManualExclusions { get; init; } = new();

    /// <summary>Явная привязка помещения к коллектору (null — автораспределение).</summary>
    public string? CollectorId { get; init; }

    /// <summary>Режим укладки рантовых (краевых) зон помещения (<c>FM-04</c>).</summary>
    public FhPerimeterZoneMode PerimeterZoneMode { get; init; } = FhPerimeterZoneMode.AnisotropicSpiral;

    /// <summary>Подавать ли горячий теплоноситель сначала в рантовую зону у окна (EN 1264-3).</summary>
    public bool PerimeterSupplyFirst { get; init; } = true;

    /// <summary>Настроенные пользователем рантовые (краевые) зоны по индексам рёбер контура помещения.</summary>
    public List<FhEdgePerimeterZoneSetting> EdgePerimeterZones { get; init; } = new();
}

/// <summary>
/// Сохраняемая настройка рантовой (краевой) зоны для одного ребра контура помещения (<c>ExtensibleStorage</c>).
/// </summary>
public sealed record FhEdgePerimeterZoneSetting(
    int EdgeIndex,
    double WidthMm,
    double PitchMm = 100.0,
    FhPerimeterZoneMode? Mode = null,
    double? OuterOffsetMm = null);

/// <summary>
/// Полный сохраняемый профиль настроек тёплого пола конкретного проекта Revit (<c>ExtensibleStorage</c>).
/// </summary>
public sealed record FhProjectSettings
{
    /// <summary>Актуальная версия схемы сохранённых настроек проекта (v3: целевой профиль DualElbow без горизонтальных S-уток).</summary>
    public const int CurrentSchemaVersion = 3;

    /// <summary>Версия схемы настроек (v3: профиль DualElbow и гидравлическая балансировка Q8).</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Метод теплотехнического расчёта.</summary>
    public FhThermalMethod ThermalMethod { get; init; } = FhThermalMethod.ValtecAnalytical;

    /// <summary>Режим разводки на этаже (два слоя под утеплителем или один слой).</summary>
    public FhFloorRoutingMode RoutingMode { get; init; } = FhFloorRoutingMode.DualLayerSubSlab;

    /// <summary>Разнос отметок между транзитами и греющими контурами, мм (≥ 35 мм для ADSK).</summary>
    public double ElevationShiftMm { get; init; } = 100.0;

    /// <summary>Профиль геометрии S-смещений (по умолчанию DualElbow — два штатных отвода ≤ 45° без горизонтальных S-уток).</summary>
    public FhSBendProfile SBendProfile { get; init; } = FhSBendProfile.DualElbow;

    /// <summary>Автоматически продолжать контур родительской комнаты в смежное листовое помещение (по умолчанию выключено).</summary>
    public bool AllowAdjacentRoomContinuation { get; init; }

    /// <summary>Разрешать проходные отверстия (гильзы) в стене при переполнении дверного проёма.</summary>
    public bool AllowWallPenetrationFallback { get; init; } = true;

    /// <summary>Минимальный отступ центра отверстия от края стены/двери, мм.</summary>
    public double MinWallEdgeClearanceMm { get; init; } = 150.0;

    /// <summary>Минимальный шаг между отверстиями под сверло (вверх до G50), мм.</summary>
    public double WallPenetrationPitchMm { get; init; } = 75.0;

    /// <summary>Наружный диаметр трубы D_н, мм (16, 17 или 20).</summary>
    public double PipeOuterDiameterMm { get; init; } = 16.0;

    /// <summary>Толщина стенки трубы δ, мм (2.2 для Ø16×2.2, 2.0 для Ø17×2.0 или 2.8 для Ø20×2.8).</summary>
    public double PipeWallThicknessMm { get; init; } = 2.2;

    /// <summary>Теплопроводность стенки трубы λ_ст, Вт/(м·°C) (PEX ≈ 0.35…0.41).</summary>
    public double PipeLambda { get; init; } = 0.38;

    /// <summary>Эквивалентная шероховатость внутренней стенки трубы k, мм (PEX ≈ 0.007).</summary>
    public double PipeRoughnessMm { get; init; } = 0.007;

    /// <summary>Максимальная рекомендуемая длина одного контура, мм.</summary>
    public double MaxLoopLengthMm { get; init; } = 100_000.0;

    /// <summary>Учитывать ли гидравлическое ограничение ΔP петли при автоматическом делении контуров (<c>min(L_max, L(ΔP_max))</c>).</summary>
    public bool LimitLoopByPressureDrop { get; init; } = true;

    /// <summary>Максимально допустимые потери давления на одну петлю, кПа (типовой лимит при насосе 25 кПа и 5 кПа на коллектор — 20 кПа).</summary>
    public double MaxLoopPressureDropKpa { get; init; } = 20.0;

    /// <summary>Режим гибки трубы (Manual5d = 5·d, Jig3d = 3·d).</summary>
    public FhBendMode BendMode { get; init; } = FhBendMode.Manual5d;

    /// <summary>Имя типа трубопроводов Revit (пустая строка = автосоздание/использование <c>SmartCon_ТП_PEX</c>).</summary>
    public string PipeTypeName { get; init; } = string.Empty;

    /// <summary>Имя типа трубопроводной системы подачи Revit (пустая строка = автоподбор или создание <c>SupplyHydronic</c>).</summary>
    public string PipingSystemTypeName { get; init; } = string.Empty;

    /// <summary>
    /// Имя типа трубопроводной системы обратки Revit (пустая строка = автоподбор или создание <c>ReturnHydronic</c>;
    /// специальное значение <c>"__SAME__"</c> = использовать ту же систему, что и для подачи).
    /// </summary>
    public string ReturnPipingSystemTypeName { get; init; } = string.Empty;

    /// <summary>Подтвердил ли пользователь настройки типов труб и систем Revit хотя бы один раз для данного проекта.</summary>
    public bool RevitPipingConfigured { get; init; }

    /// <summary>Отметка оси верхнего контура от уровня, мм.</summary>
    public double ElevationOffsetMm { get; init; } = 50.0;

    /// <summary>Общий пирог пола этажа.</summary>
    public FhFloorPieSettings Pie { get; init; } = FhFloorPieSettings.Default();

    /// <summary>Список коллекторов этажа (1…N).</summary>
    public List<FhCollectorSettings> Collectors { get; init; } = new();

    /// <summary>Инженерные настройки по стабильному <c>RoomId</c>.</summary>
    public Dictionary<string, FhRoomDesignSettings> Rooms { get; init; } = new();

    /// <summary>Список идентификаторов элементов (Room/Space), сохранённых с последним набором.</summary>
    public List<long> SelectedElementIds { get; init; } = new();

    /// <summary>Тип выбранных элементов (<see cref="FhSpatialKind.Room"/> или <see cref="FhSpatialKind.Space"/>).</summary>
    public FhSpatialKind SpatialKind { get; init; } = FhSpatialKind.Room;
}

/// <summary>
/// Каталог типовых чистовых покрытий пола (справочные R_λ,B по EN 1264 / Valtec).
/// </summary>
public static class FhFloorCoveringCatalog
{
    /// <summary>Стандартные пресеты покрытий для выпадающего списка UI и расчётов.</summary>
    public static readonly IReadOnlyList<FhFloorCoveringPreset> Presets = new[]
    {
        new FhFloorCoveringPreset("none", "Без покрытия (стяжка)", 0.000, 29.0),
        new FhFloorCoveringPreset("ceramic_tile", "Керамическая плитка / керамогранит", 0.010, 31.0),
        new FhFloorCoveringPreset("natural_stone", "Натуральный камень / мрамор", 0.008, 31.0),
        new FhFloorCoveringPreset("vinyl_lvt", "Винил / кварцвинил (LVT, 4–5 мм)", 0.025, 27.0),
        new FhFloorCoveringPreset("linoleum", "Линолеум коммерческий / бытовой", 0.030, 27.0),
        new FhFloorCoveringPreset("laminate", "Ламинат (8 мм + подложка 2 мм)", 0.095, 27.0),
        new FhFloorCoveringPreset("parquet", "Паркетная доска (14 мм + подложка)", 0.125, 27.0),
        new FhFloorCoveringPreset("carpet_thin", "Ковролин тонкий / плотный", 0.150, 26.0)
    };

    /// <summary>Находит пресет по ключу или возвращает керамическую плитку по умолчанию.</summary>
    public static FhFloorCoveringPreset GetOrDefault(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            for (var i = 0; i < Presets.Count; i++)
            {
                if (string.Equals(Presets[i].Id, id, StringComparison.OrdinalIgnoreCase))
                    return Presets[i];
            }
        }
        return Presets[1];
    }
}

/// <summary>
/// Результат теплотехнического расчёта одного помещения (по Valtec 6.2 или 6.3).
/// </summary>
public sealed record FhRoomThermalResult
{
    /// <summary>Ключ помещения.</summary>
    public string RoomId { get; init; } = string.Empty;

    /// <summary>Отапливаемая площадь помещения, м².</summary>
    public double AreaM2 { get; init; }

    /// <summary>Требуемые полные теплопотери помещения Q_тр, Вт.</summary>
    public double RequiredHeatWatts { get; init; }

    /// <summary>Требуемый удельный тепловой поток вверх q⁺_тр, Вт/м².</summary>
    public double RequiredSpecificWPerM2 { get; init; }

    /// <summary>Фактический удельный тепловой поток вверх q⁺ при текущей температуре коллектора, Вт/м².</summary>
    public double ActualUpwardWPerM2 { get; init; }

    /// <summary>Удельный тепловой поток вниз (потери под трубой) q⁻, Вт/м².</summary>
    public double DownwardLossWPerM2 { get; init; }

    /// <summary>Суммарная мощность вверх Q⁺ = q⁺ · A, Вт.</summary>
    public double ActualUpwardWatts { get; init; }

    /// <summary>Суммарные потери вниз Q⁻ = q⁻ · A, Вт.</summary>
    public double DownwardLossWatts { get; init; }

    /// <summary>Требуемая средняя температура теплоносителя t₀ для покрытия теплопотерь, °C.</summary>
    public double RequiredFluidAvgTempC { get; init; }

    /// <summary>Принятая средняя температура теплоносителя коллектора t_m, °C.</summary>
    public double CollectorFluidAvgTempC { get; init; }

    /// <summary>Температура стенки трубы t_c, °C.</summary>
    public double PipeWallTempC { get; init; }

    /// <summary>Температура поверхности пола над трубой (максимальная) t_п.max, °C.</summary>
    public double FloorMaxTempC { get; init; }

    /// <summary>Средняя температура поверхности пола t_п.ср, °C.</summary>
    public double FloorAvgTempC { get; init; }

    /// <summary>Температура поверхности пола между соседними трубами (минимальная) t_п.min, °C.</summary>
    public double FloorMinTempC { get; init; }

    /// <summary>Термическое сопротивление слоёв над трубой R⁺, м²·°C/Вт.</summary>
    public double ResistanceUp { get; init; }

    /// <summary>Термическое сопротивление слоёв под трубой R⁻, м²·°C/Вт.</summary>
    public double ResistanceDown { get; init; }

    /// <summary>Покрывает ли пол требуемые теплопотери при текущей температуре коллектора.</summary>
    public bool CoversHeatLoss { get; init; }

    /// <summary>Превышает ли максимальная/средняя температура пола заданный предел t_п.max.</summary>
    public bool ExceedsMaxSurfaceTemp { get; init; }

    /// <summary>Превышает ли температура поверхности пола по оси трубы предел 35 °C (СП 60.13330.2020, п. 14.18).</summary>
    public bool ExceedsPipeAxisTemp { get; init; }

    /// <summary>Фактический шаг укладки трубы, применённый в расчёте (подобранный автоматически или заданный вручную), мм.</summary>
    public double SelectedPitchMm { get; init; }

    /// <summary>Предупреждение о необходимости краевой зоны (Valtec 6.4) или выходе за область применимости.</summary>
    public string? Note { get; init; }

    /// <summary>Имеет ли помещение собственный греющий контур (<c>false</c> для проходных коридоров, греемых только транзитами).</summary>
    public bool IsHeated { get; init; } = true;

    /// <summary>Площадь пола комнаты, занятая пучками транзитов в однослойной разводке, м².</summary>
    public double TransitAreaM2 { get; init; }

    /// <summary>Эффективная площадь пола под собственными греющими контурами (<c>AreaM2 − TransitAreaM2</c>), м².</summary>
    public double EffectiveHeatedAreaM2 { get; init; }

    /// <summary>Теплоотдача проходящих через помещение транзитов вверх в это помещение, Вт.</summary>
    public double TransitHeatGainUpWatts { get; init; }

    /// <summary>Суммарная длина транзитных труб, проходящих через данное помещение, м.</summary>
    public double TransitPipeLengthInRoomM { get; init; }

    /// <summary>Расчётная температура поверхности пола над пучком транзитов, °C (0 — если транзитов нет).</summary>
    public double TransitFloorMaxTempC { get; init; }

    /// <summary>Остывание теплоносителя в подающем транзите до входа в помещение Δt_под, °C.</summary>
    public double TransitSupplyCoolingC { get; init; }

    /// <summary>Фактическая температура подачи на входе в греющий контур помещения (t₁ − Δt_под), °C.</summary>
    public double EffectiveSupplyTempC { get; init; }

    /// <summary>Суммарная фактическая теплоотдача вверх (собственный контур + проходящие транзиты), Вт.</summary>
    public double TotalActualUpwardWatts { get; init; }

    /// <summary>
    /// Расчётная тепловая нагрузка собственных контуров помещения для гидравлики (вверх + вниз), Вт.
    /// <c>null</c> — результат получен без транзитного движка (обратная совместимость упрощённых расчётов).
    /// </summary>
    public double? OwnLoopsDesignHeatWatts { get; init; }

    /// <summary>Теплопотери одного контура в его собственных внешних транзитах (подача + обратка), Вт.</summary>
    public double ExternalTransitLossPerLoopWatts { get; init; }

    /// <summary>Признак локального перегрева над пучком транзитов или перетопа помещения транзитами.</summary>
    public bool TransitOverheatWarning { get; init; }

    /// <summary>Площадь рантовой (краевой) зоны помещения A_R, м² (EN 1264-3).</summary>
    public double? PerimeterZoneAreaM2 { get; init; }

    /// <summary>Площадь основной зоны помещения A_A, м² (EN 1264-3).</summary>
    public double? CoreZoneAreaM2 { get; init; }

    /// <summary>Фактический шаг укладки трубы в рантовой зоне, мм.</summary>
    public double? PerimeterZonePitchMm { get; init; }

    /// <summary>Средняя температура поверхности пола в рантовой зоне, °C (допуск EN 1264-3 ≤ 35 °C).</summary>
    public double? PerimeterZoneFloorAvgTempC { get; init; }

    /// <summary>Удельная теплоотдача вверх в рантовой зоне q_R⁺, Вт/м².</summary>
    public double? PerimeterZoneUpwardWPerM2 { get; init; }
}

/// <summary>
/// Детализированный гидравлический расчёт одного контура (линейные + все местные сопротивления + клапан).
/// </summary>
public sealed record FhDetailedCircuitHydraulics
{
    /// <summary>Идентификатор коллектора.</summary>
    public string CollectorId { get; init; } = "C1";

    /// <summary>Ключ помещения.</summary>
    public string RoomId { get; init; } = string.Empty;

    /// <summary>Номер контура в помещении.</summary>
    public int CircuitIndex { get; init; }

    /// <summary>Длина прямых участков труб, м.</summary>
    public double StraightPipeLengthM { get; init; }

    /// <summary>Длина дуг отводов (по формуле ADSK: 2πR·α/360°), м.</summary>
    public double ElbowsLengthM { get; init; }

    /// <summary>Длина U-калачей (по формуле ADSK: π·B/2), м.</summary>
    public double UTurnsLengthM { get; init; }

    /// <summary>Длина плоских S-уток (по формуле ADSK: L/2 + B/2 + π·B/4), м.</summary>
    public double SBendsLengthM { get; init; }

    /// <summary>Длина вертикальных S-уток переходов ΔZ, м.</summary>
    public double VerticalSBendsLengthM { get; init; }

    /// <summary>Полная расчётная длина контура (с учётом всех фитингов), м.</summary>
    public double TotalLengthM { get; init; }

    /// <summary>Количество стандартных отводов.</summary>
    public int ElbowCount { get; init; }

    /// <summary>Количество U-калачей 180°.</summary>
    public int UTurnCount { get; init; }

    /// <summary>Количество плоских S-уток.</summary>
    public int PlanSBendCount { get; init; }

    /// <summary>Количество вертикальных S-уток ΔZ.</summary>
    public int VerticalSBendCount { get; init; }

    /// <summary>Тепловая нагрузка контура (вверх + вниз), Вт.</summary>
    public double HeatLoadWatts { get; init; }

    /// <summary>Перепад температур подача−обратка ΔT, °C.</summary>
    public double DeltaTC { get; init; }

    /// <summary>Массовый расход теплоносителя, кг/ч.</summary>
    public double MassFlowKgH { get; init; }

    /// <summary>Объёмный расход теплоносителя, л/мин.</summary>
    public double FlowRateLpm { get; init; }

    /// <summary>Скорость воды во внутреннем сечении трубы, м/с.</summary>
    public double VelocityMs { get; init; }

    /// <summary>Число Рейнольдса Re.</summary>
    public double Reynolds { get; init; }

    /// <summary>Режим течения (Ламинарный / Переходный / Турбулентный).</summary>
    public string FlowRegime { get; init; } = string.Empty;

    /// <summary>Коэффициент трения Дарси λ.</summary>
    public double FrictionFactor { get; init; }

    /// <summary>Удельные линейные потери давления R, Па/м.</summary>
    public double LinearLossPaPerM { get; init; }

    /// <summary>Суммарные линейные потери по длине контура ΔP_лин, кПа.</summary>
    public double LinearPressureDropKpa { get; init; }

    /// <summary>Суммарный коэффициент местных сопротивлений Σζ всех фитингов контура.</summary>
    public double SumZeta { get; init; }

    /// <summary>Местные потери давления на отводах и калачах ΔP_мест, кПа.</summary>
    public double LocalPressureDropKpa { get; init; }

    /// <summary>Потери давления на открытом клапане/расходомере коллектора ΔP_клап, кПа.</summary>
    public double ValvePressureDropKpa { get; init; }

    /// <summary>Полные потери давления контура ΔP_общ, кПа.</summary>
    public double TotalPressureDropKpa { get; init; }

    /// <summary>Признак самого нагруженного (диктующего) контура своего коллектора.</summary>
    public bool IsCriticalCircuit { get; init; }

    /// <summary>Дополнительное дросселирование для балансировки до диктующего контура, кПа.</summary>
    public double BalancingDropKpa { get; init; }

    /// <summary>Требуемый коэффициент пропускной способности Kv преднастройки для балансировки, м³/ч.</summary>
    public double RecommendedKv { get; init; }

    /// <summary>Признак превышения рекомендуемой скорости воды (&gt; 0.8 м/с).</summary>
    public bool VelocityWarning { get; init; }

    /// <summary>Длина участка контура в рантовой (краевой) зоне, м (EN 1264-3).</summary>
    public double? PerimeterZoneLengthM { get; init; }

    /// <summary>Площадь рантовой (краевой) зоны, обслуживаемая контуром, м² (EN 1264-3).</summary>
    public double? PerimeterZoneAreaM2 { get; init; }

    /// <summary>Длина участка контура в основной зоне, м (EN 1264-3).</summary>
    public double? CoreZoneLengthM { get; init; }

    /// <summary>Площадь основной зоны, обслуживаемая контуром, м² (EN 1264-3).</summary>
    public double? CoreZoneAreaM2 { get; init; }
}
