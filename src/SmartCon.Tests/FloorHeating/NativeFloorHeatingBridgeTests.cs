using System.IO;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Быстрые модульные тесты нативного Rust-моста <see cref="NativeFloorHeatingBridge"/>
/// и интеграции в <see cref="FloorHeatingCoreAdapter"/> (запуск без Revit).
/// </summary>
public sealed class NativeFloorHeatingBridgeTests
{
    private static FhContour Rect(double x0, double y0, double w, double h) =>
        new([new FhPoint(x0, y0), new FhPoint(x0 + w, y0), new FhPoint(x0 + w, y0 + h), new FhPoint(x0, y0 + h)]);

    [Fact]
    public void IsAvailable_DllNextToAssembly_LoadsVersionAndPath()
    {
        Assert.True(NativeFloorHeatingBridge.IsAvailable);
        Assert.NotNull(NativeFloorHeatingBridge.Version);
        Assert.StartsWith("agk_fh_core ", NativeFloorHeatingBridge.Version);
        Assert.NotNull(NativeFloorHeatingBridge.LoadedPath);
        Assert.True(File.Exists(NativeFloorHeatingBridge.LoadedPath));
    }

    [Fact]
    public void TryGenerateRoom_ValidRoom_ReturnsSuccessAndCircuits()
    {
        var request = new FhRoomLayoutRequest(
            "native_smoke",
            Rect(0, 0, 6000, 4000),
            [],
            new FhEntryPortal(new FhPoint(3000, 0)),
            new FhLayoutParams
            {
                PitchMm = 150,
                BendMode = FhBendMode.Manual5d,
                Direction = FhWinding.CounterClockwise,
                SnapGridMm = 50
            });

        var ok = NativeFloorHeatingBridge.TryGenerateRoom(request, runFullVerification: true, out var result, out var elapsedMs, out var error);

        Assert.True(ok, error);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.NotEmpty(result.Circuits);
        Assert.True(elapsedMs >= 0.0);
    }

    [Fact]
    public void TryRouteFloorJson_InvalidJson_ReturnsFalseWithoutCrash()
    {
        var ok = NativeFloorHeatingBridge.TryRouteFloorJson("{invalid", out var resultJson, out _, out var error);

        Assert.False(ok);
        Assert.Null(resultJson);
        Assert.NotNull(error);
        Assert.Contains("INVALID_JSON", error);
    }

    [Fact]
    public void CoreAdapter_DefaultNativeEngine_ProducesValidRoomResult()
    {
        var request = new FhRoomLayoutRequest(
            "native_adapter",
            Rect(0, 0, 3000, 4000),
            [],
            new FhEntryPortal(new FhPoint(1500, 0)),
            new FhLayoutParams { PitchMm = 200, BendMode = FhBendMode.Manual5d, SnapGridMm = 50 });

        var adapter = new FloorHeatingCoreAdapter();
        var res = adapter.GenerateRoom(request);

        Assert.True(res.Success);
        Assert.NotEmpty(res.Circuits);
    }
}
