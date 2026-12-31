using System.Text.Json.Serialization;

namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Стратегия преобразования обычных круговых дуг (поворотов трубы) в элементы Revit.
/// </summary>
public enum FhArcStrategy
{
    /// <summary>
    /// Продлевает соседние прямые участки до точки пересечения касательных и ставит один
    /// штатный отвод <c>NewElbowFitting</c> с сохранением целевого радиуса гибки в подсказке.
    /// </summary>
    TangentCornerElbow = 0,

    /// <summary>
    /// Устаревшая хордовая аппроксимация дуги (не применяется как основной путь жёсткой сборки).
    /// </summary>
    ChordSegments = 1
}

/// <summary>
/// Стратегия обработки специальных элементов (омега-петля, калач, S-связка / утка).
/// Значения 0..2 сохранены для совместимости со старыми JSON-настройками.
/// </summary>
public enum FhSpecialBendMode
{
    /// <summary>Устаревший режим разбиения спецэлемента на хорды (не для выпуска).</summary>
    ChordSegments = 0,

    /// <summary>Устаревший режим гибкой трубы <c>FlexPipe</c> (запрещён для жёсткой сборки).</summary>
    FlexPipe = 1,

    /// <summary>
    /// Оставить честный зазор с диагностикой под будущую вставку семейства калача/утки.
    /// </summary>
    LeaveGapForFamily = 2,

    /// <summary>
    /// Основной целевой режим: 100% жёсткая сборка параметрическим семейством
    /// <c>UTurn</c> (калач) и штатными отводами по слотам ядра без <c>FlexPipe</c>, хорд и S-уток.
    /// </summary>
    UTurnFamily = 3
}

/// <summary>
/// Параметры построения 3D-труб тёплого пола в документе Revit.
/// По умолчанию ориентированы на 100% жёсткую сборку <c>Pipe + Elbow + UTurn</c>.
/// </summary>
public sealed record FhBuildOptions
{
    /// <summary>Внешний диаметр трубы в миллиметрах (по умолчанию 16 мм).</summary>
    public double PipeDiameterMm { get; init; } = 16.0;

    /// <summary>Отметка оси труб верхнего слоя относительно базового уровня, мм.</summary>
    public double ElevationOffsetMm { get; init; } = 50.0;

    /// <summary>Смещение локальной СК ядра по оси X в координатах модели Revit, мм.</summary>
    public double OriginOffsetXMm { get; init; }

    /// <summary>Смещение локальной СК ядра по оси Y в координатах модели Revit, мм.</summary>
    public double OriginOffsetYMm { get; init; }

    /// <summary>Необязательное имя типа трубы (<c>PipeType.Name</c>).</summary>
    public string? PipeTypeName { get; init; }

    /// <summary>Необязательное имя типа трубопроводной системы подачи (<c>PipingSystemType.Name</c>).</summary>
    public string? PipingSystemTypeName { get; init; }

    /// <summary>
    /// Необязательное имя типа трубопроводной системы обратки (<c>PipingSystemType.Name</c>).
    /// При отличии от системы подачи контур разделяется на подачу и обратку в точке установки маркера <c>AGK_Тёплый пол</c>.
    /// </summary>
    public string? ReturnPipingSystemTypeName { get; init; }

    /// <summary>Необязательное имя уровня (<c>Level.Name</c>).</summary>
    public string? LevelName { get; init; }

    /// <summary>Стратегия преобразования обычных дуг поворота.</summary>
    public FhArcStrategy ArcStrategy { get; init; } = FhArcStrategy.TangentCornerElbow;

    /// <summary>Стратегия обработки специальных элементов (по умолчанию жёсткие семейства).</summary>
    public FhSpecialBendMode SpecialBendMode { get; init; } = FhSpecialBendMode.UTurnFamily;

    /// <summary>Максимальный абсолютный угол поворота дуги (градусы) для одного отвода.</summary>
    public double MaxSingleElbowAngleDeg { get; init; } = 100.0;

    /// <summary>Максимальное отклонение точки пересечения касательных от середины дуги (множитель R).</summary>
    public double MaxTangentApexOffsetRatio { get; init; } = 3.0;

    /// <summary>Максимальный шаг угла при явной хордовой аппроксимации (градусы).</summary>
    public double ChordMaxStepAngleDeg { get; init; } = 30.0;

    /// <summary>Минимальная допустимая длина сегмента <c>Pipe.Create</c> (Revit: 2.54 мм, запас 3.0 мм).</summary>
    public double MinPipeSegmentLengthMm { get; init; } = 3.0;

    /// <summary>Автоматически соединять соседние прямые трубы отводами <c>NewElbowFitting</c>.</summary>
    public bool CreateElbows { get; init; } = true;

