using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.Interfaces;

/// <summary>
/// Тонкий антикоррупционный интерфейс (Anti-Corruption Layer) над нативным Rust-ядром
/// расчёта тёплого пола (<c>agk_fh_core.dll</c>). Гарантирует изоляцию P/Invoke-границы
/// от <c>SmartCon.Revit</c>, UI и прикладных модулей.
/// </summary>
public interface IFloorHeatingCoreAdapter
{
    /// <summary>
    /// Рассчитывает раскладку одного помещения in-memory без JSON round-trip.
    /// </summary>
    FhRoomLayoutResult GenerateRoom(
        FhRoomLayoutRequest request,
        bool runFullVerification = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Рассчитывает этаж с <c>1…N</c> коллекторами через <c>CorridorRiverRouter</c>
    /// и при успешной независимой проверке готовит жёсткий план <see cref="FhRevitFloorPlan"/>
    /// (<c>Pipe + Elbow + UTurn + SBend</c> без <c>FlexPipe</c>).
    /// </summary>
    FhFloorRoutingOutput RouteFloor(
        FhFloorGraph graph,
        bool prepareRevitPlan = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Подготавливает жёсткий план сборки <see cref="FhRevitFloorPlan"/> из уже рассчитанного этажа.
    /// При нарушении геометрии или коннекторов возвращает <c>null</c> и текст причины в <paramref name="error"/>.
    /// </summary>
    FhRevitFloorPlan? TryPrepareRevitFloorPlan(
        FhFloorGraph graph,
        FhFloorLayoutResult layout,
        out string? error);
}
