---
module: floor-heating
---
# Модели и сервисы модуля FloorHeating (Тёплый пол)

> Загружать: при работе с модулем напольного отопления (`agk_fh_core.dll` v3.2, теплотехника EN 1264-3 / Valtec, гидравлика, планировщик жёсткой сборки Revit, инкрементальный кэш `FM-07` и советник балансировки `CORE-06`).
> Источник истины: `src/SmartCon.Core/Models/FloorHeating/` и `src/SmartCon.Core/Services/FloorHeating/`.

## FloorHeatingContractModels

Базовые геометрические примитивы и контракты контура: `FhPoint`, `FhContour`, `FhLineSegment`, `FhCircularArc` (с `[JsonPropertyName("arcKind")]`), `FhCircuitLayout` (с телеметрией рантовых/основных зон и `Q8`), `FhPerimeterZoneGeometry` (`FM-04`), `FhUTurnSlot`, `FhSBendSlot`, параметры раскладки `FhLayoutParams` (включая `SplitOrientation`, `PerimeterZoneMode`, `PerimeterSupplyFirst`, `SBendProfile` с базовым значением `SmoothMinRadius` и эквивалентные длины `Q8`), метаданные рёбер `FhEdgeMeta`, `FhEdgePerimeterZoneSpec` (`FM-04`), вырезы `FhHole` и `FhWarmPerimeterBandOptions`.

**Файл:** `Models/FloorHeating/FloorHeatingContractModels.cs`

---

## FloorHeatingResultModels

Модели результата раскладки одного помещения: `FhZonePartition`, `FhDiagnosticSeverity`, `FhDiagnostic`, `FhVanishZone`, `FhUnreachableZone`, `FhLayoutMetrics` (включая независимые метрики рантовых зон и гидравлический разброс), `FhRoomLayoutResult`.

**Файл:** `Models/FloorHeating/FloorHeatingResultModels.cs`

---

## FloorHeatingFloorModels

Модели графа этажа и жёсткого плана сборки Revit: `FhFloorGraph`, `FhFloorCollector` (включая `AllowRearWallExit` `FM-08`), `FhFloorRoom`, `FhDoorPortal`, `FhFloorLayoutResult` (включая `CircuitSpecSummaries`, `PreviewIsFullyRigid`, `BalanceAdvice`, `CacheStats`), `FhFloorRoomLayout` (`ForeignTransitLengthMm`/`AreaM2`, `PerimeterZones`, `HeatingAreas`), `FhWallPenetration`, `FhRevitFloorPlan`, `FhRevitFloorCircuit`, `FhRevitFloorTransition`, `FhVerticalDualElbowProfile` (`DualElbow3d`), `FhFloorRoutingOutput`.

**Файл:** `Models/FloorHeating/FloorHeatingFloorModels.cs`

---

## FloorHeatingBalanceAndCacheModels

Контракты v3.2 для ориентации деформационных швов (`CORE-02`), индивидуальных отступов стен, советника межкомнатной балансировки (`CORE-06`) и 5-уровневого кэша этажа (`FM-07`): `FhZoneSplitOrientation`, `FhEdgeOverrideOffsetSetting`, `FhFloorBalanceSuggestionKind`, `FhCollectorBalanceSummary`, `FhFloorBalanceSuggestion`, `FhFloorBalanceAdvice`, `FhFloorCacheStats`.

**Файл:** `Models/FloorHeating/FloorHeatingBalanceAndCacheModels.cs`

---

## FloorHeatingBuildModels

Опции и промежуточные планы построения 3D-геометрии Revit: `FhBuildOptions`, `FhCircuitBuildPlan`, `FhPipeSegmentPlan`, `FhElbowHint`, `FhUTurnInstancePlan`, `FhSBendInstancePlan` (с прямым пробросом `DualElbow3d`), `FhSpecialBendPlan`, `FhBuildIssue`, `FhCircuitBuildResult`, `FhLayoutBuildResult`.

**Файл:** `Models/FloorHeating/FloorHeatingBuildModels.cs`

---

## FloorHeatingProjectModels

Сохраняемый профиль настроек проекта в `ExtensibleStorage` (`FhProjectSettings`, `SchemaVersion = 3`, `SBendProfile = DualElbow`), настройки пирога `FhFloorPieSettings`, коллекторов `FhCollectorSettings` (`AllowRearWallExit`), помещений `FhRoomDesignSettings` (`SplitOrientation`, `EdgePerimeterZones`, `EdgeOverrideOffsets`, `ForcedCircuitCount`, `ContinueFromRoomId`), пресеты покрытий `FhFloorCoveringCatalog`.

**Файл:** `Models/FloorHeating/FloorHeatingProjectModels.cs`

