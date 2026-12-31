using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.UI.FloorHeating;

/// <summary>
/// Краткая геометрия помещения/пространства для отображения на SVG-плане и таблицы в <c>WebView2</c>.
/// </summary>
public sealed record FhUiRoomSnapshot
{
    /// <summary>Стабильный ключ помещения (<c>R_...</c>).</summary>
    public string RoomId { get; init; } = string.Empty;

    /// <summary>Номер помещения в Revit.</summary>
    public string Number { get; init; } = string.Empty;

    /// <summary>Имя помещения в Revit.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Площадь помещения, м².</summary>
    public double AreaM2 { get; init; }

    /// <summary>Внешний контур помещения в мм (правая СК Revit).</summary>
    public IReadOnlyList<FhPoint> Boundary { get; init; } = Array.Empty<FhPoint>();

    /// <summary>Внутренние вырезы/колонны в мм.</summary>
    public IReadOnlyList<IReadOnlyList<FhPoint>> Holes { get; init; } = Array.Empty<IReadOnlyList<FhPoint>>();

    /// <summary>Индексы наружных стен/витражей контура <see cref="Boundary"/> (автоопределение для <c>FM-04</c>).</summary>
    public IReadOnlyList<int> ExteriorEdgeIndices { get; init; } = Array.Empty<int>();

    /// <summary>ElementId элемента в Revit.</summary>
    public long ElementId { get; init; }
}

/// <summary>
/// Покомнатные метрики разброса и гидравлической телеметрии контуров (<c>Q8</c>) для интерфейса <c>WebView2</c>.
/// </summary>
/// <param name="LengthSpreadPct">Разброс геометрических длин контуров комнаты, ±%.</param>
/// <param name="HydraulicLengthSpreadPct">Разброс эквивалентных гидравлических длин <c>L_hyd</c>, ±%.</param>
/// <param name="PressureDropProxySpreadPct">Разброс прокси перепада давления <c>ΔP_i ∝ L_hyd,i · G_i²</c>, ±%.</param>
/// <param name="MinHydLengthM">Минимальная эквивалентная гидравлическая длина в комнате, м.</param>
/// <param name="MaxHydLengthM">Максимальная эквивалентная гидравлическая длина в комнате, м.</param>
/// <param name="ElbowCount">Суммарное число отводов во всех контурах комнаты.</param>
/// <param name="UTurnCount">Суммарное число 180°-калачей во всех контурах комнаты.</param>
public sealed record FhUiRoomSpreadMetrics(
    double LengthSpreadPct,
    double? HydraulicLengthSpreadPct,
    double? PressureDropProxySpreadPct,
    double? MinHydLengthM,
    double? MaxHydLengthM,
    int ElbowCount,
    int UTurnCount);

/// <summary>
/// Сводная спецификация по расчётным формулам ADSK для сравнения с моделью Revit.
/// </summary>
public sealed record FhUiSpecTotals
{
    /// <summary>Длина прямых участков труб, м.</summary>
    public double StraightPipeM { get; init; }

    /// <summary>Длина дуг отводов, м.</summary>
    public double ElbowsM { get; init; }

    /// <summary>Число отводов.</summary>
    public int ElbowCount { get; init; }

    /// <summary>Длина U-калачей, м.</summary>
    public double UTurnsM { get; init; }

    /// <summary>Число U-калачей.</summary>
    public int UTurnCount { get; init; }

    /// <summary>Длина плоских S-уток, м.</summary>
    public double PlanSBendsM { get; init; }

    /// <summary>Число плоских S-уток.</summary>
    public int PlanSBendCount { get; init; }

    /// <summary>Длина вертикальных S-уток переходов ΔZ, м.</summary>
    public double VerticalSBendsM { get; init; }

    /// <summary>Число вертикальных S-уток.</summary>
    public int VerticalSBendCount { get; init; }

    /// <summary>Итоговая расчётная длина с учётом всех фитингов, м.</summary>
    public double TotalM { get; init; }
}

/// <summary>
/// Упрощённый примитив для мгновенной SVG-отрисовки в <c>WebView2</c>.
/// </summary>
public sealed record FhUiSvgSegment(
    string Kind,
    double X1,
    double Y1,
    double X2,
    double Y2,
    double Cx = 0,
    double Cy = 0,
    double R = 0,
    double StartAngle = 0,
    double SweepAngle = 0,
    string Role = "LoopSupply");

/// <summary>
/// Одна контурная линия (подача/обратка/переход) для SVG-плана и анимации потока.
/// </summary>
public sealed record FhUiCircuitDrawData(
    string CollectorId,
    string RoomId,
    int CircuitIndex,
    double TotalLengthM,
    bool IsTransit,
    IReadOnlyList<FhUiSvgSegment> Segments);

