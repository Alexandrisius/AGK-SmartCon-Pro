namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Подзона помещения, образованная автоматическими деформационными швами.
/// </summary>
public sealed record FhZonePartition(
    string ZoneId,
    int CircuitIndex,
    FhContour Polygon,
    IReadOnlyList<FhContour> Holes,
    double AreaMm2);

/// <summary>
/// Уровень серьёзности диагностического сообщения ядра.
/// </summary>
public enum FhDiagnosticSeverity
{
    /// <summary>Информационное сообщение.</summary>
    Info = 0,

    /// <summary>Предупреждение о допустимом отклонении или тесном режиме.</summary>
    Warning = 1,

    /// <summary>Критическая ошибка геометрии или топологии.</summary>
    Error = 2
}

/// <summary>
/// Структурированное диагностическое сообщение ядра с координатами проблемы.
/// </summary>
public sealed record FhDiagnostic(
    FhDiagnosticSeverity Severity,
    string Code,
    string Message,
    FhPoint? Location = null,
    double? MeasuredValue = null,
    double? LimitValue = null);

/// <summary>
/// Непокрытая или потерянная зона раскладки.
/// </summary>
public sealed record FhVanishZone(FhContour Zone, string Code, string Reason, double AreaMm2);

/// <summary>
/// Физически недостижимая зона помещения (острый клин, узкая ниша).
/// </summary>
public sealed record FhUnreachableZone(FhContour Zone, string Code, string Reason, double AreaMm2);

/// <summary>
/// Сводные метрики независимого верификатора ядра (поля имеют безопасные значения по умолчанию
/// для совместимости между версиями JSON).
/// </summary>
public sealed record FhLayoutMetrics
{
    /// <summary>Суммарная длина всех контуров, м.</summary>
    public double TotalPipeLengthM { get; init; }

    /// <summary>Теоретическая длина трассы, м.</summary>
    public double ExpectedLengthM { get; init; }

    /// <summary>Отношение фактической длины к ожидаемой.</summary>
    public double LengthRatio { get; init; }

    /// <summary>Длины отдельных контуров, м.</summary>
    public IReadOnlyList<double> CircuitLengthsM { get; init; } = Array.Empty<double>();

    /// <summary>Разброс длин контуров ±% от среднего.</summary>
    public double CircuitLengthSpreadPct { get; init; }

    /// <summary>Разброс эквивалентных гидравлических длин контуров <c>L_hyd</c>, ±% от среднего (<c>Q8</c>).</summary>
    public double HydraulicLengthSpreadPct { get; init; }

    /// <summary>Разброс прокси перепада давления контуров <c>ΔP_i ∝ L_hyd,i · G_i²</c>, ±% от среднего (<c>Q8</c>).</summary>
    public double PressureDropProxySpreadPct { get; init; }

    /// <summary>Количество пересечений активных веток.</summary>
    public int ProperCrossingsLoopLoop { get; init; }

    /// <summary>Количество пересечений транзитов с активными ветками.</summary>
    public int ProperCrossingsTransitLoop { get; init; }

    /// <summary>Минимальный зазор между ветками, мм.</summary>
    public double MinBranchClearanceMm { get; init; }

    /// <summary>Число нарушений минимального зазора.</summary>
    public int ClearanceViolations { get; init; }

    /// <summary>Число вылетов за стены.</summary>
    public int WallViolations { get; init; }

    /// <summary>Минимальный фактический радиус гибки, мм.</summary>
    public double MinRadiusFactMm { get; init; }

    /// <summary>Число нарушений минимального радиуса.</summary>
    public int RadiusViolations { get; init; }

    /// <summary>Число C1-изломов на стыках примитивов.</summary>
    public int C1KinkCount { get; init; }

    /// <summary>Максимальное отклонение параллельных веток от направления стен, градусы.</summary>
    public double MaxParallelDevDeg { get; init; }

    /// <summary>Число прямых сегментов.</summary>
    public int LineCount { get; init; }

    /// <summary>Число круговых дуг.</summary>
    public int ArcCount { get; init; }

    /// <summary>Доля длины дуг, %.</summary>
    public double ArcLengthPct { get; init; }

    /// <summary>Минимальная длина любого прямого сегмента, мм.</summary>
    public double MinAnyLineLengthMm { get; init; } = double.PositiveInfinity;

    /// <summary>Минимальная длина прямой между двумя соседними дугами, мм.</summary>
    public double MinStraightBetweenArcsMm { get; init; } = double.PositiveInfinity;

    /// <summary>Число коротких прямых (&lt; 2 мм) между дугами.</summary>
    public int ShortStraightBetweenArcsCount { get; init; }

    /// <summary>Минимальная длина хорды дуги, мм.</summary>
    public double MinArcChordMm { get; init; } = double.PositiveInfinity;

    /// <summary>Суммарный угол всех поворотов труб, градусы.</summary>
    public double TotalTurnAngleDeg { get; init; }