    /// <summary>Требовать <c>IsFullyRigidRevitBuild == true</c> при построении этажного плана.</summary>
    public bool RequireFullyRigidBuild { get; init; } = true;

    /// <summary>Вставлять ли жёсткое U-семейство для слотов <c>Twin90Bridge</c> (200/250 мм), иначе два отвода 90°.</summary>
    public bool UseUTurnFamilyForTwin90 { get; init; } = true;

    /// <summary>
    /// Целевой радиус гиба отводов при разложении S-смещений в <c>DualElbow</c> (мм; при <c>&lt;= 0</c> берётся <c>max(80, 5·D_н)</c>).
    /// </summary>
    public double DualElbowTargetRadiusMm { get; init; }

    /// <summary>
    /// Рекомендуемая минимальная чистая длина прямой трубы между торцами двух отводов в <c>DualElbow</c> (мм).
    /// </summary>
    public double DualElbowMinBridgeMm { get; init; } = 20.0;

    /// <summary>Имя загружаемого семейства U-калача (по типоразмерам <c>100/150/200/250</c>).</summary>
    public string UTurnFamilyName { get; init; } = "SmartCon_FH_UTurn";

    /// <summary>Скрытый идентификатор пакета генерации (хранится в <c>ExtensibleStorage</c>).</summary>
    public string GenerationTag { get; init; } = "SmartCon.FloorHeating";

    /// <summary>
    /// Дублировать ли тег в видимый параметр <c>Comments</c> (по умолчанию <c>false</c> —
    /// в рабочей модели используется только скрытый <c>ExtensibleStorage</c>, чтобы не занимать параметры пользователя).
    /// </summary>
    public bool WriteLegacyCommentTag { get; init; }

    /// <summary>Необязательное имя параметра радиуса гибки в семействе отвода.</summary>
    public string? ElbowRadiusParameterName { get; init; }
}

/// <summary>
/// Планируемый прямолинейный сегмент трубы в миллиметрах (готовый к <c>Pipe.Create</c>).
/// </summary>
public sealed record FhPipeSegmentPlan(
    int SequenceIndex,
    FhPoint StartMm,
    FhPoint EndMm,
    FhBranchRole Role,
    int? BreakChainBefore = null)
{
    /// <summary>Длина сегмента в миллиметрах.</summary>
    public double LengthMm => StartMm.DistanceTo(EndMm);
}

/// <summary>
/// Подсказка о повороте между двумя смежными сегментами (для радиуса PEX-отвода и диагностики).
/// </summary>
public sealed record FhElbowHint(
    int FirstSegmentIndex,
    int SecondSegmentIndex,
    FhPoint ApexMm,
    double TargetRadiusMm,
    double TurnAngleDeg,
    bool IsFromTangentCorner);

/// <summary>
/// План вставки жёсткого параметрического семейства U-калача по <see cref="FhUTurnSlot"/>.
/// </summary>
public sealed record FhUTurnInstancePlan(
    int SlotIndex,
    FhUTurnSlotKind Kind,
    int? InSegmentIndex,
    int? OutSegmentIndex,
    FhPoint PortInMm,
    FhPoint PortOutMm,
    FhPoint InsertPointMm,
    FhPoint ForwardDir,
    double RotationRad,
    double SpanMm,
    int NominalPitchMm,
    double DepthMm,
    double BendRadiusMm,
    double AnalyticalLengthMm,
    bool IsCoplanarPorts);

/// <summary>
/// План вертикального 3D-перехода уровней (подающий/обратный подъём в двухслойной раскладке),
/// реализуемого в Revit двумя штатными отводами и наклонной трубой (<c>DualElbow</c>).
/// </summary>
public sealed record FhSBendInstancePlan(
    int SlotIndex,
    int? InSegmentIndex,
    int? OutSegmentIndex,
    FhPoint PortInMm,
    FhPoint PortOutMm,
    FhPoint InsertPointMm,
    FhPoint ForwardDir,
    double RotationRad,
    double AxialLengthMm,
    double LateralOffsetMm,
    int NominalOffsetMm,
    int OffsetSign,
    double BendRadiusMm,
    double ArcSweepDeg,
    double AnalyticalLengthMm,
    bool IsVerticalTransition = false,
    double BaseElevationMm = 0.0,
    double PortInElevationMm = 0.0,
    double PortOutElevationMm = 0.0,
    FhVerticalDualElbowProfile? DualElbow3d = null);

/// <summary>
/// Сгруппированный специальный участок трассы (для обратной совместимости и диагностики зазоров).
/// </summary>
public sealed record FhSpecialBendPlan(
    int GroupIndex,
    IReadOnlyList<FhCircularArc> Arcs,
    FhPoint StartMm,
    FhPoint EndMm,
    FhPoint StartTangent,
    FhPoint EndTangent,
    double TotalAngleDeg,
    double AnalyticalLengthMm,
    bool IsOmegaOrS);

