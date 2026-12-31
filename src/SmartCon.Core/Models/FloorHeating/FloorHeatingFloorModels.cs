using System.Text.Json.Serialization;

namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Режим разведения транзитных подводок и местных контуров на этаже.
/// Числовые значения строго соответствуют <c>FloorRoutingMode</c> ядра.
/// </summary>
public enum FhFloorRoutingMode
{
    /// <summary>Одна стяжка: транзитные пучки вырезаются из местной зоны.</summary>
    SingleLayerCutout = 0,

    /// <summary>Два уровня (по умолчанию): транзиты под утеплителем, петли в верхней стяжке.</summary>
    DualLayerSubSlab = 1
}

/// <summary>
/// Коллекторный шкаф на этаже (поддерживается мультиколлекторная схема 1…N).
/// </summary>
public sealed record FhFloorCollector(
    string RoomId,
    FhPoint CenterPoint,
    double SpanMm,
    double PortPitchMm = 50.0,
    double OuterLeadDepthMm = 0.0,
    FhPoint? ForwardDir = null)
{
    /// <summary>Рекомендуемый инженерный предел числа контуров на один коллектор (совпадает с <c>FloorCollector.RecommendedMaxCircuits</c>).</summary>
    public const int RecommendedMaxCircuits = 12;

    /// <summary>Стабильный идентификатор коллектора на этаже (по умолчанию <c>"C1"</c>).</summary>
    public string CollectorId { get; init; } = "C1";

    /// <summary>Опциональный физический лимит числа контуров (выходов гребёнки).</summary>
    public int? MaxCircuits { get; init; }

    /// <summary>Разрешает вывод труб назад сквозь перегородку за тыльной стенкой стенового шкафа (<c>FM-08</c>).</summary>
    public bool AllowRearWallExit { get; init; }
}

/// <summary>
/// Общий дверной проём между двумя помещениями в единой СК этажа.
/// </summary>
public sealed record FhDoorPortal(
    string Id,
    string RoomA,
    string RoomB,
    FhPoint Origin,
    FhPoint Axis,
    double SpanStartMm,
    double SpanEndMm)
{
    /// <summary>
    /// Физическая толщина стены в месте дверного проёма, мм (0 для границ <c>Center</c>;
    /// &gt; 0 для чистых внутренних граней <c>Finish</c>).
    /// </summary>
    public double WallThicknessMm { get; init; }
}

/// <summary>
/// Помещение этажа с индивидуальными параметрами укладки и опциональной привязкой к коллектору.
/// </summary>
public sealed record FhFloorRoom(
    string RoomId,
    FhContour Boundary,
    IReadOnlyList<FhHole> Holes,
    FhLayoutParams Params,
    bool IsHeated = true,
    IReadOnlyList<FhEdgeMeta>? BoundaryEdges = null)
{
    /// <summary>В однослойной схеме: отапливать помещение транзитными пучками вместо местной петли.</summary>
    public bool HeatByTransitsInSingleLayer { get; init; }

    /// <summary>Явная привязка помещения к конкретному коллектору (null — автораспределение).</summary>
    public string? CollectorId { get; init; }

    /// <summary>
    /// Обогревать ли смежное внутреннее помещение (например, мастер-санузел за мастер-спальней)
    /// продолжением контура родительской комнаты через общую дверь.
    /// </summary>
    public bool ContinueFromParentCircuit { get; init; }

    /// <summary>
    /// Явный идентификатор смежного помещения-родителя (для дочерних комнат с несколькими выходами).
    /// При <c>null</c> родитель выбирается автоматически по дереву коллектора.
    /// </summary>
    public string? ContinueFromRoomId { get; init; }
}

