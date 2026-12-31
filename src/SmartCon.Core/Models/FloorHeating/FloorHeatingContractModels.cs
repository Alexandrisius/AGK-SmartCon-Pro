using System.Text.Json.Serialization;

namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Точка в 2D-пространстве помещения или этажа (мм, правая декартова СК: X вправо, Y вверх — 1-в-1 с Revit).
/// </summary>
public readonly record struct FhPoint(double X, double Y)
{
    /// <summary>Вычисляет евклидово расстояние до другой точки в миллиметрах.</summary>
    public double DistanceTo(FhPoint other)
    {
        var dx = X - other.X;
        var dy = Y - other.Y;
        return System.Math.Sqrt(dx * dx + dy * dy);
    }
}

/// <summary>
/// Замкнутый простой полигон в миллиметрах без повторения первой точки в конце.
/// </summary>
public sealed record FhContour(IReadOnlyList<FhPoint> Points);

/// <summary>
/// Режим укладки трубы в рантовой (краевой) зоне у наружной стены или окна (<c>FM-04</c>).
/// Числовые значения строго соответствуют <c>PerimeterZoneMode</c> нативного ядра.
/// </summary>
public enum FhPerimeterZoneMode
{
    /// <summary>Анизотропная улитка — единый контур с плавным сгущением шага у окна.</summary>
    AnisotropicSpiral = 0,

    /// <summary>Змейка + улитка (EN 1264) — горячая подача сначала змейкой у окна, затем улитка в центре.</summary>
    IntegratedMeander = 1,

    /// <summary>Отдельный контур — выделенный рантовый контур и основные контуры центра.</summary>
    SeparateCircuit = 2
}

/// <summary>
/// Спецификация рантовой (краевой) зоны для конкретного ребра границы помещения (<c>FM-04</c>).
/// </summary>
public sealed record FhEdgePerimeterZoneSpec(
    double WidthMm,
    double PitchMm,
    FhPerimeterZoneMode? Mode = null,
    double? OuterOffsetMm = null);

/// <summary>
/// Геометрия вычисленной ядром рантовой (краевой) зоны с 45°-стыками на смежных углах (<c>FM-04</c>).
/// </summary>
public sealed record FhPerimeterZoneGeometry(
    IReadOnlyList<int> EdgeIds,
    FhContour Polygon,
    IReadOnlyList<FhContour>? Holes,
    double WidthMm,
    double PitchMm,
    double AreaM2,
    FhPerimeterZoneMode Mode);

/// <summary>
/// Метаданные ребра контура (признак наружной стены, индивидуальный отступ, виртуальный разрез, рантовая зона).
/// </summary>
public sealed record FhEdgeMeta(
    int SourceEdgeId,
    bool IsExteriorWall = false,
    double? OverrideOffsetMm = null,
    bool IsVirtualCut = false,
    string? ThermalZoneTag = null,
    FhEdgePerimeterZoneSpec? PerimeterZone = null);

/// <summary>
/// Тип внутреннего выреза (препятствия) в помещении.
/// </summary>
public enum FhHoleKind
{
    /// <summary>Строительная колонна или шахта (граница помещения в Revit).</summary>
    StructuralColumn = 0,

    /// <summary>Пользовательский 2D-вырез «без тёплого пола» (кухня, шкаф, кровать).</summary>
    UserExclusion = 1,

    /// <summary>Предвырезанный транзитный канал других комнат в однослойной схеме.</summary>
    TransitChannel = 2
}

/// <summary>
/// Настройки тёплой полосы вдоль наружной стены позади зоны исключения.
/// </summary>
public sealed record FhWarmPerimeterBandOptions(
    bool Enabled = false,
    int PipeCount = 2,
    double? ExclusionOffsetMm = null,
    double? CustomBandWidthMm = null);

/// <summary>
/// Внутреннее препятствие или зона исключения помещения.
/// </summary>
public sealed record FhHole(
    string Id,
    FhContour Contour,
    FhHoleKind Kind,
    IReadOnlyList<FhEdgeMeta>? Edges = null,
    FhWarmPerimeterBandOptions? WarmPerimeterBand = null);