/// <summary>
/// План построения одного контура (или одной горизонтальной части этажного контура) без Revit API.
/// </summary>
public sealed record FhCircuitBuildPlan
{
    /// <summary>Индекс контура (или сквозной номер части <c>Run</c>).</summary>
    public int CircuitIndex { get; init; }

    /// <summary>Идентификатор подзоны.</summary>
    public string ZoneId { get; init; } = string.Empty;

    /// <summary>Отметка плоскости построения относительно верха пола, мм.</summary>
    public double ElevationMm { get; init; }

    /// <summary>Аналитическая длина части, мм.</summary>
    public double AnalyticalLengthMm { get; init; }

    /// <summary>Суммарная запланированная длина, мм.</summary>
    public double PlannedLengthMm { get; init; }

    /// <summary>Упорядоченные прямые сегменты для <c>Pipe.Create</c>.</summary>
    public IReadOnlyList<FhPipeSegmentPlan> Segments { get; init; } = Array.Empty<FhPipeSegmentPlan>();

    /// <summary>Подсказки по углам поворота и радиусам отводов.</summary>
    public IReadOnlyList<FhElbowHint> ElbowHints { get; init; } = Array.Empty<FhElbowHint>();

    /// <summary>Слоты жёсткой вставки U-калачей.</summary>
    public IReadOnlyList<FhUTurnInstancePlan> UTurns { get; init; } = Array.Empty<FhUTurnInstancePlan>();

    /// <summary>Выделенные специальные группы (омега / капля без готовых слотов).</summary>
    public IReadOnlyList<FhSpecialBendPlan> SpecialBends { get; init; } = Array.Empty<FhSpecialBendPlan>();

    /// <summary>Проблемы и предупреждения планирования.</summary>
    public IReadOnlyList<FhBuildIssue> Issues { get; init; } = Array.Empty<FhBuildIssue>();
}

/// <summary>
/// Тип проблемы при планировании или жёстком построении геометрии в Revit.
/// </summary>
public enum FhBuildIssueKind
{
    /// <summary>Отрезок короче минимума Revit (2.54 мм) и был пропущен.</summary>
    SegmentTooShort = 0,

    /// <summary>Спецэлемент откачен на зазор/резервный режим.</summary>
    SpecialBendFallback = 1,

    /// <summary>Ошибка создания прямой трубы <c>Pipe.Create</c>.</summary>
    PipeCreationFailed = 2,

    /// <summary>Ошибка создания отвода <c>NewElbowFitting</c>.</summary>
    ElbowCreationFailed = 3,

    /// <summary>Ошибка создания устаревшей гибкой трубы.</summary>
    FlexPipeCreationFailed = 4,

    /// <summary>В документе отсутствует обязательный тип трубы, системы или уровня.</summary>
    MissingRevitType = 5,

    /// <summary>Не удалось записать параметр радиуса на отводе.</summary>
    ElbowRadiusParameterNotSet = 6,

    /// <summary>Не найдено загруженное параметрическое семейство <c>UTurn</c> — оставлен зазор.</summary>
    MissingFittingFamily = 7,

    /// <summary>Ошибка вставки, поворота или параметризации семейства <c>UTurn</c>.</summary>
    FittingPlacementFailed = 8,

    /// <summary>Не удалось соединить коннектор семейства с соседней трубой.</summary>
    ConnectorNotAligned = 9,

    /// <summary>План этажа не является 100% жёсткой сборкой (<c>IsFullyRigidRevitBuild == false</c>).</summary>
    NonRigidBuildRejected = 10
}

/// <summary>
/// Диагностическая запись о проблеме конкретного узла.
/// </summary>
public sealed record FhBuildIssue(
    FhBuildIssueKind Kind,
    int CircuitIndex,
    string Message,
    FhPoint? LocationMm = null,
    double? MeasuredValue = null);

/// <summary>
/// Итог построения одного контура (или одной горизонтальной части) в Revit.
/// </summary>
public sealed record FhCircuitBuildResult
{
    /// <summary>Индекс контура.</summary>
    public int CircuitIndex { get; init; }

    /// <summary>Идентификатор коллектора (для этажной сборки).</summary>
    public string CollectorId { get; init; } = "C1";

    /// <summary>Идентификатор подзоны или комнаты.</summary>
    public string ZoneId { get; init; } = string.Empty;

    /// <summary>Число созданных прямых труб.</summary>
    public int PipesCreated { get; init; }

    /// <summary>Число созданных отводов.</summary>
    public int ElbowsCreated { get; init; }

