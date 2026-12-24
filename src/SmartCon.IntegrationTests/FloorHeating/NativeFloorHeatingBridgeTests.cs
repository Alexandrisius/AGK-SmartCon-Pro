using System.IO;
using Nice3point.TUnit.Revit;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.IntegrationTests.FloorHeating;

/// <summary>
/// Интеграционные тесты нативного Rust-моста <see cref="NativeFloorHeatingBridge"/>
/// внутри процесса Revit (<c>net8.0-windows</c> и <c>net48</c>):
/// проверяют загрузку <c>agk_fh_core.dll</c> рядом со сборкой плагина, маршрутизацию реального дома,
/// отсутствие ошибок в <see cref="FhRevitFloorPlan"/> и совпадение числа контуров с C#-ядром.
/// </summary>
public sealed class NativeFloorHeatingBridgeTests : RevitApiTest
{
    private const string RealHouseFixtureName = "user_apt_CollectorInCorridor.json";

    /// <summary>Проверяет, что DLL загружена рядом со сборкой плагина, версия не пуста, а реальный дом даёт валидный жёсткий план.</summary>
    [Test]
    public async Task RealHouseFixture_RoutesAndPreparesRigidRevitFloorPlan_MatchesManagedCore()
    {
        var graphJson = LoadFixture(RealHouseFixtureName);
        var graph = FloorHeatingJsonSerializer.DeserializeFloorGraph(graphJson);

        // Проверяем доступность и расположение нативной библиотеки (не зависит от CWD Revit.exe).
        var isAvailable = NativeFloorHeatingBridge.IsAvailable;
        var version = NativeFloorHeatingBridge.Version;
        var loadedPath = NativeFloorHeatingBridge.LoadedPath;

        // Нативный расчёт этажа и сборка RevitFloorPlan.
        var routeOk = NativeFloorHeatingBridge.TryRouteFloor(graph, out var nativeLayout, out var routeMs, out var routeError);
        FhRevitFloorPlan? nativePlanFromPair = null;
        var prepPairMs = 0.0;
        string? prepPairError = null;
        var preparePairOk = nativeLayout is not null &&
                            NativeFloorHeatingBridge.TryPrepareRevitFloor(graph, nativeLayout, out nativePlanFromPair, out prepPairMs, out prepPairError);
        var prepareGraphOk = NativeFloorHeatingBridge.TryPrepareRevitFloor(graph, out var nativePlanFromGraph, out var prepGraphMs, out var prepGraphError);

        using (Assert.Multiple())
        {
            await Assert.That(isAvailable).IsTrue();
            await Assert.That(version).IsNotNull();
            await Assert.That(version!).StartsWith("agk_fh_core ");
            await Assert.That(loadedPath).IsNotNull();
            await Assert.That(loadedPath!.EndsWith(NativeFloorHeatingBridge.LibraryFileName, StringComparison.OrdinalIgnoreCase)).IsTrue();

            await Assert.That(routeOk).IsTrue().Because("Rust TryRouteFloor error=" + (routeError ?? "null"));
            await Assert.That(nativeLayout).IsNotNull();
            await Assert.That(nativeLayout!.Success).IsTrue();
            await Assert.That(nativeLayout.Transits.Count).IsEqualTo(12);
            await Assert.That(routeMs >= 0.0).IsTrue();

            await Assert.That(preparePairOk).IsTrue().Because("Rust TryPrepareRevitFloor(pair) error=" + (prepPairError ?? "null") + ", ms=" + prepPairMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await Assert.That(nativePlanFromPair).IsNotNull();
            await Assert.That(nativePlanFromPair!.IsFullyRigidRevitBuild).IsTrue();
            await Assert.That(nativePlanFromPair.Circuits.Count).IsEqualTo(12);
            await Assert.That(nativePlanFromPair.Horizontal.Issues.Count(i => i.Severity == FhRevitAssemblyIssueSeverity.Error)).IsEqualTo(0);
            await Assert.That(nativePlanFromPair.Vertical is null || nativePlanFromPair.Vertical.Issues.Count(i => i.Severity == FhRevitAssemblyIssueSeverity.Error) == 0).IsTrue();

            await Assert.That(prepareGraphOk).IsTrue().Because("Rust TryPrepareRevitFloor(graph) error=" + (prepGraphError ?? "null") + ", ms=" + prepGraphMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await Assert.That(nativePlanFromGraph).IsNotNull();
            await Assert.That(nativePlanFromGraph!.IsFullyRigidRevitBuild).IsTrue();
            await Assert.That(nativePlanFromGraph.Circuits.Count).IsEqualTo(12);
        }
    }

    /// <summary>Проверяет работу <see cref="FloorHeatingCoreAdapter"/> в режиме по умолчанию (нативный Rust + fallback).</summary>
    [Test]
    public async Task CoreAdapter_DefaultNativeEnabled_ProducesRigidPlan()
    {
        var graph = FloorHeatingJsonSerializer.DeserializeFloorGraph(LoadFixture(RealHouseFixtureName));
        var adapter = new FloorHeatingCoreAdapter();

        var output = adapter.RouteFloor(graph, prepareRevitPlan: true);

        using (Assert.Multiple())
        {
            await Assert.That(output.Layout.Success).IsTrue();
            await Assert.That(output.RevitPlan).IsNotNull();
            await Assert.That(output.RevitPlan!.IsFullyRigidRevitBuild).IsTrue();
            await Assert.That(output.RevitPlan.Circuits.Count).IsEqualTo(12);
            await Assert.That(output.RevitPrepareError).IsNull();
        }
    }

    private static string LoadFixture(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "FloorHeating", "Fixtures", fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("Фикстура не найдена: " + path, path);
        return File.ReadAllText(path);
    }
}