/// <summary>
/// Граф этажа (помещения, двери, один или несколько коллекторов).
/// </summary>
public sealed record FhFloorGraph(
    FhFloorCollector Collector,
    IReadOnlyList<FhFloorRoom> Rooms,
    IReadOnlyList<FhDoorPortal> Doors,
    FhFloorRoutingMode Mode = FhFloorRoutingMode.DualLayerSubSlab,
    FhPoint GridOrigin = default,
    double ElevationShiftMm = 100.0,
    int MaxIterations = 24)
{
    /// <summary>Список всех коллекторов этажа при мультиколлекторной схеме.</summary>
    public IReadOnlyList<FhFloorCollector>? Collectors { get; init; }

    /// <summary>Профиль генерации S-уток на уровне этажа (null — определяется по комнатам).</summary>
    public FhSBendProfile? SBendProfile { get; init; }

    /// <summary>
    /// Автоматически разрешает обогревать смежные листовые помещения (например, мастер-санузел)
    /// продолжением контура родительской отапливаемой комнаты, если соблюдается <c>MaxLoopLengthMm</c>.
    /// </summary>
    public bool AllowAdjacentRoomContinuation { get; init; }

    /// <summary>
    /// Разрешает при нехватке ширины двери (<c>PORTAL_SPAN_TOO_NARROW</c>) проводить часть транзитов
    /// через сверлёные отверстия (гильзы) в стене (приоритет всегда у двери).
    /// </summary>
    public bool AllowWallPenetrationFallback { get; init; }

    /// <summary>Минимальный отступ центра отверстия от края/угла стены и дверного откоса, мм.</summary>
    public double MinWallEdgeClearanceMm { get; init; } = 150.0;

    /// <summary>Минимальный шаг между соседними отверстиями (округляется вверх до кратности G50), мм.</summary>
    public double WallPenetrationPitchMm { get; init; } = 75.0;

    /// <summary>Диаметр защитной гильзы / отверстия, мм (null — авто: max(25 мм, D + 9 мм)).</summary>
    public double? WallPenetrationSleeveDiameterMm { get; init; }

    /// <summary>Эффективный непустой список коллекторов этажа.</summary>
    [JsonIgnore]
    public IReadOnlyList<FhFloorCollector> EffectiveCollectors =>
        Collectors is { Count: > 0 } ? Collectors : new[] { Collector };
}

/// <summary>
/// Участок пары труб внутри одного проходного помещения.
/// </summary>
public sealed record FhFloorPassage(
    string RoomId,
    string ExitDoorId,
    IReadOnlyList<FhPathPrimitive> Supply,
    IReadOnlyList<FhPathPrimitive> Return)
{
    /// <summary>Посадочные места жёстких S-уток на транзитном участке подачи.</summary>
    public IReadOnlyList<FhSBendSlot>? SupplySBendSlots { get; init; }

    /// <summary>Посадочные места жёстких S-уток на транзитном участке обратки.</summary>
    public IReadOnlyList<FhSBendSlot>? ReturnSBendSlots { get; init; }
}

/// <summary>
/// Внешний транзит одного контура от гребёнки коллектора до входного створа помещения,
/// включая геометрию вертикального перехода <c>ΔZ</c> в двухслойной схеме.
/// </summary>
public sealed record FhFloorTransit(
    string RoomId,
    int CircuitIndex,
    int SupplyPortIndex,
    int ReturnPortIndex,
    IReadOnlyList<FhFloorPassage> Passages,
    double ElevationShiftMm,
    FhPoint? SupplyRise = null,
    FhPoint? ReturnRise = null)
{
    /// <summary>Идентификатор коллектора, к которому подключён контур.</summary>
    public string CollectorId { get; init; } = "C1";

    /// <summary>Начало подъёма подачи под утеплителем (верхний торец — <see cref="SupplyRise"/>).</summary>
    public FhPoint? SupplyLower { get; init; }

    /// <summary>Конец спуска обратки под утеплителем (верхний торец — <see cref="ReturnRise"/>).</summary>
    public FhPoint? ReturnLower { get; init; }

    /// <summary>Радиус дуг вертикальной утки, мм (0 без перехода).</summary>
    public double RiseRadiusMm { get; init; }

    /// <summary>Полная расчётная длина пары с учётом вертикальных переходов, мм.</summary>
    public double LengthMm { get; init; }
}