    /// <summary>Число вставленных жёстких семейств U-калачей.</summary>
    public int UTurnsCreated { get; init; }

    /// <summary>Число созданных гибких труб (только для legacy-режима).</summary>
    public int FlexPipesCreated { get; init; }

    /// <summary>Аналитическая длина контура, мм.</summary>
    public double AnalyticalLengthMm { get; init; }

    /// <summary>Фактическая длина созданных труб в Revit (<c>CURVE_ELEM_LENGTH</c>), мм.</summary>
    public double ActualRevitLengthMm { get; init; }

    /// <summary>Числовые ID созданных элементов Revit (I-05).</summary>
    public IReadOnlyList<long> CreatedElementIds { get; init; } = Array.Empty<long>();

    /// <summary>
    /// Числовой ID подающей трубы на границе раздела «подача / обратка» для прямой вставки маркера <c>AGK_Тёплый пол</c> (I-05).
    /// <c>null</c> — контур построен единой системой (маркер вставляется через <c>BreakCurve</c>).
    /// </summary>
    public long? MarkerSupplyPipeId { get; init; }

    /// <summary>
    /// Числовой ID обратной трубы на границе раздела «подача / обратка» для прямой вставки маркера <c>AGK_Тёплый пол</c> (I-05).
    /// </summary>
    public long? MarkerReturnPipeId { get; init; }

    /// <summary>Диагностические сообщения по контуру.</summary>
    public IReadOnlyList<FhBuildIssue> Issues { get; init; } = Array.Empty<FhBuildIssue>();
}

/// <summary>
/// Сводный результат построения помещения или этажа в Revit.
/// </summary>
public sealed record FhLayoutBuildResult
{
    /// <summary>Признак, что элементы созданы и критические отказы отсутствуют.</summary>
    public bool Success { get; init; }

    /// <summary>Результаты по отдельным контурам.</summary>
    public IReadOnlyList<FhCircuitBuildResult> Circuits { get; init; } = Array.Empty<FhCircuitBuildResult>();

    /// <summary>Общие проблемы уровня документа или проверки жёсткой сборки.</summary>
    public IReadOnlyList<FhBuildIssue> Issues { get; init; } = Array.Empty<FhBuildIssue>();

    /// <summary>Суммарное число созданных прямых труб.</summary>
    public int TotalPipesCreated { get; init; }

    /// <summary>Суммарное число созданных отводов.</summary>
    public int TotalElbowsCreated { get; init; }

    /// <summary>Суммарное число вставленных U-калачей.</summary>
    public int TotalUTurnsCreated { get; init; }

    /// <summary>Суммарное число гибких труб (0 для жёсткой сборки).</summary>
    public int TotalFlexPipesCreated { get; init; }

    /// <summary>Суммарная аналитическая длина по всем контурам, мм.</summary>
    public double TotalAnalyticalLengthMm { get; init; }

    /// <summary>Суммарная фактическая длина труб в Revit, мм.</summary>
    public double TotalActualRevitLengthMm { get; init; }

    /// <summary>Общее время построения в документе, мс.</summary>
    public double ElapsedMs { get; init; }
}

/// <summary>
/// Фактические количества и длины <c>ADSK_Количество</c>, снятые с построенной модели Revit.
/// </summary>
public sealed record FhRevitSpecSummary
{
    /// <summary>Общая длина прямых труб, м.</summary>
    public double PipeLengthM { get; init; }

    /// <summary>Количество трубных сегментов.</summary>
    public int PipeCount { get; init; }

    /// <summary>Суммарный <c>ADSK_Количество</c> отводов, м.</summary>
    public double ElbowsAdskM { get; init; }

    /// <summary>Количество отводов.</summary>
    public int ElbowCount { get; init; }

    /// <summary>Суммарный <c>ADSK_Количество</c> калачей, м.</summary>
    public double UTurnsAdskM { get; init; }

    /// <summary>Количество U-калачей.</summary>
    public int UTurnCount { get; init; }

    /// <summary>Суммарный <c>ADSK_Количество</c> S-уток, м.</summary>
    public double SBendsAdskM { get; init; }

    /// <summary>Количество S-уток.</summary>
    public int SBendCount { get; init; }

    /// <summary>Количество фитингов с отсутствующим параметром <c>ADSK_Количество</c>.</summary>
    public int MissingAdskQuantityCount { get; init; }

    /// <summary>Признак того, что часть длин фитингов дополнена аналитической оценкой из-за отсутствия <c>ADSK_Количество</c>.</summary>
    public bool UsedAnalyticalFallback { get; init; }

    /// <summary>Итоговая длина по спецификации Revit, м.</summary>
    [JsonIgnore]
    public double TotalM => PipeLengthM + ElbowsAdskM + UTurnsAdskM + SBendsAdskM;
}