/// <summary>
/// Направление закрутки бифилярной улитки.
/// </summary>
public enum FhWinding
{
    /// <summary>По часовой стрелке.</summary>
    Clockwise = -1,

    /// <summary>Против часовой стрелки.</summary>
    CounterClockwise = 1
}

/// <summary>
/// Режим гибки трубы, определяющий минимально допустимый радиус <c>R_min</c>.
/// </summary>
public enum FhBendMode
{
    /// <summary>3×d (с кондуктором / фиксатором поворота).</summary>
    Jig3d = 0,

    /// <summary>5×d (стандарт ручной гибки без инструмента, по умолчанию).</summary>
    Manual5d = 1,

    /// <summary>Пользовательский минимальный радиус гибки.</summary>
    Custom = 2
}

/// <summary>
/// Схема укладки трубы в помещении.
/// </summary>
public enum FhLayoutPattern
{
    /// <summary>Классическая строительная «улитка» (бифилярный меандр).</summary>
    Snail = 0,

    /// <summary>Одинарная змейка (задел для узких полос и рантовых зон).</summary>
    Serpentine = 1,

    /// <summary>Двойная змейка (задел для рантовых зон с повышенной теплоотдачей).</summary>
    DoubleSerpentine = 2
}

/// <summary>
/// Входной створ коллектора или дверного проёма на границе помещения.
/// </summary>
public sealed record FhEntryPortal(
    FhPoint CenterPoint,
    int? PreferredEdgeId = null,
    double? SpanStartMm = null,
    double? SpanEndMm = null,
    double? PortPitchMm = null,
    double OuterLeadDepthMm = 150.0,
    IReadOnlyList<double>? ExternalTransitLengthsMm = null);

/// <summary>
/// Профиль генерации S-связок («уток»).
/// Числовые значения строго соответствуют <c>SBendProfile</c> ядра.
/// </summary>
public enum FhSBendProfile
{
    /// <summary>Плавные S-утки с минимальным радиусом гибки (для обратной совместимости).</summary>
    SmoothMinRadius = 0,

    /// <summary>Квадратные 90°-утки <c>L = B &gt;= 35 мм</c> под стандартное семейство <c>ADSK_Пресс-фитинг ПЭ_S-утка</c>.</summary>
    AdskEqualLength90 = 1,

    /// <summary>
    /// Целевой профиль без горизонтальных S-уток: два штатных отвода <c>CornerFillet</c> (≤ 45°, <c>R = R_min</c>)
    /// и чистая прямая труба между ними (цель 20 мм, допустимый минимум для единичного тесного узла 12–14 мм).
    /// </summary>
    DualElbow = 2
}

/// <summary>
/// Критерий выравнивания (балансировки) контуров внутри одного помещения (<c>Q8</c>).
/// Числовые значения строго соответствуют <c>CircuitBalanceMode</c> ядра.
/// </summary>
public enum FhCircuitBalanceMode
{
    /// <summary>Классическая балансировка по полной геометрической длине трубы <c>L_акт + L_транз</c>.</summary>
    GeometricLength = 0,

    /// <summary>Балансировка по полной эквивалентной гидравлической длине <c>L_hyd = L_трубы + Σ L_eq(θ)</c>.</summary>
    HydraulicLength = 1,

    /// <summary>
    /// Балансировка по прокси перепада давления <c>ΔP_i ∝ L_hyd,i · G_i²</c>, где расход контура
    /// пропорционален его греющей длине в комнате <c>G_i ∝ L_акт,i + L_транз_внутр,i</c>.
    /// </summary>
    PressureDropProxy = 2
}

/// <summary>
/// Инженерные параметры генерации раскладки водяного тёплого пола (синхронизировано с v2.6 ядра).
/// </summary>
public sealed record FhLayoutParams
{
    /// <summary>Шаг укладки между соседними трубами, мм.</summary>
    public double PitchMm { get; init; } = 150;

    /// <summary>Направление закрутки улитки.</summary>
    public FhWinding Direction { get; init; } = FhWinding.CounterClockwise;