/// <summary>
/// Связная часть пола помещения с собственным входом.
/// </summary>
public sealed record FhFloorHeatingArea(
    FhRoomLayoutRequest Request,
    int FirstCircuitIndex,
    int CircuitCount);

/// <summary>
/// Геометрия одного помещения в результате расчёта этажа.
/// </summary>
public sealed record FhFloorRoomLayout(
    string RoomId,
    FhEntryPortal? Entry,
    IReadOnlyList<FhHole> TransitChannels,
    IReadOnlyList<FhCircuitLayout> Circuits,
    IReadOnlyList<FhZonePartition> Zones,
    IReadOnlyList<FhContour> ExpansionJointLines,
    IReadOnlyList<FhUnreachableZone> UnreachableZones)
{
    /// <summary>Явные подчасти пола при внутреннем шкафе или разделении каналами.</summary>
    public IReadOnlyList<FhFloorHeatingArea> HeatingAreas { get; init; } = Array.Empty<FhFloorHeatingArea>();

    /// <summary>Монтажная полоса под внутренней гребёнкой.</summary>
    public FhContour? CabinetAccess { get; init; }

    /// <summary>Признак обогрева помещения транзитными пучками.</summary>
    public bool HeatedByTransits { get; init; }

    /// <summary>Идентификатор коллектора, питающего местные контуры комнаты.</summary>
    public string? CollectorId { get; init; }

    /// <summary>Родительская комната, продолжением контура которой обогревается это смежное помещение.</summary>
    public string? ContinuedFromRoomId { get; init; }

    /// <summary>Список дочерних смежных помещений, обогреваемых продолжением контуров данной комнаты.</summary>
    public IReadOnlyList<string>? ContinuedChildRoomIds { get; init; }

    /// <summary>Суммарная фактическая длина всех чужих транзитных труб (подача + обратка) внутри комнаты, мм (<c>Q7</c>).</summary>
    public double ForeignTransitLengthMm { get; init; }

    /// <summary>Объединённая площадь пола под вырезами <c>TransitChannel</c> чужих комнат в 1 слое, м² (в 2 слоях 0.0, <c>Q7</c>).</summary>
    public double ForeignTransitAreaM2 { get; init; }

    /// <summary>Вычисленная геометрия рантовых (краевых) зон помещения с 45°-стыками (<c>FM-04</c>).</summary>
    public IReadOnlyList<FhPerimeterZoneGeometry>? PerimeterZones { get; init; }
}

/// <summary>
/// Сводные метрики независимого аудита этажа.
/// </summary>
public sealed record FhFloorMetrics
{
    /// <summary>Пересечения внешних трасс в одном слое.</summary>
    public int CrossingsTransitTransit { get; init; }

    /// <summary>Пересечения внешних трасс с местными трубами.</summary>
    public int CrossingsTransitRoom { get; init; }

    /// <summary>Пересечения местных труб между собой.</summary>
    public int CrossingsRoomRoom { get; init; }

    /// <summary>Наименьшее межосевое расстояние несмежных веток, мм.</summary>
    public double MinClearanceMm { get; init; }

    /// <summary>Число нарушений клиренса.</summary>
    public int ClearanceViolations { get; init; }

    /// <summary>Число вылетов за стены/препятствия.</summary>
    public int WallViolations { get; init; }

    /// <summary>Число нарушений минимального радиуса гибки.</summary>
    public int RadiusViolations { get; init; }

    /// <summary>Число C1-изломов и разрывов.</summary>
    public int C1KinkCount { get; init; }

    /// <summary>Число нарушений сетки G50 у транзитов.</summary>
    public int TransitGridViolations { get; init; }

    /// <summary>Число коротких кривых (ниже лимита Revit).</summary>
    public int ShortCurveCount { get; init; }

    /// <summary>Число нарушений контракта этажа.</summary>
    public int ContractViolations { get; init; }

    /// <summary>Число нарушений вертикальных переходов.</summary>
    public int RiseViolations { get; init; }

    /// <summary>Число помещений с недостаточным обогревом транзитами.</summary>
    public int TransitHeatingViolations { get; init; }

