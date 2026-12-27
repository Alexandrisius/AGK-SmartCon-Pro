using System.Text.Json;
using System.Text.Json.Serialization;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Юнит- и контрактные тесты рантовых (краевых) зон тёплого пола (<c>FM-04</c>, EN 1264-3):
/// десериализация DTO с обратной совместимостью, раздельный теплорасчёт EN 1264-3,
/// живые round-trip вызовы нативного ядра <c>agk_fh_core.dll</c> во всех трёх режимах укладки
/// и проброс телеметрии рантовой зоны в гидравлику превью.
/// </summary>
public sealed class FloorHeatingPerimeterZoneTests
{
    private readonly IFloorHeatingCoreAdapter _adapter = new FloorHeatingCoreAdapter();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static FhContour Rect(double x0, double y0, double w, double h) =>
        new([new FhPoint(x0, y0), new FhPoint(x0 + w, y0), new FhPoint(x0 + w, y0 + h), new FhPoint(x0, y0 + h)]);

    [Fact]
    public void LegacyRoomLayoutJson_WithoutPerimeterFields_DeserializesSafely()
    {
        // Arrange: старый JSON ответа ядра без полей FM-04.
        const string legacyJson = """
            {
              "success": true,
              "circuits": [],
              "diagnostics": [],
              "metrics": {
                "totalPipeLengthMm": 10000,
                "activeLengthMm": 9000,
                "leadLengthMm": 1000,
                "minBendRadiusMm": 80,
                "maxBendRadiusMm": 80,
                "coverageRatio": 0.9,
                "circuitLengthDeviationPct": 0.0,
                "isValid": true
              }
            }
            """;

        // Act
        var result = JsonSerializer.Deserialize<FhRoomLayoutResult>(legacyJson, JsonOpts);

        // Assert
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Null(result.PerimeterZones);
        Assert.Null(result.Metrics.PerimeterLocalGapP95DevMm);
        Assert.Null(result.Metrics.PerimeterMaxCenterGapMm);
        Assert.Null(result.Metrics.PerimeterSupplyFirstOk);
        Assert.Null(result.Metrics.PerimeterCoveragePct);
    }

    [Fact]
    public void PerimeterZoneDto_RoundTrip_PreservesModeAndTelemetry()
    {
        // Arrange
        var edgeMeta = new FhEdgeMeta(
            SourceEdgeId: 2,
            IsExteriorWall: true,
            ThermalZoneTag: "perimeter",
            PerimeterZone: new FhEdgePerimeterZoneSpec(
                WidthMm: 800,
                PitchMm: 100,
                Mode: FhPerimeterZoneMode.IntegratedMeander,
                OuterOffsetMm: 50));

        var geom = new FhPerimeterZoneGeometry(
            EdgeIds: [2, 3],
            Polygon: Rect(0, 0, 800, 3000),
            Holes: null,
            WidthMm: 800,
            PitchMm: 100,
            AreaM2: 2.4,
            Mode: FhPerimeterZoneMode.IntegratedMeander);

        var cir = new FhCircuitLayout(
            CircuitIndex: 0,
            ZoneId: "Z_1",
            Primitives: [],
            SupplyPort: new FhPoint(0, 0),
            ReturnPort: new FhPoint(50, 0),
            ActiveLengthMm: 60000,
            InternalTransitLengthMm: 2000,
            ExternalTransitLengthMm: 3000,
            PerimeterZoneLengthMm: 22500,
            PerimeterZoneAreaM2: 2.4,
            CoreZoneLengthMm: 42500,
            CoreZoneAreaM2: 9.6);

        // Act
        var edgeJson = JsonSerializer.Serialize(edgeMeta, JsonOpts);
        var edgeBack = JsonSerializer.Deserialize<FhEdgeMeta>(edgeJson, JsonOpts);

        var geomJson = JsonSerializer.Serialize(geom, JsonOpts);
        var geomBack = JsonSerializer.Deserialize<FhPerimeterZoneGeometry>(geomJson, JsonOpts);

        var cirJson = JsonSerializer.Serialize(cir, JsonOpts);
        var cirBack = JsonSerializer.Deserialize<FhCircuitLayout>(cirJson, JsonOpts);

        // Assert
        Assert.NotNull(edgeBack?.PerimeterZone);
        Assert.Equal(800, edgeBack!.PerimeterZone!.WidthMm);
        Assert.Equal(100, edgeBack.PerimeterZone.PitchMm);
        Assert.Equal(FhPerimeterZoneMode.IntegratedMeander, edgeBack.PerimeterZone.Mode);

        Assert.NotNull(geomBack);
        Assert.Equal([2, 3], geomBack!.EdgeIds);
        Assert.Equal(2.4, geomBack.AreaM2, 3);
        Assert.Equal(FhPerimeterZoneMode.IntegratedMeander, geomBack.Mode);

        Assert.NotNull(cirBack);
        Assert.Equal(22500, cirBack!.PerimeterZoneLengthMm);
        Assert.Equal(2.4, cirBack.PerimeterZoneAreaM2);
        Assert.Equal(42500, cirBack.CoreZoneLengthMm);
        Assert.Equal(9.6, cirBack.CoreZoneAreaM2);
    }