    /// <summary>Наружный диаметр трубы, мм (обычно 16 или 20).</summary>
    public double PipeOuterDiameterMm { get; init; } = 16;

    /// <summary>Режим гибки трубы.</summary>
    public FhBendMode BendMode { get; init; } = FhBendMode.Manual5d;

    /// <summary>Явный минимальный радиус гибки при <see cref="FhBendMode.Custom"/>, мм.</summary>
    public double? CustomMinBendRadiusMm { get; init; }

    /// <summary>Строительная сетка выравнивания на ортогональных гранях, мм.</summary>
    public double? SnapGridMm { get; init; } = 50;

    /// <summary>Единый якорь ортогональной сетки, мм.</summary>
    public FhPoint? GridOrigin { get; init; }

    /// <summary>Базовый отступ от наружных стен, мм (null = авто).</summary>
    public double? DefaultExteriorWallOffsetMm { get; init; }

    /// <summary>Базовый отступ от внутренних перегородок, мм (null = авто).</summary>
    public double? DefaultInteriorWallOffsetMm { get; init; }

    /// <summary>Отступ от препятствий/зон исключения, мм (null = авто).</summary>
    public double? DefaultHoleOffsetMm { get; init; }

    /// <summary>Минимальный локальный шаг в плотных транзитных пучках, мм (null = авто).</summary>
    public double? MinTransitPitchMm { get; init; }

    /// <summary>Максимальная полная длина одного контура, мм.</summary>
    public double MaxLoopLengthMm { get; init; } = 100_000;

    /// <summary>Явное число контуров помещения, заданное проектировщиком (null = автоподбор).</summary>
    public int? ForcedCircuitCount { get; init; }

    /// <summary>Целевой разброс длин контуров при авторазбиении, %.</summary>
    public double TargetLengthSpreadPct { get; init; } = 2.0;

    /// <summary>Максимально допустимый разброс длин контуров, % (null = без ограничения).</summary>
    public double? MaxAllowedSpreadPct { get; init; } = 5.0;

    /// <summary>Базовый допустимый диаметр пустого окна в центре помещения, мм.</summary>
    public double MaxCenterGapMm { get; init; } = 350;

    /// <summary>Включает адаптивное уплотнение крупных пустот.</summary>
    public bool EnableAdaptiveInfill { get; init; } = true;

    /// <summary>Базовая длина внешнего транзита от коллектора до двери, мм.</summary>
    public double ExternalTransitLengthMm { get; init; } = 0;

    /// <summary>Схема укладки трубы.</summary>
    public FhLayoutPattern Pattern { get; init; } = FhLayoutPattern.Snail;

    /// <summary>Целевой предел соотношения сторон одной карты стяжки/контура.</summary>
    public double MaxZoneAspectRatio { get; init; } = 2.5;

    /// <summary>Включает мягкий фоллбэк «комфортная U-петля» для мини-санузлов.</summary>
    public bool EnableComfortLoopFallback { get; init; } = true;

    /// <summary>Разрешает внутреннее распараллеливание подзон в ядре.</summary>
    public bool AllowInternalParallelism { get; init; } = true;

    /// <summary>Предпочитать симметричную 3-дуговую омегу с компланарными портами под U-семейство Revit.</summary>
    public bool PreferSymmetricUTurns { get; init; } = true;

    /// <summary>Включает локальное выравнивание асимметричных центральных разворотов на сетке G50.</summary>
    public bool BalanceCenterUTurns { get; init; } = true;

    /// <summary>Профиль генерации S-связок («уток»).</summary>
    public FhSBendProfile SBendProfile { get; init; } = FhSBendProfile.SmoothMinRadius;

    /// <summary>Эквивалентная длина одного отвода 45° для гидравлической балансировки (мм; <c>null</c> = выключено).</summary>
    public double? Elbow45EqLengthMm { get; init; }

    /// <summary>Эквивалентная длина одного отвода 90° для гидравлической балансировки (мм; <c>null</c> = выключено).</summary>
    public double? Elbow90EqLengthMm { get; init; }

