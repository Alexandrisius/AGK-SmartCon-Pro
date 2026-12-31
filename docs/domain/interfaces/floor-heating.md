---
module: floor-heating-interfaces
---
# Интерфейсы модуля FloorHeating (Тёплый пол)

> Загружать: при реализации или вызове сервисов расчёта, кэширования превью, загрузки встроенных семейств и 3D-построения водяного тёплого пола.
> Источник истины: `src/SmartCon.Core/Services/Interfaces/`.

## IFloorHeatingCoreAdapter

Тонкий антикоррупционный интерфейс (ACL) над нативным Rust-ядром `agk_fh_core.dll` v3.2.

**Файл:** `Services/Interfaces/IFloorHeatingCoreAdapter.cs`

```csharp
public interface IFloorHeatingCoreAdapter
{
    FhRoomLayoutResult GenerateRoom(FhRoomLayoutRequest request, bool runFullVerification = true, CancellationToken cancellationToken = default);
    IFloorPreviewSession CreatePreviewSession();
    FhFloorRoutingOutput RouteFloor(FhFloorGraph graph, bool prepareRevitPlan = true, CancellationToken cancellationToken = default);
    FhFloorRoutingOutput RouteFloor(FhFloorGraph graph, IFloorPreviewSession? previewSession, bool prepareRevitPlan = true, CancellationToken cancellationToken = default);
    FhRevitFloorPlan? TryPrepareRevitFloorPlan(FhFloorGraph graph, FhFloorLayoutResult layout, out string? error);
}
```

---

## IFloorPreviewSession

Управляемая сессия 5-уровневого инкрементального кэша этажа (`FM-07`, `FloorCache`) на время жизни окна превью.

**Файл:** `Services/Interfaces/IFloorPreviewSession.cs`

```csharp
public interface IFloorPreviewSession : IDisposable
{
    ulong? SessionId { get; }
    bool IsActive { get; }
    void Clear();
}
```

---

## IFloorHeatingLayoutBuilder

Сервис жёсткого 3D-построения труб, отводов, параметрических U-калачей и вертикальных 3D-переходов `DualElbow` в Revit (без `FlexPipe` и S-уток).

**Файл:** `Services/Interfaces/IFloorHeatingLayoutBuilder.cs`

```csharp
public interface IFloorHeatingLayoutBuilder
{
    FhLayoutBuildResult Build(Document doc, FhRoomLayoutResult layout, FhBuildOptions? options = null);
    FhLayoutBuildResult BuildFloorPlan(Document doc, FhRevitFloorPlan floorPlan, FhBuildOptions? options = null);
    FhLayoutBuildResult BuildFromJson(Document doc, string layoutJson, FhBuildOptions? options = null);
    int ClearGenerated(Document doc, string generationTag);
}
```

---

## IFloorHeatingFamilyProvider

Провайдер встроенных семейств тёплого пола (PEX-отвод, омега-калач, маркер расхода) и правил трассировки `PipeType`.

**Файл:** `Services/Interfaces/IFloorHeatingFamilyProvider.cs`

```csharp
public interface IFloorHeatingFamilyProvider
{
    ElementId? EnsureFamilyLoadedFromResource(Document doc, string familyName, Assembly resourceAssembly, string manifestResourceName);
    ElementId? LoadFamilyFromFile(Document doc, string rfaFilePath);
    bool TryAssignElbowRoutingRule(Document doc, ElementId pipeTypeId, ElementId elbowSymbolId, string ruleDescription = "SmartCon PEX Bend");
    ElementId? FindFittingSymbolId(Document doc, string familyName, int? preferredNominalMm = null);
}
```

---

## IFloorHeatingPhysicsCalculator

Точка расширения для теплотехнического и гидравлического расчёта контуров поверх фактических длин и фитингов (включает DTO `FhCircuitPhysicsInput` и `FhCircuitPhysicsResult`).

**Файл:** `Services/Interfaces/IFloorHeatingPhysicsCalculator.cs`

```csharp
public interface IFloorHeatingPhysicsCalculator
{
    IReadOnlyList<FhCircuitPhysicsResult> Evaluate(IReadOnlyList<FhCircuitPhysicsInput> circuits);
}
```