---

## FloorHeatingFluidAndExclusionModels

Типы теплоносителей (`FhHeatCarrierType`: вода и гликоли 30–50%) и пользовательские зоны исключения (`FhManualExclusionZone` с опциональной тёплой полосой `WarmPerimeterBand`).

**Файл:** `Models/FloorHeating/FloorHeatingFluidAndExclusionModels.cs`

---

## FloorHeatingLicenseModels

Контракты встроенного лицензирования v5 (`FhLicenseStatus`, `FhLicenseRequestResult`, `FhLicenseErrorCodes`) для разделения бесплатного превью и лицензионного `OP_PREPARE_REVIT_FLOOR`.

**Файл:** `Models/FloorHeating/FloorHeatingLicenseModels.cs`

---

## FloorHeatingRoomProfileModels

Классификация помещений по категориям пребывания СП 60.13330 / ГОСТ 30494 (`FhRoomOccupancyKind`, профили пресетов температуры и шага).

**Файл:** `Models/FloorHeating/FloorHeatingRoomProfileModels.cs`

---

## FloorHeatingThermalHydraulicsModels

Результаты теплотехнического расчёта помещения (`FhRoomThermalResult`, включая раздельный расчёт рантовой и основной зон EN 1264-3) и детализированной гидравлики контура (`FhDetailedCircuitHydraulics`, включая `EquivalentHydraulicLengthM`, `SumZeta`, `RecommendedKv` и телеметрию ранта).

**Файл:** `Models/FloorHeating/FloorHeatingThermalHydraulicsModels.cs`

---

## NativeFloorHeatingBridge

P/Invoke-мост к нативной библиотеке `agk_fh_core.dll` v3.2 (`agk_fh_exec` / `agk_fh_free` в `try/finally`) для опкодов `OP_VERSION (0x1001)`, `OP_PREVIEW_ROOM (0x2011)`, `OP_PREVIEW_FLOOR (0x2021)`, `OP_PREPARE_REVIT_FLOOR (0x3031)` с предварительной валидацией `FloorHeatingInputValidator` и локализацией DoS-ошибок (`PAYLOAD_TOO_LARGE`, `LIMIT_EXCEEDED`).

**Файл:** `Services/FloorHeating/NativeFloorHeatingBridge.cs`

---

## NativeFloorHeatingBridge.License

Partial-расширение моста `NativeFloorHeatingBridge` для операций проверки статуса, генерации запроса и активации лицензии v5.

**Файл:** `Services/FloorHeating/NativeFloorHeatingBridge.License.cs`

---

## NativeFloorHeatingBridge.Session

Partial-расширение моста `NativeFloorHeatingBridge` для управления сессиями 5-уровневого инкрементального кэша `FM-07` (`0x2031` create, `0x2032` close с защитой от `sessionId == 0`, `0x2033` clear и передачей `arg2 = sessionId` в `0x2021`).

**Файл:** `Services/FloorHeating/NativeFloorHeatingBridge.Session.cs`

---

## NativeFloorPreviewSession

Потокобезопасная реализация `IFloorPreviewSession` с сериализацией вызовов (`SemaphoreSlim`), защитой от TOCTOU между `Clear()` / `Dispose()` и активными вызовами `OP_PREVIEW_FLOOR` и отложенным нативным закрытием `0x2032`.

**Файл:** `Services/FloorHeating/NativeFloorPreviewSession.cs`

---

## FloorHeatingCoreAdapter

Антикоррупционный адаптер (`IFloorHeatingCoreAdapter`) над `NativeFloorHeatingBridge`: создание сессий превью `FM-07`, маршрутизация комнаты/этажа и строгая лицензионная подготовка `FhRevitFloorPlan`.

**Файл:** `Services/FloorHeating/FloorHeatingCoreAdapter.cs`

---

## FloorHeatingInputValidator

Рекурсивный валидатор конечности всех чисел (`!NaN && !Infinity`) и `null`-элементов в `FhRoomLayoutRequest` и `FhFloorGraph` перед сериализацией и вызовом C-ABI v2.

**Файл:** `Services/FloorHeating/FloorHeatingInputValidator.cs`

---

## FloorHeatingDiagnosticLocalizer

Полный русский словарь локализации кодов диагностик ядра (включая коды v2.7–v3.2 и `stealth-strings` алиасы `F_RING_SPLIT`, `F_ALT_TREE`, `F_SPLIT_FEED`, `H_SPAN`), FFI-ошибок (`PAYLOAD_TOO_LARGE`, `LIMIT_EXCEEDED`), замечаний аудитора сборки и рекомендаций советника балансировки `CORE-06` (`LocalizeBalanceAdvice`).