    /// <summary>Эквивалентная длина одного U-калача 180° для гидравлической балансировки (мм; <c>null</c> = выключено).</summary>
    public double? UTurn180EqLengthMm { get; init; }

    /// <summary>
    /// Режим балансировки контуров помещения (при <c>null</c> и заданных <c>*EqLengthMm</c>
    /// ядро автоматически выбирает <see cref="FhCircuitBalanceMode.PressureDropProxy"/>).
    /// </summary>
    public FhCircuitBalanceMode? BalanceMode { get; init; }

    /// <summary>Режим укладки рантовых (краевых) зон помещения (<c>null</c> = по умолчанию <see cref="FhPerimeterZoneMode.AnisotropicSpiral"/>).</summary>
    public FhPerimeterZoneMode? PerimeterZoneMode { get; init; }

    /// <summary>Подавать горячий теплоноситель сначала в рантовую зону у окна (EN 1264-3; по умолчанию <c>true</c>).</summary>
    public bool? PerimeterSupplyFirst { get; init; }

    /// <summary>Предпочтительная ориентация деформационных швов многоконтурного помещения (<c>CORE-02</c>; <c>null</c> = авто).</summary>
    public FhZoneSplitOrientation? SplitOrientation { get; init; }
}

/// <summary>
/// Назначение участка трассы внутри помещения.
/// </summary>
public enum FhBranchRole
{
    /// <summary>Внутрикомнатный подающий транзит до подзоны.</summary>
    TransitSupply = 0,

    /// <summary>Активная подающая ветвь улитки.</summary>
    LoopSupply = 1,

    /// <summary>Центральный разворот (U-turn / капля / омега-петля).</summary>
    CenterTurn = 2,

    /// <summary>Активная обратная ветвь улитки.</summary>
    LoopReturn = 3,

    /// <summary>Внутрикомнатный обратный транзит от подзоны.</summary>
    TransitReturn = 4
}

/// <summary>
/// Семантическая классификация дуги для жёсткой сборки в фитинги и семейства Revit.
/// </summary>
public enum FhArcKind
{
    /// <summary>Штатное скругление угла трассы (Pipe + NewElbowFitting).</summary>
    CornerFillet = 0,

    /// <summary>Слитый 180°-разворот из двух соосных 90°-дуг.</summary>
    U180Turn = 1,

    /// <summary>Основная разворотная дуга односторонней 2-дуговой «капли».</summary>
    DropHead = 2,

    /// <summary>Переходная дуга односторонней 2-дуговой «капли».</summary>
    DropTail = 3,

    /// <summary>Входная/выходная дуга симметричной 3-дуговой омега-петли.</summary>
    OmegaLead = 4,

    /// <summary>Центральная головная дуга симметричной 3-дуговой омега-петли.</summary>
    OmegaHead = 5,

    /// <summary>Первая дуга жёсткой S-связки («утки»).</summary>
    SBendFirst = 6,

    /// <summary>Вторая дуга жёсткой S-связки («утки»).</summary>
    SBendSecond = 7,

    /// <summary>Дуга вдоль криволинейной стены.</summary>
    CurvedWall = 8
}

/// <summary>
/// Базовый аналитический C1-примитив маршрута трубы (JSON-дискриминатор <c>"kind": "line" | "arc"</c>).
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(FhLineSegment), "line")]
[JsonDerivedType(typeof(FhCircularArc), "arc")]
public abstract record FhPathPrimitive(FhBranchRole Role)
{
    /// <summary>Начальная точка примитива в миллиметрах.</summary>
    [JsonIgnore]
    public abstract FhPoint Start { get; }

    /// <summary>Конечная точка примитива в миллиметрах.</summary>
    [JsonIgnore]
    public abstract FhPoint End { get; }

    /// <summary>Точная аналитическая длина примитива в миллиметрах.</summary>
    [JsonIgnore]
    public abstract double LengthMm { get; }

    /// <summary>Единичный вектор касательной в начальной точке.</summary>
    [JsonIgnore]
    public abstract FhPoint StartTangent { get; }

    /// <summary>Единичный вектор касательной в конечной точке.</summary>
    [JsonIgnore]
    public abstract FhPoint EndTangent { get; }
}

