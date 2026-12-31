namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Предпочтительная ориентация деформационных швов при разбиении многоконтурного помещения (<c>CORE-02</c>).
/// Числовые значения строго соответствуют <c>ZoneSplitOrientation</c> нативного ядра.
/// </summary>
public enum FhZoneSplitOrientation
{
    /// <summary>Автоматический выбор ориентации швов ядром (100% совместимо с прежним поведением).</summary>
    Auto = 0,

    /// <summary>Горизонтальные деформационные швы (вдоль мировой оси X).</summary>
    Horizontal = 1,

    /// <summary>Вертикальные деформационные швы (вдоль мировой оси Y).</summary>
    Vertical = 2
}

/// <summary>
/// Сохраняемый индивидуальный отступ труб от конкретного ребра контура помещения (<c>OverrideOffsetMm</c>).
/// Полезен для участков под внутрипольными конвекторами, витражами или шахтами без включения ранта.
/// </summary>
/// <param name="EdgeIndex">Индекс ребра внешнего контура помещения (0..N−1).</param>
/// <param name="OffsetMm">Индивидуальный отступ от стены, мм.</param>
public sealed record FhEdgeOverrideOffsetSetting(
    int EdgeIndex,
    double OffsetMm);

/// <summary>
/// Тип инженерной рекомендации советника межкомнатной балансировки коллектора (<c>CORE-06</c>).
/// </summary>
public enum FhFloorBalanceSuggestionKind
{
    /// <summary>Объединить короткую комнату со смежной через общую дверь (<c>continueFromParentCircuit = true</c>).</summary>
    MergeWithAdjacentRoom = 0,

    /// <summary>Уменьшить шаг укладки в коротком контуре (например, 250 → 150 мм).</summary>
    ReducePitch = 1,

    /// <summary>Увеличить число контуров в перегруженной длинной комнате (при запасе выходов коллектора).</summary>
    IncreaseCircuitCount = 2,

    /// <summary>Переназначить пограничную комнату на соседний коллектор с подходящей медианой длин.</summary>
    MoveBoundaryRoomToCollector = 3
}

/// <summary>
/// Сводка межкомнатного баланса контуров одного коллекторного шкафа (<c>CORE-06</c>).
/// </summary>
/// <param name="CollectorId">Идентификатор коллектора (<c>C1</c>, <c>C2</c>…).</param>
/// <param name="CircuitCount">Общее число контуров, подключённых к коллектору.</param>
/// <param name="MinLengthM">Минимальная полная длина контура на коллекторе, м.</param>
/// <param name="MaxLengthM">Максимальная полная длина контура на коллекторе, м.</param>
/// <param name="MedianLengthM">Медианная полная длина контура на коллекторе, м.</param>
/// <param name="SpreadPct">Межкомнатный разброс длин <c>(max − min) / max × 100</c>, %.</param>
public sealed record FhCollectorBalanceSummary(
    string CollectorId,
    int CircuitCount,
    double MinLengthM,
    double MaxLengthM,
    double MedianLengthM,
    double SpreadPct);

/// <summary>
/// Количественно обоснованная рекомендация по улучшению межкомнатного баланса коллектора (<c>CORE-06</c>).
/// </summary>
/// <param name="Kind">Категория инженерного действия.</param>
/// <param name="CollectorId">Идентификатор коллектора исходного помещения.</param>
/// <param name="RoomId">Идентификатор помещения, вызывающего перекос баланса.</param>
/// <param name="TargetRoomId">Смежная комната-партнёр при <see cref="FhFloorBalanceSuggestionKind.MergeWithAdjacentRoom"/>.</param>
/// <param name="TargetCollectorId">Целевой коллектор при <see cref="FhFloorBalanceSuggestionKind.MoveBoundaryRoomToCollector"/>.</param>
/// <param name="CurrentLengthM">Текущая полная длина контура (или средняя длина контуров комнаты), м.</param>
/// <param name="CollectorMedianLengthM">Медианная длина контуров данного коллектора, м.</param>
/// <param name="SuggestedPitchMm">Рекомендуемый шаг укладки, мм (для <see cref="FhFloorBalanceSuggestionKind.ReducePitch"/>).</param>
/// <param name="EstimatedNewLengthM">Оценочная новая длина контура после применения рекомендации, м.</param>
/// <param name="EstimatedSpreadReductionPct">Ожидаемое снижение разброса длин на коллекторе, %.</param>
/// <param name="Reason">Локализованное пояснение рекомендации для проектировщика.</param>
public sealed record FhFloorBalanceSuggestion(
    FhFloorBalanceSuggestionKind Kind,
    string CollectorId,
    string RoomId,
    string? TargetRoomId,
    string? TargetCollectorId,
    double CurrentLengthM,
    double CollectorMedianLengthM,
    double? SuggestedPitchMm,
    double? EstimatedNewLengthM,
    double EstimatedSpreadReductionPct,
    string Reason);

/// <summary>
/// Полный отчёт советника межкомнатной балансировки этажа (<c>CORE-06</c>).
/// </summary>
/// <param name="Collectors">Статистика баланса по каждому коллектору (отсортирована по <c>CollectorId</c>).</param>
/// <param name="Suggestions">Рекомендации, отсортированные ядром по убыванию ожидаемого эффекта.</param>
public sealed record FhFloorBalanceAdvice(
    IReadOnlyList<FhCollectorBalanceSummary> Collectors,
    IReadOnlyList<FhFloorBalanceSuggestion> Suggestions);

/// <summary>
/// Снимок статистики попаданий и промахов 5-уровневого инкрементального кэша этажа (<c>FM-07</c>).
/// </summary>
/// <param name="L0Hits">Попадания на уровне <c>L0</c> (весь этаж без изменений).</param>
/// <param name="L0Misses">Промахи на уровне <c>L0</c>.</param>
/// <param name="L1Hits">Попадания на уровне <c>L1</c> (независимая компонента коллекторов).</param>
/// <param name="L1Misses">Промахи на уровне <c>L1</c>.</param>
/// <param name="L2Hits">Попадания на уровне <c>L2</c> (подграф одного коллектора).</param>
/// <param name="L2Misses">Промахи на уровне <c>L2</c>.</param>
/// <param name="L3Hits">Попадания на уровне <c>L3</c> (отдельное помещение в дереве).</param>
/// <param name="L3Misses">Промахи на уровне <c>L3</c>.</param>
/// <param name="L5Hits">Попадания на уровне <c>L5</c> (группа упругого формования транзитов).</param>
/// <param name="L5Misses">Промахи на уровне <c>L5</c>.</param>
/// <param name="TotalHits">Суммарное число кэш-попаданий по всем уровням DAG.</param>
/// <param name="TotalMisses">Суммарное число промахов по всем уровням DAG.</param>
public sealed record FhFloorCacheStats(
    ulong L0Hits,
    ulong L0Misses,
    ulong L1Hits,
    ulong L1Misses,
    ulong L2Hits,
    ulong L2Misses,
    ulong L3Hits,
    ulong L3Misses,
    ulong L5Hits,
    ulong L5Misses,
    ulong TotalHits,
    ulong TotalMisses);