    /// <summary>Число штатных поворотных дуг.</summary>
    public int Turn90Count { get; init; }

    /// <summary>Число дуг специальных элементов (капля, омега-петля, S-связка).</summary>
    public int OmegaOrSBendCount { get; init; }

    /// <summary>Число логических 180°-разворотов по всем контурам.</summary>
    public int LogicalUTurnCount { get; init; }

    /// <summary>Максимум логических калачей в одном контуре.</summary>
    public int MaxUTurnsPerCircuit { get; init; }

    /// <summary>Число избыточных калачей сверх нормы.</summary>
    public int ExtraUTurnCount { get; init; }

    /// <summary>Число паразитных диагональных отрезков.</summary>
    public int SpuriousDiagonalCount { get; init; }

    /// <summary>Суммарная длина паразитных диагональных отрезков, мм.</summary>
    public double SpuriousDiagonalTotalLengthMm { get; init; }

    /// <summary>Максимальное соотношение сторон карт стяжки.</summary>
    public double MaxZoneAspectRatio { get; init; }

    /// <summary>Максимальная длина стороны карты стяжки, мм.</summary>
    public double MaxZoneSideMm { get; init; }

    /// <summary>Глобальное покрытие рабочей площади, %.</summary>
    public double GlobalCoveragePct { get; init; }

    /// <summary>Покрытие достижимой площади, %.</summary>
    public double ReachableCoveragePct { get; init; }

    /// <summary>Диаметр наибольшего пустого окна у стены, мм.</summary>
    public double MaxWallGapMm { get; init; }

    /// <summary>Диаметр наибольшего пустого окна в центре, мм.</summary>
    public double MaxCenterGapMm { get; init; }

    /// <summary>Ошибка сохранения площади при авторазбиении, %.</summary>
    public double AreaConservationErrPct { get; init; }

    /// <summary>Число ортогональных углов вне сетки G50.</summary>
    public int GridOffCorners { get; init; }

    /// <summary>Время генерации раскладки ядром, мс.</summary>
    public double CalcTimeMs { get; init; }

    /// <summary>95-й перцентиль отклонения локального шага в рантовой зоне, мм (<c>FM-04</c>).</summary>
    public double? PerimeterLocalGapP95DevMm { get; init; }

    /// <summary>Максимальный диаметр пустого окна в рантовой зоне, мм (<c>FM-04</c>).</summary>
    public double? PerimeterMaxCenterGapMm { get; init; }

    /// <summary>Подтверждено ли прохождение горячей подачи первой через рантовую зону (<c>FM-04</c>).</summary>
    public bool? PerimeterSupplyFirstOk { get; init; }

    /// <summary>Процент покрытия площади рантовой зоны, % (<c>FM-04</c>).</summary>
    public double? PerimeterCoveragePct { get; init; }
}

/// <summary>
/// Полный результат раскладки одного помещения из нативного ядра <c>agk_fh_core.dll</c>.
/// </summary>
public sealed record FhRoomLayoutResult
{
    /// <summary>Признак успешной генерации без критических ошибок.</summary>
    public bool Success { get; init; }

    /// <summary>Список сгенерированных контуров.</summary>
    public IReadOnlyList<FhCircuitLayout> Circuits { get; init; } = Array.Empty<FhCircuitLayout>();

    /// <summary>Список подзон (деформационных карт).</summary>
    public IReadOnlyList<FhZonePartition> Zones { get; init; } = Array.Empty<FhZonePartition>();

    /// <summary>Линии деформационных швов между подзонами.</summary>
    public IReadOnlyList<FhContour> ExpansionJointLines { get; init; } = Array.Empty<FhContour>();

    /// <summary>Потерянные или непокрытые зоны.</summary>
    public IReadOnlyList<FhVanishZone> VanishZones { get; init; } = Array.Empty<FhVanishZone>();

    /// <summary>Физически недостижимые зоны.</summary>
    public IReadOnlyList<FhUnreachableZone> UnreachableZones { get; init; } = Array.Empty<FhUnreachableZone>();

    /// <summary>Диагностические сообщения ядра.</summary>
    public IReadOnlyList<FhDiagnostic> Diagnostics { get; init; } = Array.Empty<FhDiagnostic>();

    /// <summary>Сводные метрики верификатора.</summary>
    public FhLayoutMetrics Metrics { get; init; } = new();

    /// <summary>Точные скалярные сводки контуров для расчёта гидравлики и спецификации в превью комнаты.</summary>
    public IReadOnlyList<FhCircuitSpecSummary> CircuitSpecSummaries { get; init; } = Array.Empty<FhCircuitSpecSummary>();

    /// <summary>Вычисленная геометрия рантовых (краевых) зон с 45°-стыками (<c>FM-04</c>).</summary>
    public IReadOnlyList<FhPerimeterZoneGeometry>? PerimeterZones { get; init; }
}