/// <summary>
/// Прямолинейный участок трубы (мм).
/// </summary>
public sealed record FhLineSegment(
    FhPoint StartPoint,
    FhPoint EndPoint,
    FhBranchRole Role,
    int? SourceEdgeId = null) : FhPathPrimitive(Role)
{
    /// <inheritdoc />
    [JsonIgnore]
    public override FhPoint Start => StartPoint;

    /// <inheritdoc />
    [JsonIgnore]
    public override FhPoint End => EndPoint;

    /// <inheritdoc />
    [JsonIgnore]
    public override double LengthMm => StartPoint.DistanceTo(EndPoint);

    /// <inheritdoc />
    [JsonIgnore]
    public override FhPoint StartTangent
    {
        get
        {
            var dx = EndPoint.X - StartPoint.X;
            var dy = EndPoint.Y - StartPoint.Y;
            var len = System.Math.Sqrt(dx * dx + dy * dy);
            return len > 1e-12 ? new FhPoint(dx / len, dy / len) : new FhPoint(1.0, 0.0);
        }
    }

    /// <inheritdoc />
    [JsonIgnore]
    public override FhPoint EndTangent => StartTangent;
}

/// <summary>
/// Круговая дуга скругления, калача или S-связки.
/// Свойство <see cref="ArcKind"/> обязательно сериализуется под именем <c>"arcKind"</c>,
/// так как ключ <c>"kind"</c> занят полиморфным дискриминатором <see cref="FhPathPrimitive"/>.
/// </summary>
public sealed record FhCircularArc(
    FhPoint Center,
    double RadiusMm,
    double StartAngleRad,
    double SweepAngleRad,
    FhBranchRole Role,
    bool IsOmegaOrS = false,
    bool IsRadiusViolation = false,
    [property: JsonPropertyName("arcKind")] FhArcKind ArcKind = FhArcKind.CornerFillet,
    int? SpecialGroupId = null,
    FhPoint? VirtualCorner = null) : FhPathPrimitive(Role)
{
    /// <summary>Конечный угол дуги в радианах.</summary>
    [JsonIgnore]
    public double EndAngleRad => StartAngleRad + SweepAngleRad;

    /// <inheritdoc />
    [JsonIgnore]
    public override FhPoint Start => PointAtAngle(StartAngleRad);

    /// <inheritdoc />
    [JsonIgnore]
    public override FhPoint End => PointAtAngle(EndAngleRad);

    /// <inheritdoc />
    [JsonIgnore]
    public override double LengthMm => System.Math.Abs(SweepAngleRad) * RadiusMm;

    /// <inheritdoc />
    [JsonIgnore]
    public override FhPoint StartTangent => TangentAtAngle(StartAngleRad);

    /// <inheritdoc />
    [JsonIgnore]
    public override FhPoint EndTangent => TangentAtAngle(EndAngleRad);

    /// <summary>Вычисляет точку на дуге для заданного угла в радианах.</summary>
    public FhPoint PointAtAngle(double angleRad) => new(
        Center.X + RadiusMm * System.Math.Cos(angleRad),
        Center.Y + RadiusMm * System.Math.Sin(angleRad));

    /// <summary>Вычисляет единичную касательную на дуге с учётом направления обхода.</summary>
    public FhPoint TangentAtAngle(double angleRad)
    {
        var sign = SweepAngleRad >= 0.0 ? 1.0 : -1.0;
        return new FhPoint(-sign * System.Math.Sin(angleRad), sign * System.Math.Cos(angleRad));
    }
}

/// <summary>
/// Поконтурная гидравлическая сводка для будущего расчёта потерь давления ΔP и расходомеров.
/// </summary>
public sealed record FhCircuitHydraulics(
    double TotalTurnAngleDeg,
    int Bend90Count,
    int OmegaOrSBendCount,
    double MinBendRadiusMm);

/// <summary>
/// Геометрический тип 180°-разворота (калача) для выбора способа жёсткой сборки в Revit.
/// </summary>
public enum FhUTurnSlotKind
{
    /// <summary>Чистая 180°-полуокружность (коннекторы в одной плоскости).</summary>
    PlainU180 = 0,