/// <summary>
/// Состояние совместимости одного типа трубы (<c>PipeType</c>) проекта Revit для вкладки «Трубы и системы».
/// </summary>
public sealed record FhUiPipeTypeInfo(
    string Name,
    bool IsSmartConManaged,
    bool HasCompatibleElbow,
    IReadOnlyList<int> AvailableDiametersMm,
    string? Warning);

/// <summary>
/// Информация об одном типе трубопроводной системы (<c>PipingSystemType</c>) проекта Revit.
/// </summary>
public sealed record FhUiSystemTypeInfo(
    string Name,
    string Classification);

/// <summary>
/// Начальная инициализация WebView2-приложения при открытии окна.
/// </summary>
public sealed record FhUiInitPayload
{
    /// <summary>Имя активного документа Revit.</summary>
    public string DocumentTitle { get; init; } = string.Empty;

    /// <summary>Тип выбранных элементов (<c>Room</c> или <c>Space</c>).</summary>
    public string SpatialKind { get; init; } = "Room";

    /// <summary>Настройки проекта (восстановленные из <c>ExtensibleStorage</c> или по умолчанию).</summary>
    public FhProjectSettings Settings { get; init; } = new();

    /// <summary>Снимки геометрии всех выбранных помещений/пространств.</summary>
    public IReadOnlyList<FhUiRoomSnapshot> Rooms { get; init; } = Array.Empty<FhUiRoomSnapshot>();

    /// <summary>Автоматически найденные двери между помещениями.</summary>
    public IReadOnlyList<FhDoorPortal> Doors { get; init; } = Array.Empty<FhDoorPortal>();

    /// <summary>Каталог пресетов напольных покрытий.</summary>
    public IReadOnlyList<FhFloorCoveringPreset> CoveringPresets { get; init; } = FhFloorCoveringCatalog.Presets;

    /// <summary>Доступные типы труб в проекте Revit.</summary>
    public IReadOnlyList<string> PipeTypes { get; init; } = Array.Empty<string>();

    /// <summary>Детальная диагностика совместимости каждого типа трубы проекта.</summary>
    public IReadOnlyList<FhUiPipeTypeInfo> PipeTypeInfos { get; init; } = Array.Empty<FhUiPipeTypeInfo>();

    /// <summary>Доступные типы систем в проекте Revit.</summary>
    public IReadOnlyList<string> SystemTypes { get; init; } = Array.Empty<string>();

    /// <summary>Список типов систем проекта с их классификацией (<c>SupplyHydronic</c> / <c>ReturnHydronic</c> / <c>Other</c>).</summary>
    public IReadOnlyList<FhUiSystemTypeInfo> SystemTypeInfos { get; init; } = Array.Empty<FhUiSystemTypeInfo>();

    /// <summary>Автоматически подобранное имя системы подачи проекта (если найдено).</summary>
    public string? SuggestedSupplySystemName { get; init; }

    /// <summary>Автоматически подобранное имя системы обратки проекта (если найдено).</summary>
    public string? SuggestedReturnSystemName { get; init; }

    /// <summary>Фактическая спецификация последней генерации в Revit (если есть).</summary>
    public FhRevitSpecSummary? LastRevitSpec { get; init; }

    /// <summary>Текущий статус оффлайн-лицензии Ed25519.</summary>
    public FhLicenseStatus? LicenseStatus { get; init; }

    /// <summary>Тёмная ли тема по умолчанию.</summary>
    public bool IsDarkTheme { get; init; } = true;
}

/// <summary>
/// Результат расчёта (геометрия + Valtec + гидравлика + спецификация) для отправки в <c>WebView2</c>.
/// </summary>
public sealed record FhUiComputeResponse
{
    /// <summary>Успешность маршрутизации ядра.</summary>
    public bool CoreSuccess { get; init; }

    /// <summary>Признак 100% жёсткой сборки Revit (без гибких вставок).</summary>
    public bool IsFullyRigid { get; init; }

    /// <summary>Время расчёта ядра + физики, мс.</summary>
    public double CalcTimeMs { get; init; }

    /// <summary>Диагностические сообщения ядра и расчёта.</summary>
    public IReadOnlyList<FhDiagnostic> Diagnostics { get; init; } = Array.Empty<FhDiagnostic>();

    /// <summary>Объединённые смежные помещения (<c>child → parent</c>).</summary>
    public IReadOnlyDictionary<string, string> ContinuedRooms { get; init; } = new Dictionary<string, string>();

    /// <summary>Дочерние смежные помещения, подключённые к контурам родителя (<c>parent → [children]</c>).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ContinuedChildrenByRoom { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Фактическое распределение помещений по коллекторам из результата ядра (<c>roomId → collectorId</c>).</summary>
    public IReadOnlyDictionary<string, string> RoomCollectorIds { get; init; } = new Dictionary<string, string>();

