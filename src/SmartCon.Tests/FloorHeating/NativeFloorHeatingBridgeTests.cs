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

    [Theory]
    [InlineData("commercial_0523_23_full_floor_single_layer.json", 27)]
    [InlineData("fm02_column_bypass_2col_island.json", 1)]
    [InlineData("fm02_multi_collector_3k_cross.json", 1)]
    [InlineData("fm02_split_bundle_two_doors_n6.json", 1)]
    [InlineData("fm02_split_bundle_wide_portal.json", 1)]
    public void Fm02Fixtures_PreviewAndPrepare_RespectLicenseContractAndSucceed(string fixtureName, int minCircuits)
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "FloorHeating", "Fixtures", fixtureName);
        Assert.True(File.Exists(fixturePath), "Не найдена фикстура: " + fixturePath);
        var graphJson = File.ReadAllText(fixturePath);

        // 1. Бесплатное превью этажа (OP_PREVIEW_FLOOR) обязано отрабатывать без лицензии.
        var okPreview = NativeFloorHeatingBridge.TryRouteFloorJson(graphJson, out var previewJson, out _, out var previewError);
        Assert.True(okPreview, fixtureName + ": " + previewError);
        Assert.NotNull(previewJson);

        var preview = FloorHeatingDiagnosticLocalizer.LocalizeFloorResult(
            FloorHeatingJsonSerializer.DeserializeFloorResult(previewJson!));
        Assert.True(preview.Success, fixtureName + ": " + string.Join("; ", preview.Diagnostics.Select(d => d.Code + ":" + d.Message)));
        Assert.NotNull(preview.CircuitSpecSummaries);
        Assert.True(preview.CircuitSpecSummaries!.Count >= minCircuits,
            $"{fixtureName}: ожидалось >= {minCircuits} контуров, получено {preview.CircuitSpecSummaries.Count}");
        Assert.Equal(true, preview.PreviewIsFullyRigid);

        // 2. Платная подготовка плана Revit (OP_PREPARE_REVIT_FLOOR):
        //    при активной лицензии обязана вернуть жёсткий RevitFloorPlan,
        //    без лицензии — жёстко вернуть LICENSE_REQUIRED (без обхода через превью).
        var statusOk = NativeFloorHeatingBridge.TryGetLicenseStatus(out var licStatus, out _);
        Assert.True(statusOk);
        var okPrepare = NativeFloorHeatingBridge.TryPrepareRevitFloorJson(graphJson, out var planJson, out _, out var prepareError);
        if (licStatus is { Active: true })
        {
            Assert.True(okPrepare, fixtureName + ": " + prepareError);
            var plan = FloorHeatingJsonSerializer.DeserializeRevitFloorPlan(planJson!);
            Assert.True(plan.IsFullyRigidRevitBuild, fixtureName);
            Assert.True(plan.Circuits.Count >= minCircuits, fixtureName);
        }
        else
        {
            Assert.False(okPrepare, fixtureName + ": OP_PREPARE_REVIT_FLOOR не должна проходить без лицензии");
            Assert.Null(planJson);
            Assert.True(FhLicenseErrorCodes.IsLicenseError(prepareError), fixtureName + ": " + prepareError);
        }
    }

    [Theory]
    [InlineData("SPLIT_BUNDLE_MULTI_PORTAL", "двухпоточной")]
    [InlineData("F_SPLIT_FEED", "двухпоточной")]
    [InlineData("RING_ALT_SPANNING_TREE", "альтернативный кольцевой")]
    [InlineData("F_ALT_TREE", "альтернативный кольцевой")]
    [InlineData("HOMOTOPY_SPAN_TOO_NARROW", "физически не вмещает")]
    [InlineData("CORRIDOR_POCKET_HEATED_BY_TRANSITS", "обогревается распущенными транзитными")]
    public void DiagnosticLocalizer_TranslatesFm02CodesAndStealthAliases(string code, string expectedSubstring)
    {
        var diag = new FhDiagnostic(FhDiagnosticSeverity.Info, code, string.Empty);
        var localized = FloorHeatingDiagnosticLocalizer.LocalizeDiagnostic(diag);
        Assert.Contains(expectedSubstring, localized, StringComparison.OrdinalIgnoreCase);
    }
}
