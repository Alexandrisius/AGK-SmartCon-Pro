using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.Interfaces;

/// <summary>
/// Входные данные одного контура для расчётного модуля теплотехники и гидравлики (EN 1264 / СП 60.13330).
/// </summary>
public sealed record FhCircuitPhysicsInput(
    string CollectorId,
    string RoomId,
    int CircuitIndex,
    double TotalLengthMm,
    double PipeOuterDiameterMm,
    double PitchMm,
    double RoomHeatLossWatts,
    int Elbow90Count,
    int UTurnCount,
    int SBendCount,
    int VerticalTransitionCount);

/// <summary>
/// Результат гидравлического расчёта и балансировки одного контура (точка расширения будущего модуля).
/// </summary>
public sealed record FhCircuitPhysicsResult(
    string CollectorId,
    string RoomId,
    int CircuitIndex,
    double FlowRateLpm,
    double PressureDropKpa,
    double VelocityMs,
    double ValveKvPreset);

/// <summary>
/// Единая точка расширения под будущий теплотехнический и гидравлический расчёт (EN 1264 / ΔP / расходомеры)
/// поверх фактических длин и фитингов из <see cref="FhRevitFloorPlan"/>.
/// </summary>
public interface IFloorHeatingPhysicsCalculator
{
    /// <summary>
    /// Выполняет расчёт расходов, потерь давления и преднастроек расходомеров для всех контуров этажа.
    /// </summary>
    IReadOnlyList<FhCircuitPhysicsResult> Evaluate(IReadOnlyList<FhCircuitPhysicsInput> circuits);
}