    /// <summary>Идентификаторы помещений, фактически обогреваемых транзитными магистралями (<c>FM-05B</c>).</summary>
    public IReadOnlyList<string> HeatedByTransitsRoomIds { get; init; } = Array.Empty<string>();

    /// <summary>Число независимых греющих областей (<c>HeatingAreas</c>) в каждом помещении (<c>FM-05B</c>).</summary>
    public IReadOnlyDictionary<string, int> HeatingAreaCountByRoom { get; init; } = new Dictionary<string, int>();

    /// <summary>Покомнатные Q8-метрики разброса длин, <c>L_hyd</c>, <c>ΔP</c>-прокси и количества фитингов.</summary>
    public IReadOnlyDictionary<string, FhUiRoomSpreadMetrics> RoomSpreadMetrics { get; init; } =
        new Dictionary<string, FhUiRoomSpreadMetrics>();

    /// <summary>Рекомендации советника межкомнатной балансировки коллекторов (<c>CORE-06</c>).</summary>
    public FhFloorBalanceAdvice? BalanceAdvice { get; init; }

    /// <summary>Статистика попаданий и промахов активной сессии инкрементального кэша (<c>FM-07</c>).</summary>
    public FhFloorCacheStats? CacheStats { get; init; }

    /// <summary>Фактические направления выхода коллекторов.</summary>
    public IReadOnlyDictionary<string, FhPoint> CollectorForwardDirs { get; init; } = new Dictionary<string, FhPoint>();

    /// <summary>Проходные отверстия (гильзы) в стенах при разгрузке узкой двери.</summary>
    public IReadOnlyList<FhWallPenetration> WallPenetrations { get; init; } = Array.Empty<FhWallPenetration>();

    /// <summary>Вычисленные ядром 45°-трапеции рантовых (краевых) зон по идентификаторам помещений (<c>FM-04</c>).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<FhPerimeterZoneGeometry>> PerimeterZonesByRoom { get; init; } =
        new Dictionary<string, IReadOnlyList<FhPerimeterZoneGeometry>>();

    /// <summary>SVG-данные всех транзитов и контуров.</summary>
    public IReadOnlyList<FhUiCircuitDrawData> Circuits { get; init; } = Array.Empty<FhUiCircuitDrawData>();

    /// <summary>Результаты теплотехнического расчёта по каждой комнате.</summary>
    public IReadOnlyList<FhRoomThermalResult> ThermalResults { get; init; } = Array.Empty<FhRoomThermalResult>();

    /// <summary>Детализированная гидравлика по каждому контуру.</summary>
    public IReadOnlyList<FhDetailedCircuitHydraulics> Hydraulics { get; init; } = Array.Empty<FhDetailedCircuitHydraulics>();

    /// <summary>Сводная расчётная спецификация длин и фитингов.</summary>
    public FhUiSpecTotals SpecTotals { get; init; } = new();

    /// <summary>Фактическая спецификация из Revit (если уже строили).</summary>
    public FhRevitSpecSummary? RevitSpec { get; init; }

    /// <summary>Актуальный статус лицензии (заполняется при отказе лицензирования во время сборки).</summary>
    public FhLicenseStatus? LicenseStatus { get; init; }

    /// <summary>Код ошибки лицензии (<c>LICENSE_*</c>), если построение заблокировано.</summary>
    public string? LicenseErrorCode { get; init; }

    /// <summary>Краткое сообщение об операции (для статуса).</summary>
    public string? StatusMessage { get; init; }

    /// <summary>Обновлённый список типов труб проекта (заполняется после <c>BuildInRevitAsync</c>).</summary>
    public IReadOnlyList<FhUiPipeTypeInfo>? PipeTypeInfos { get; init; }

    /// <summary>Обновлённый список типов систем проекта (заполняется после <c>BuildInRevitAsync</c>).</summary>
    public IReadOnlyList<FhUiSystemTypeInfo>? SystemTypeInfos { get; init; }

    /// <summary>Обновлённое имя рекомендованной системы подачи после <c>BuildInRevitAsync</c>.</summary>
    public string? SuggestedSupplySystemName { get; init; }

    /// <summary>Обновлённое имя рекомендованной системы обратки после <c>BuildInRevitAsync</c>.</summary>
    public string? SuggestedReturnSystemName { get; init; }
}