    /// <summary>Максимальный покомнатный разброс длин, %.</summary>
    public double MaxRoomSpreadPct { get; init; }

    /// <summary>Число нарушений балансировки длин.</summary>
    public int BalanceViolations { get; init; }

    /// <summary>Максимальное расхождение длины внешней подводки, мм.</summary>
    public double MaxExternalLengthDeltaMm { get; init; }

    /// <summary>Общий вердикт валидности геометрии этажа (вычисляется из счётчиков, если не задан явно в JSON).</summary>
    private bool? _isValid;

    /// <summary>Общий вердикт валидности геометрии этажа.</summary>
    public bool IsValid
    {
        get => _isValid ?? (
            CrossingsTransitTransit == 0 &&
            CrossingsTransitRoom == 0 &&
            CrossingsRoomRoom == 0 &&
            ClearanceViolations == 0 &&
            WallViolations == 0 &&
            RadiusViolations == 0 &&
            C1KinkCount == 0 &&
            TransitGridViolations == 0 &&
            ShortCurveCount == 0 &&
            ContractViolations == 0 &&
            BalanceViolations == 0 &&
            RiseViolations == 0 &&
            TransitHeatingViolations == 0 &&
            MaxExternalLengthDeltaMm <= 10.0);
        init => _isValid = value;
    }
}

/// <summary>
/// Проходное отверстие (гильза) сквозь стену между двумя смежными помещениями при переполнении дверного проёма.
/// </summary>
public sealed record FhWallPenetration(
    string PenetrationId,
    string RoomA,
    string RoomB,
    string RelievedDoorId,
    FhPoint CenterPoint,
    FhPoint EntryFacePoint,
    FhPoint ExitFacePoint,
    FhPoint Normal,
    double WallThicknessMm,
    double SleeveDiameterMm,
    string CircuitRoomId,
    int CircuitIndex,
    bool IsSupply);

/// <summary>
/// Полный результат расчёта этажа (с мультиколлекторной поддержкой).
/// </summary>
public sealed record FhFloorLayoutResult(
    bool Success,
    IReadOnlyList<FhFloorRoomLayout> Rooms,
    IReadOnlyList<FhFloorTransit> Transits,
    int Iterations,
    FhFloorMetrics? Metrics,
    IReadOnlyList<FhDiagnostic> Diagnostics,
    IReadOnlyList<string> UnservedRoomIds)
{
    /// <summary>Фактическое направление выхода основного коллектора.</summary>
    public FhPoint? CollectorForwardDir { get; init; }

    /// <summary>Фактические направления выхода всех коллекторов (ключ — <c>CollectorId</c>).</summary>
    public IReadOnlyDictionary<string, FhPoint>? CollectorForwardDirs { get; init; }

    /// <summary>Проходные отверстия (гильзы) в стенах, созданные при <c>AllowWallPenetrationFallback = true</c>.</summary>
    public IReadOnlyList<FhWallPenetration> WallPenetrations { get; init; } = Array.Empty<FhWallPenetration>();

    /// <summary>Признак жёсткой сборки Revit, вычисленный ядром для бесплатного превью без выдачи CAD-плана.</summary>
    public bool? PreviewIsFullyRigid { get; init; }

    /// <summary>Точные скалярные сводки контуров для расчёта гидравлики и спецификации в бесплатном превью.</summary>
    public IReadOnlyList<FhCircuitSpecSummary> CircuitSpecSummaries { get; init; } = Array.Empty<FhCircuitSpecSummary>();

    /// <summary>Рекомендации советника межкомнатной балансировки коллекторов (<c>CORE-06</c>).</summary>
    public FhFloorBalanceAdvice? BalanceAdvice { get; init; }

    /// <summary>Статистика попаданий и промахов активной сессии инкрементального кэша (<c>FM-07</c>).</summary>
    public FhFloorCacheStats? CacheStats { get; init; }
}

/// <summary>
/// Группа однотипных гибов контура с одинаковым радиусом для точного расчёта <c>Σζ</c> по формуле Идельчика.
/// </summary>
public sealed record FhBendHydraulicBucket(
    double BendRadiusMm,
    double AngleFactorSum);