    /// <summary>Симметричная 3-дуговая омега-петля (коннекторы в одной плоскости).</summary>
    SymmetricOmega = 1,

    /// <summary>Пара сонаправленных 90°-дуг с короткой перемычкой (200/250 мм).</summary>
    Twin90Bridge = 2,

    /// <summary>Резервная односторонняя 2-дуговая «капля» (некомпланарные порты).</summary>
    AsymmetricDrop = 3
}

/// <summary>
/// Посадочное место 180°-разворота (калача) для вставки параметрического U-семейства в Revit.
/// </summary>
public sealed record FhUTurnSlot(
    int SlotIndex,
    FhUTurnSlotKind Kind,
    int StartPrimitiveIndex,
    int EndPrimitiveIndex,
    FhPoint PortIn,
    FhPoint PortOut,
    FhPoint InsertPoint,
    FhPoint ForwardDir,
    double RotationRad,
    double SpanMm,
    int NominalPitchMm,
    double DepthMm,
    double BendRadiusMm,
    double AnalyticalLengthMm,
    bool IsCoplanarPorts,
    bool IsCenterTurn,
    int? SpecialGroupId = null);

/// <summary>
/// Посадочное место жёсткой S-связки («утки») в плане или в вертикальной плоскости перехода.
/// </summary>
public sealed record FhSBendSlot(
    int SlotIndex,
    int StartPrimitiveIndex,
    int EndPrimitiveIndex,
    FhPoint PortIn,
    FhPoint PortOut,
    FhPoint InsertPoint,
    FhPoint ForwardDir,
    double RotationRad,
    double AxialLengthMm,
    double LateralOffsetMm,
    int NominalOffsetMm,
    int OffsetSign,
    double BendRadiusMm,
    double ArcSweepDeg,
    double AnalyticalLengthMm,
    bool HasStraightPipes,
    int? SpecialGroupId = null);

/// <summary>
/// Запрос на генерацию раскладки одного помещения.
/// </summary>
public sealed record FhRoomLayoutRequest(
    string RoomId,
    FhContour Boundary,
    IReadOnlyList<FhHole> Holes,
    FhEntryPortal Entry,
    FhLayoutParams Params,
    IReadOnlyList<FhEdgeMeta>? BoundaryEdges = null);

/// <summary>
/// Сгенерированный контур тёплого пола от входного до выходного порта.
/// </summary>
public sealed record FhCircuitLayout(
    int CircuitIndex,
    string ZoneId,
    IReadOnlyList<FhPathPrimitive> Primitives,
    FhPoint SupplyPort,
    FhPoint ReturnPort,
    double ActiveLengthMm,
    double InternalTransitLengthMm,
    double ExternalTransitLengthMm,
    FhPoint? SupplyDirection = null,
    FhPoint? ReturnDirection = null,
    FhCircuitHydraulics? Hydraulics = null,
    IReadOnlyList<FhPoint>? ExpansionJointCrossings = null,
    IReadOnlyList<FhUTurnSlot>? UTurnSlots = null,
    IReadOnlyList<FhSBendSlot>? SBendSlots = null,
    double EquivalentHydraulicLengthMm = 0.0,
    int ElbowCount = 0,
    int UTurnCount = 0,
    double TotalTurnAngleDeg = 0.0,
    double? PerimeterZoneLengthMm = null,
    double? PerimeterZoneAreaM2 = null,
    double? CoreZoneLengthMm = null,
    double? CoreZoneAreaM2 = null)
{
    /// <summary>Греющая длина контура внутри данного помещения, мм.</summary>
    [JsonIgnore]
    public double HeatingLengthInRoomMm => ActiveLengthMm + InternalTransitLengthMm;

    /// <summary>Суммарная полная длина контура (активная + внутренний и внешний транзиты), мм.</summary>
    [JsonIgnore]
    public double TotalLengthMm => ActiveLengthMm + InternalTransitLengthMm + ExternalTransitLengthMm;
}