/// <summary>
/// Сообщение от JavaScript в WPF-хост окна тёплого пола.
/// </summary>
public sealed record FhUiBridgeRequest
{
    /// <summary>Идентификатор запроса для сопоставления с ответом.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Тип команды: <c>init</c>, <c>compute</c>, <c>save</c>, <c>build</c>, <c>repick</c>, <c>clear</c>, <c>exportJson</c>, <c>licenseStatus</c>, <c>licenseRequest</c>, <c>licenseActivate</c>, <c>openTelegram</c>.</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>Актуальные настройки проекта (передаются для <c>compute</c>/<c>save</c>/<c>build</c>/<c>exportJson</c>).</summary>
    public FhProjectSettings? Settings { get; init; }

    /// <summary>Подписанный ключ лицензии <c>SC-LIC-...</c> для команды <c>licenseActivate</c>.</summary>
    public string? LicenseCode { get; init; }
}

/// <summary>
/// Ответ от WPF-хоста в JavaScript.
/// </summary>
public sealed record FhUiBridgeResponse
{
    /// <summary>Идентификатор исходного запроса.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Тип команды.</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>Признак успеха операции.</summary>
    public bool Ok { get; init; }

    /// <summary>Машиночитаемый код ошибки (например, <c>LICENSE_REQUIRED</c>).</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Сообщение об ошибке (если <see cref="Ok"/> == <c>false</c>).</summary>
    public string? Error { get; init; }

    /// <summary>Полезная нагрузка для <c>init</c> / <c>repick</c>.</summary>
    public FhUiInitPayload? InitPayload { get; init; }

    /// <summary>Полезная нагрузка для <c>compute</c> / <c>build</c>.</summary>
    public FhUiComputeResponse? ComputePayload { get; init; }

    /// <summary>Текстовый результат (путь сохранённого дампа, итог очистки и т.д.).</summary>
    public string? Message { get; init; }

    /// <summary>Данные коллектора, выбранного пользователем непосредственно в модели Revit.</summary>
    public FhCollectorSettings? CollectorPayload { get; init; }

    /// <summary>Актуальный статус оффлайн-лицензии.</summary>
    public FhLicenseStatus? LicenseStatus { get; init; }

    /// <summary>Сформированный код запроса <c>SC-REQ-...</c> для <c>licenseRequest</c>.</summary>
    public FhLicenseRequestResult? LicenseRequestPayload { get; init; }
}

/// <summary>
/// Интерфейс провайдера Revit-операций для окна <see cref="FloorHeatingWindow"/>
/// (разделяет <c>SmartCon.UI</c> от <c>RevitAPI</c> по Dependency Rule).
/// </summary>
public interface IFloorHeatingWindowHost
{
    /// <summary>Возвращает начальное состояние (комнаты, двери, настройки из ExtensibleStorage).</summary>
    Task<FhUiInitPayload> GetInitPayloadAsync();

    /// <summary>Выполняет мгновенный расчёт ядра + Valtec + гидравлики (в памяти, без транзакций Revit).</summary>
    Task<FhUiComputeResponse> ComputeAsync(FhProjectSettings settings);

    /// <summary>Сохраняет настройки проекта в <c>ExtensibleStorage</c> Revit (через <c>ExternalEvent</c>).</summary>
    Task<string> SaveSettingsAsync(FhProjectSettings settings);

    /// <summary>Повторно запрашивает выбор <c>Room</c> или <c>Space</c> в Revit (через <c>ExternalEvent</c>).</summary>
    Task<FhUiInitPayload> RepickElementsAsync();

    /// <summary>Запрашивает выбор существующего коллектора в модели Revit и возвращает его геометрию для плана.</summary>
    Task<FhCollectorSettings?> PickCollectorAsync();

    /// <summary>Строит трубы, отводы и калачи в модели Revit и возвращает сверку <c>ADSK_Количество</c>.</summary>
    Task<FhUiComputeResponse> BuildInRevitAsync(FhProjectSettings settings);

    /// <summary>Удаляет ранее сгенерированные элементы тёплого пола по скрытому маркеру.</summary>
    Task<string> ClearGeneratedAsync();

    /// <summary>Сохраняет JSON-дамп текущего расчёта в <c>FloorHeatingDumps</c> и возвращает путь.</summary>
    Task<string> ExportJsonDumpAsync(FhProjectSettings settings);

    /// <summary>Возвращает актуальный статус оффлайн-лицензии Ed25519.</summary>
    Task<FhLicenseStatus> GetLicenseStatusAsync();

    /// <summary>Формирует код запроса лицензии <c>SC-REQ-...</c> для текущей машины.</summary>
    Task<FhLicenseRequestResult> CreateLicenseRequestAsync();

    /// <summary>Проверяет и активирует подписанный ключ лицензии <c>SC-LIC-...</c>.</summary>
    Task<FhLicenseStatus> ActivateLicenseAsync(string licenseCode);
}