/// <summary>
/// Скалярная инженерная сводка одного контура для точного расчёта гидравлики и спецификации в превью.
/// </summary>
public sealed record FhCircuitSpecSummary(
    string CollectorId,
    string RoomId,
    int CircuitIndex,
    double StraightLengthMm,
    double ElbowsLengthMm,
    double UTurnsLengthMm,
    int ElbowCount,
    int UTurnCount,
    IReadOnlyList<FhBendHydraulicBucket> BendTerms);

/// <summary>
/// Уровень проблемы жёсткой сборки в отчёте <see cref="FhRevitAssemblyReport"/>.
/// </summary>
public enum FhRevitAssemblyIssueSeverity
{
    /// <summary>Предупреждение (допустимое замечание).</summary>
    Warning = 0,

    /// <summary>Критическая ошибка жёсткой сборки.</summary>
    Error = 1,

    /// <summary>Информационное замечание.</summary>
    Info = 2
}

/// <summary>
/// Диагностика независимого CAD-аудитора сборки Revit.
/// </summary>
public sealed record FhRevitAssemblyIssue(
    FhRevitAssemblyIssueSeverity Severity,
    string Code,
    string Message,
    int CircuitIndex = -1,
    FhPoint? Location = null);

/// <summary>
/// Отчёт независимого аудита сборки Revit (горизонтальные части или вертикальные переходы).
/// Поддерживает как прямую передачу флагов (C#-адаптер), так и вычисление по счётчикам из Rust JSON (<c>agk_fh_core</c>).
/// </summary>
public sealed record FhRevitAssemblyReport
{
    private bool? _isConnectorAndCurveValid;
    private bool? _isFullyRigidRevitBuild;

    /// <summary>Количество критических CAD-ошибок (<c>null</c>, если отчёт создан вручную без счётчиков).</summary>
    public int? ErrorCount { get; init; }

    /// <summary>Число разворотов <c>AsymmetricDrop</c>, непригодных для штатного плоского U-семейства.</summary>
    public int AsymmetricDropCount { get; init; }

    /// <summary>Число компланарных U-калачей с нестандартным шагом.</summary>
    [JsonPropertyName("nonStandardUTurnCount")]
    public int NonStandardUTurnCount { get; init; }

    /// <summary>Число уток <c>SBendSlot</c> без примыкающей прямой трубы.</summary>
    [JsonPropertyName("sBendMissingStraightPipeCount")]
    public int SBendMissingStraightPipeCount { get; init; }

    /// <summary>Число прямых стыков «дуга → дуга».</summary>
    public int DirectArcToArcJointCount { get; init; }

    /// <summary>Число отводов с микро-углом.</summary>
    public int MicroAngleElbowCount { get; init; }

    /// <summary>Число штатных отводов с углом поворота &gt; 95°.</summary>
    public int Over90ElbowCount { get; init; }

    /// <summary>Число дуг с нарушением минимального радиуса гибки.</summary>
    public int RadiusViolationArcCount { get; init; }

    /// <summary>Признак корректности коннекторов и минимальных длин кривых.</summary>
    public bool IsConnectorAndCurveValid
    {
        get => _isConnectorAndCurveValid ?? (ErrorCount == 0);
        init => _isConnectorAndCurveValid = value;
    }

    /// <summary>
    /// Признак 100% жёсткой сборки <c>Pipe + Elbow + UTurn + SBend</c> без гибких вставок
    /// (зеркально <c>RevitAssemblyReport::is_fully_rigid_revit_build</c> ядра: нестандартный шаг
    /// параметрического U-калача <c>NonStandardUTurnCount</c> имеет уровень <c>Info</c> и сборке не мешает).
    /// </summary>
    public bool IsFullyRigidRevitBuild
    {
        get => _isFullyRigidRevitBuild ?? (
            ErrorCount == 0 &&
            AsymmetricDropCount == 0 &&
            SBendMissingStraightPipeCount == 0 &&
            DirectArcToArcJointCount == 0 &&
            MicroAngleElbowCount == 0 &&
            Over90ElbowCount == 0 &&
            RadiusViolationArcCount == 0);
        init => _isFullyRigidRevitBuild = value;
    }