    [Fact]
    public void ThermalEngine_CalculateRoomWithPerimeterZone_MatchesBaseWhenZeroAndSplitsLoadWhenActive()
    {
        // Arrange: гостиная 20 м², основной шаг 200 мм, рант 4 м² с шагом 100 мм.
        var settings = new FhProjectSettings();
        var room = new FhRoomDesignSettings
        {
            IsHeated = true,
            HeatLossMode = FhHeatLossMode.SpecificWPerM2,
            HeatLossValue = 80,
            IndoorTempC = 20,
            MaxSurfaceTempC = 29,
            PitchMm = 200,
            AutoPitch = false
        };

        // Act
        var baseRes = FloorHeatingThermalEngine.CalculateRoom("R_Living", 20.0, room, settings.Pie, settings, 42, 35);
        var zeroPerimRes = FloorHeatingThermalEngine.CalculateRoomWithPerimeterZone(
            "R_Living", 20.0, room, settings.Pie, settings, 42, 35, perimeterAreaM2: 0.0, perimeterPitchMm: 100.0);
        var activePerimRes = FloorHeatingThermalEngine.CalculateRoomWithPerimeterZone(
            "R_Living", 20.0, room, settings.Pie, settings, 42, 35, perimeterAreaM2: 4.0, perimeterPitchMm: 100.0);

        // Assert: при нулевой площади ранта результат совпадает с базовым полностью.
        Assert.Equal(baseRes.ActualUpwardWPerM2, zeroPerimRes.ActualUpwardWPerM2);
        Assert.Equal(baseRes.FloorAvgTempC, zeroPerimRes.FloorAvgTempC);
        Assert.Null(zeroPerimRes.PerimeterZoneAreaM2);

        // При активном ранте (шаг 100 мм на 4 м² + 200 мм на 16 м²) суммарная теплоотдача выше базовой.
        Assert.Equal(4.0, activePerimRes.PerimeterZoneAreaM2);
        Assert.Equal(16.0, activePerimRes.CoreZoneAreaM2);
        Assert.Equal(100.0, activePerimRes.PerimeterZonePitchMm);
        Assert.NotNull(activePerimRes.PerimeterZoneFloorAvgTempC);
        Assert.NotNull(activePerimRes.PerimeterZoneUpwardWPerM2);
        Assert.True(activePerimRes.ActualUpwardWPerM2 > baseRes.ActualUpwardWPerM2);
        Assert.True(activePerimRes.PerimeterZoneUpwardWPerM2 > baseRes.ActualUpwardWPerM2);
        Assert.True(activePerimRes.PerimeterZoneFloorAvgTempC > activePerimRes.FloorAvgTempC);
    }