**Файл:** `Services/FloorHeating/FloorHeatingDiagnosticLocalizer.cs`

---

## FloorHeatingJsonSerializer

Единый `System.Text.Json`-сериализатор контрактов FloorHeating (`camelCase`, `PropertyNameCaseInsensitive`, `JsonStringEnumConverter`, `AllowNamedFloatingPointLiterals`), миграция старых `FhProjectSettings` на `SBendProfile.DualElbow` и экспорт JSON-дампов.

**Файл:** `Services/FloorHeating/FloorHeatingJsonSerializer.cs`

---

## FloorHeatingPlacementHelper

Чистые геометрические алгоритмы этажной раскладки: `NormalizeCollectorPlacement` для стен под произвольным углом (`SE(2)` / `FM-08`) с обходом дверей на ребре и `DetectGeometricExteriorEdges` (геометрический fallback наружных стен для `FM-04`).

**Файл:** `Services/FloorHeating/FloorHeatingPlacementHelper.cs`

---

## FloorHeatingRevitPlanBuilder

Чистый (без Revit API) построитель плана жёсткой сборки труб, отводов, U-калачей и вертикальных 3D-переходов (`BuildFloorTransitionPlan` с прямым пробросом `DualElbow3d`), единицы измерения `MmToFeet` / `FeetToMm` (I-02).

**Файл:** `Services/FloorHeating/FloorHeatingRevitPlanBuilder.cs`

---

## FloorHeatingRevitPlanBuilder.DualElbow

Partial-расширение `FloorHeatingRevitPlanBuilder` для разложения горизонтальных смещений в пару штатных отводов и прямую трубу без S-уток.

**Файл:** `Services/FloorHeating/FloorHeatingRevitPlanBuilder.DualElbow.cs`

---

## FloorHeatingSBendDecomposer

Аналитический расчётчик геометрии перехода из двух отводов заданного радиуса и прямой наклонной вставки (резервный путь для старых планов без `DualElbow3d`).

**Файл:** `Services/FloorHeating/FloorHeatingSBendDecomposer.cs`

---

## FloorHeatingHydraulicsEngine

Детализированный гидравлический движок (Дарси–Вейсбах / Colebrook–White, `Σζ` по отводам/калачам/3D-переходам `DualElbow3d`, `EvaluateFloor`, бесплатное `EvaluateFloorPreview` по `CircuitSpecSummaries`, балансировка и преднастройка `Kv`, проброс `EquivalentHydraulicLengthM` и телеметрии ранта).

**Файл:** `Services/FloorHeating/FloorHeatingHydraulicsEngine.cs`

---

## FloorHeatingHydraulicsEngine.Physics

Partial-расширение `FloorHeatingHydraulicsEngine`: формулы коэффициента трения `ComputeFrictionFactor`, местных сопротивлений `ComputeSmoothBendZeta` и эталонных эквивалентных длин Идельчика (`Q8`).

**Файл:** `Services/FloorHeating/FloorHeatingHydraulicsEngine.Physics.cs`

---

## FloorHeatingFluidCatalog

Теплофизические свойства теплоносителей (вода и водные растворы пропилен-/этиленгликоля 30–50% по температуре).

**Файл:** `Services/FloorHeating/FloorHeatingFluidCatalog.cs`

---

## FloorHeatingThermalEngine

Теплотехнический расчёт помещения по методикам Valtec / EN 1264-3, включая раздельный расчёт рантовой (`t_p,max = 35 °C`) и основной зон (`CalculateRoomWithPerimeterZone`).

**Файл:** `Services/FloorHeating/FloorHeatingThermalEngine.cs`

---

## FloorHeatingTransitThermalEngine

Учёт теплопоступлений от чужих и собственных транзитных магистралей (`Q7` `ForeignTransitLengthMm` / `ForeignTransitAreaM2`) и корректировка расчётной нагрузки помещений этажа.

**Файл:** `Services/FloorHeating/FloorHeatingTransitThermalEngine.cs`

---

## FloorHeatingTransitThermalEngine.Physics

Partial-расширение `FloorHeatingTransitThermalEngine`: расчёт удельной теплоотдачи изолированных/открытых транзитных труб в однослойной и двухслойной схемах.

**Файл:** `Services/FloorHeating/FloorHeatingTransitThermalEngine.Physics.cs`

---

## FloorHeatingAutoPitchEngine

Автоматический подбор минимально необходимого шага трубы (`250 → 200 → 150 → 100 мм`) по теплотехнике с учётом покрытия, температуры поверхности и ограничений перегрева.

**Файл:** `Services/FloorHeating/FloorHeatingAutoPitchEngine.cs`