    /// <summary>Подробный список обнаруженных проблем.</summary>
    public IReadOnlyList<FhRevitAssemblyIssue> Issues { get; init; } = Array.Empty<FhRevitAssemblyIssue>();
}

/// <summary>
/// Непрерывная горизонтальная часть одного контура на фиксированной отметке.
/// </summary>
public sealed record FhRevitFloorRun(double ElevationMm, FhCircuitLayout Path);

/// <summary>
/// Аналитический 3D-профиль вертикального подъёма уровней (<c>DualLayerSubSlab</c>) двумя штатными
/// отводами ≤ 45° и наклонной трубой между ними.
/// </summary>
public sealed record FhVerticalDualElbowProfile(
    double DeltaZMm,
    double BendRadiusMm,
    double ElbowAngleDeg,
    double StraightPipeMm,
    double HorizontalRunMm,
    double FirstApexOffsetMm,
    double SecondApexOffsetMm,
    double ApexToApex3dMm);

/// <summary>
/// Вертикальный переход между двумя последовательными горизонтальными частями.
/// В <see cref="Slot"/> координаты заданы как <c>(пробег, отметка)</c>, а не мировые XY.
/// </summary>
public sealed record FhRevitFloorTransition(
    int ProfileIndex,
    FhPoint OriginXY,
    FhPoint ForwardXY,
    FhSBendSlot Slot,
    [property: JsonPropertyName("dualElbow3d")] FhVerticalDualElbowProfile? DualElbow3d = null);

/// <summary>
/// Готовый к жёсткому построению контур этажа с привязкой к коллектору.
/// </summary>
public sealed record FhRevitFloorCircuit(
    string RoomId,
    int CircuitIndex,
    int SupplyPortIndex,
    int ReturnPortIndex,
    double PipeOuterDiameterMm,
    IReadOnlyList<FhRevitFloorRun> Runs,
    IReadOnlyList<FhRevitFloorTransition> Transitions)
{
    /// <summary>Идентификатор коллектора, к которому подключается контур.</summary>
    public string CollectorId { get; init; } = "C1";

    /// <summary>Суммарная смонтированная длина по всем горизонтальным частям и вертикальным уткам, мм.</summary>
    [JsonIgnore]
    public double LengthMm => Runs.Sum(r => r.Path.TotalLengthMm) + Transitions.Sum(t => t.Slot.AnalyticalLengthMm);
}

/// <summary>
/// Итоговый план жёсткой сборки всего этажа (<c>Pipe + Elbow + UTurn + SBend</c> без <c>FlexPipe</c>).
/// </summary>
public sealed record FhRevitFloorPlan(
    IReadOnlyList<FhRevitFloorCircuit> Circuits,
    FhRevitAssemblyReport Horizontal,
    FhRevitAssemblyReport? Vertical)
{
    /// <summary>Проходные отверстия (гильзы) в стенах при разгрузке узкой двери.</summary>
    public IReadOnlyList<FhWallPenetration> WallPenetrations { get; init; } = Array.Empty<FhWallPenetration>();

    /// <summary>Разрешена ли 100% жёсткая сборка без гибких труб и хорд.</summary>
    [JsonIgnore]
    public bool IsFullyRigidRevitBuild =>
        Circuits.Count > 0 &&
        Horizontal.IsFullyRigidRevitBuild &&
        (Vertical is null || Vertical.IsFullyRigidRevitBuild);
}

/// <summary>
/// Единый результат расчёта этажа через антикоррупционный адаптер:
/// результат ядра, время расчёта и (при валидном плане) готовый <see cref="FhRevitFloorPlan"/>.
/// </summary>
public sealed record FhFloorRoutingOutput(
    FhFloorLayoutResult Layout,
    FhRevitFloorPlan? RevitPlan,
    double CalcTimeMs,
    string? RevitPrepareError = null);