    [Theory]
    [InlineData(FhPerimeterZoneMode.AnisotropicSpiral)]
    [InlineData(FhPerimeterZoneMode.IntegratedMeander)]
    [InlineData(FhPerimeterZoneMode.SeparateCircuit)]
    public void GenerateRoom_AdjacentExteriorEdges_AllModesReturnPerimeterZonesAndTelemetry(FhPerimeterZoneMode mode)
    {
        // Arrange: угловая комната 4×4 м с двумя смежными наружными стенами (рёбра 1 и 2 → стык 45°).
        var boundary = Rect(0, 0, 4000, 4000);
        var edges = new[]
        {
            new FhEdgeMeta(0),
            new FhEdgeMeta(1, IsExteriorWall: true, ThermalZoneTag: "perimeter",
                PerimeterZone: new FhEdgePerimeterZoneSpec(WidthMm: 800, PitchMm: 100)),
            new FhEdgeMeta(2, IsExteriorWall: true, ThermalZoneTag: "perimeter",
                PerimeterZone: new FhEdgePerimeterZoneSpec(WidthMm: 800, PitchMm: 100)),
            new FhEdgeMeta(3)
        };
        var request = new FhRoomLayoutRequest(
            "corner_perim",
            boundary,
            [],
            new FhEntryPortal(new FhPoint(2000, 0), PreferredEdgeId: 0),
            new FhLayoutParams
            {
                PitchMm = 200,
                BendMode = FhBendMode.Manual5d,
                SnapGridMm = 50,
                MaxLoopLengthMm = 120_000,
                PerimeterZoneMode = mode,
                PerimeterSupplyFirst = true
            },
            BoundaryEdges: edges);

        // Act
        var result = _adapter.GenerateRoom(request);

        // Assert: ядро возвращает успешную раскладку и непустую геометрию 45°-трапеции.
        Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Code + ":" + d.Message)));
        Assert.NotEmpty(result.Circuits);
        Assert.NotNull(result.PerimeterZones);
        Assert.NotEmpty(result.PerimeterZones!);
        Assert.True(result.PerimeterZones!.Sum(z => z.AreaM2) > 1.0);
        Assert.Contains(result.Circuits, c => (c.PerimeterZoneLengthMm ?? 0) > 0 || (c.PerimeterZoneAreaM2 ?? 0) > 0);
    }

    [Fact]
    public void RouteFloor_WithPerimeterZone_PropagatesTelemetryToPreviewHydraulics()
    {
        // Arrange: гостиная 4×4 м с рантовой зоной у окна (ребро 2) и коридор с коллектором.
        var living = new FhFloorRoom(
            "R_Living",
            Rect(0, 0, 4000, 4000),
            [],
            new FhLayoutParams
            {
                PitchMm = 200,
                BendMode = FhBendMode.Manual5d,
                MaxLoopLengthMm = 120_000,
                AllowInternalParallelism = false,
                PerimeterZoneMode = FhPerimeterZoneMode.AnisotropicSpiral,
                PerimeterSupplyFirst = true
            },
            IsHeated: true,
            BoundaryEdges:
            [
                new FhEdgeMeta(0),
                new FhEdgeMeta(1),
                new FhEdgeMeta(2, IsExteriorWall: true, ThermalZoneTag: "perimeter",
                    PerimeterZone: new FhEdgePerimeterZoneSpec(WidthMm: 800, PitchMm: 100)),
                new FhEdgeMeta(3)
            ])
        {
            CollectorId = "C1"
        };
        var hall = new FhFloorRoom(
            "R_Hall",
            Rect(4000, 0, 2000, 4000),
            [],
            new FhLayoutParams { PitchMm = 200, BendMode = FhBendMode.Manual5d, MaxLoopLengthMm = 120_000, AllowInternalParallelism = false },
            IsHeated: false);

        var collector = new FhFloorCollector("R_Hall", new FhPoint(6000, 1500), SpanMm: 600, PortPitchMm: 50, ForwardDir: new FhPoint(-1, 0))
        {
            CollectorId = "C1",
            MaxCircuits = 6
        };
        var door = new FhDoorPortal("D1", "R_Hall", "R_Living", new FhPoint(4000, 1500), new FhPoint(0, 1), 0, 900);
        var graph = new FhFloorGraph(collector, [living, hall], [door], FhFloorRoutingMode.DualLayerSubSlab, new FhPoint(0, 0), 100.0)
        {
            Collectors = [collector]
        };

        var settings = new FhProjectSettings
        {
            Collectors = [new FhCollectorSettings { CollectorId = "C1", RoomId = "R_Hall", SupplyTempC = 42, ReturnTempC = 35, LoopValveKv = 1.2 }],
            Rooms = new Dictionary<string, FhRoomDesignSettings>
            {
                ["R_Living"] = new()
                {
                    IsHeated = true,
                    HeatLossMode = FhHeatLossMode.SpecificWPerM2,
                    HeatLossValue = 80,
                    IndoorTempC = 20,
                    MaxSurfaceTempC = 29,
                    PitchMm = 200,
                    AutoPitch = false,
                    PerimeterZoneMode = FhPerimeterZoneMode.AnisotropicSpiral,
                    PerimeterSupplyFirst = true,
                    EdgePerimeterZones = [new FhEdgePerimeterZoneSetting(2, 800, 100)]
                },
                ["R_Hall"] = new() { IsHeated = false }
            }
        };

        // Act
        var output = _adapter.RouteFloor(graph, prepareRevitPlan: false);
        var livingLayout = output.Layout.Rooms.FirstOrDefault(r => r.RoomId == "R_Living");
        var (_, thermalMap) = FloorHeatingTransitThermalEngine.EvaluateFloor(
            settings,
            [("R_Living", 16.0), ("R_Hall", 8.0)],
            output.Layout,
            new Dictionary<string, double> { ["R_Living"] = 200, ["R_Hall"] = 200 });
        var hyd = FloorHeatingHydraulicsEngine.EvaluateFloorPreview(output.Layout, settings, thermalMap);

        // Assert
        Assert.True(output.Layout.Success, string.Join("; ", output.Layout.Diagnostics.Select(d => d.Code + ":" + d.Message)));
        Assert.NotNull(livingLayout?.PerimeterZones);
        Assert.NotEmpty(livingLayout!.PerimeterZones!);
        Assert.True(thermalMap["R_Living"].PerimeterZoneAreaM2 > 0.5);
        Assert.Contains(hyd, h => h.RoomId == "R_Living" && (h.PerimeterZoneLengthM ?? 0) > 0 && (h.PerimeterZoneAreaM2 ?? 0) > 0);
    }

    [Fact]
    public void RouteFloor_WithoutPerimeterZone_PreservesNullPerimeterFields()
    {
        // Arrange: обычная комната без рантовых зон.
        var room = new FhFloorRoom(
            "R_Plain",
            Rect(0, 0, 3000, 3000),
            [],
            new FhLayoutParams { PitchMm = 200, BendMode = FhBendMode.Manual5d, MaxLoopLengthMm = 120_000, AllowInternalParallelism = false },
            IsHeated: true)
        {
            CollectorId = "C1"
        };
        var hall = new FhFloorRoom(
            "R_Hall",
            Rect(3000, 0, 2000, 3000),
            [],
            new FhLayoutParams { PitchMm = 200, BendMode = FhBendMode.Manual5d, MaxLoopLengthMm = 120_000, AllowInternalParallelism = false },
            IsHeated: false);
        var collector = new FhFloorCollector("R_Hall", new FhPoint(5000, 1200), SpanMm: 600, PortPitchMm: 50, ForwardDir: new FhPoint(-1, 0))
        {
            CollectorId = "C1",
            MaxCircuits = 4
        };
        var door = new FhDoorPortal("D1", "R_Hall", "R_Plain", new FhPoint(3000, 1200), new FhPoint(0, 1), 0, 800);
        var graph = new FhFloorGraph(collector, [room, hall], [door], FhFloorRoutingMode.DualLayerSubSlab, new FhPoint(0, 0), 100.0)
        {
            Collectors = [collector]
        };

        // Act
        var output = _adapter.RouteFloor(graph, prepareRevitPlan: false);
        var plainLayout = output.Layout.Rooms.FirstOrDefault(r => r.RoomId == "R_Plain");

        // Assert: старые сценарии без рантовых зон не получают лишних объектов.
        Assert.True(output.Layout.Success);
        Assert.True(plainLayout?.PerimeterZones is null || plainLayout.PerimeterZones.Count == 0);
        Assert.All(plainLayout!.Circuits, c =>
        {
            Assert.True(c.PerimeterZoneAreaM2 is null or 0.0);
        });
    }

    [Fact]
    public void EvaluateFloor_WithRevitPlanAndLayout_PreservesPerimeterTelemetry()
    {
        // Arrange: минимальный RevitFloorPlan + соответствующий FhFloorLayoutResult с рантовой телеметрией.
        var revitPlan = new FhRevitFloorPlan(
            Circuits:
            [
                new FhRevitFloorCircuit(
                    RoomId: "R_Living",
                    CircuitIndex: 0,
                    SupplyPortIndex: 0,
                    ReturnPortIndex: 1,
                    PipeOuterDiameterMm: 16.0,
                    Runs: [],
                    Transitions: [])
                {
                    CollectorId = "C1"
                }
            ],
            Horizontal: new FhRevitAssemblyReport(),
            Vertical: null);

        var layout = new FhFloorLayoutResult(
            Success: true,
            Rooms:
            [
                new FhFloorRoomLayout(
                    RoomId: "R_Living",
                    Entry: null,
                    TransitChannels: [],
                    Circuits:
                    [
                        new FhCircuitLayout(
                            CircuitIndex: 0,
                            ZoneId: "Z_1",
                            Primitives: [],
                            SupplyPort: new FhPoint(0, 0),
                            ReturnPort: new FhPoint(50, 0),
                            ActiveLengthMm: 60000,
                            InternalTransitLengthMm: 0,
                            ExternalTransitLengthMm: 5000,
                            PerimeterZoneLengthMm: 18400,
                            PerimeterZoneAreaM2: 2.15,
                            CoreZoneLengthMm: 41600,
                            CoreZoneAreaM2: 11.85)
                    ],
                    Zones: [],
                    ExpansionJointLines: [],
                    UnreachableZones: [])
                {
                    CollectorId = "C1"
                }
            ],
            Transits: [],
            Iterations: 1,
            Metrics: null,
            Diagnostics: [],
            UnservedRoomIds: []);

        var settings = new FhProjectSettings
        {
            Collectors = [new FhCollectorSettings { CollectorId = "C1", RoomId = "R_Hall", SupplyTempC = 42, ReturnTempC = 35, LoopValveKv = 1.2 }]
        };
        var thermalByRoom = new Dictionary<string, FhRoomThermalResult>
        {
            ["R_Living"] = new FhRoomThermalResult { RoomId = "R_Living", AreaM2 = 14.0, RequiredHeatWatts = 1120 }
        };

        // Act: именно этот путь используется в лицензионном режиме при output.RevitPlan != null.
        var hyd = FloorHeatingHydraulicsEngine.EvaluateFloor(revitPlan, settings, thermalByRoom, layout);

        // Assert
        var first = Assert.Single(hyd);
        Assert.Equal(18.4, first.PerimeterZoneLengthM);
        Assert.Equal(2.15, first.PerimeterZoneAreaM2);
        Assert.Equal(41.6, first.CoreZoneLengthM);
        Assert.Equal(11.85, first.CoreZoneAreaM2);
    }

    [Fact]
    public void ThermalEngine_CalculateRoomWithPerimeterZone_FullRoomAndValtecCoefficients()
    {
        // Arrange: проверяем крайний случай perimArea >= safeArea и метод ValtecCoefficients.
        var settings = new FhProjectSettings { ThermalMethod = FhThermalMethod.ValtecCoefficients };
        var room = new FhRoomDesignSettings
        {
            IsHeated = true,
            HeatLossMode = FhHeatLossMode.SpecificWPerM2,
            HeatLossValue = 90,
            IndoorTempC = 20,
            MaxSurfaceTempC = 29,
            PitchMm = 200,
            AutoPitch = false
        };

        // Act
        var fullPerim = FloorHeatingThermalEngine.CalculateRoomWithPerimeterZone(
            "R_Full", 10.0, room, settings.Pie, settings, 42, 35, perimeterAreaM2: 12.0, perimeterPitchMm: 100.0);
        var onlyPerim = FloorHeatingThermalEngine.CalculateRoom(
            "R_Full", 10.0,
            room with { PitchMm = 100, MaxSurfaceTempC = 35 },
            settings.Pie, settings, 42, 35);

        // Assert: при полной площади ранта результат совпадает с чистым расчётом при шаге 100 мм.
        Assert.Equal(10.0, fullPerim.PerimeterZoneAreaM2);
        Assert.Equal(0.0, fullPerim.CoreZoneAreaM2);
        Assert.Equal(onlyPerim.ActualUpwardWPerM2, fullPerim.ActualUpwardWPerM2);
        Assert.Equal(onlyPerim.RequiredFluidAvgTempC, fullPerim.RequiredFluidAvgTempC);
        Assert.Equal(onlyPerim.FloorAvgTempC, fullPerim.FloorAvgTempC);
    }
}
