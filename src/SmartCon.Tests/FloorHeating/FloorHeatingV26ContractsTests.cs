using System.IO;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Модульные и контрактные тесты обновления ядра <c>agk_fh_core.dll</c> v2.6:
/// аддитивные контракты <c>Q7</c> (чужие транзиты), <c>Q8</c> (эквивалентные длины Идельчика и <c>PressureDropProxy</c>),
/// профиль <see cref="FhSBendProfile.DualElbow"/> и обратная совместимость JSON со старыми фикстурами.
/// </summary>
public sealed class FloorHeatingV26ContractsTests
{
    /// <summary>Проверяет точные эталонные эквивалентные длины отводов по формуле Идельчика для воды 38.5 °C (v = 0.40 м/с).</summary>
    [Theory]
    [InlineData(16.0, 2.2, FhBendMode.Manual5d, 30.0, 61.0, 122.0)]
    [InlineData(16.0, 2.2, FhBendMode.Jig3d, 36.0, 72.0, 144.0)]
    [InlineData(20.0, 2.8, FhBendMode.Manual5d, 40.0, 80.0, 160.0)]
    [InlineData(20.0, 2.8, FhBendMode.Jig3d, 47.0, 95.0, 190.0)]
    public void ComputeFittingEquivalentLengthsMm_Water38_5C_MatchesReferenceTable(
        double outerMm,
        double wallMm,
        FhBendMode bendMode,
        double expected45,
        double expected90,
        double expected180)
    {
        var (eq45, eq90, eq180) = FloorHeatingHydraulicsEngine.ComputeFittingEquivalentLengthsMm(
            outerMm, wallMm, roughnessMm: 0.007, bendMode);

        Assert.InRange(eq45, expected45 - 1.0, expected45 + 1.0);
        Assert.InRange(eq90, expected90 - 1.0, expected90 + 1.0);
        Assert.InRange(eq180, expected180 - 1.5, expected180 + 1.5);
    }

    /// <summary>Проверяет, что повышенная вязкость пропиленгликоля 40% корректно влияет на коэффициент трения λ и L_eq.</summary>
    [Fact]
    public void ComputeFittingEquivalentLengthsMm_PropyleneGlycol40_DiffersFromWater()
    {
        var (_, eq90Water, _) = FloorHeatingHydraulicsEngine.ComputeFittingEquivalentLengthsMm(
            16.0, 2.2, 0.007, FhBendMode.Manual5d, heatCarrier: FhHeatCarrierType.Water, avgTempC: 38.5);
        var (_, eq90Glycol, _) = FloorHeatingHydraulicsEngine.ComputeFittingEquivalentLengthsMm(
            16.0, 2.2, 0.007, FhBendMode.Manual5d, heatCarrier: FhHeatCarrierType.PropyleneGlycol40, avgTempC: 38.5);

        Assert.True(eq90Glycol > 0.0);
        // При 38.5 °C и v = 0.40 м/с пропиленгликоль 40% попадает в ламинарный режим (Re ≈ 2070, λ = 64/Re ≈ 0.031 < λ_воды ≈ 0.035),
        // поэтому его эквивалентная длина d_i / λ заметно выше, чем у турбулентной воды.
        Assert.True(eq90Glycol > eq90Water);
    }

    /// <summary>Проверяет обратную совместимость JSON без новых полей Q7/Q8/DualElbow3d и корректную десериализацию новых ответов.</summary>
    [Fact]
    public void JsonContracts_LegacyAndV26Fields_DeserializeCleanly()
    {
        const string legacyRoomResult = """
            {
              "success": true,
              "circuits": [{
                "circuitIndex": 0,
                "zoneId": "Z0",
                "primitives": [],
                "supplyPort": { "x": 0, "y": 0 },
                "returnPort": { "x": 50, "y": 0 },
                "activeLengthMm": 10000,
                "internalTransitLengthMm": 1000,
                "externalTransitLengthMm": 0
              }],
              "zones": [],
              "expansionJointLines": [],
              "vanishZones": [],
              "unreachableZones": [],
              "diagnostics": [],
              "metrics": { "circuitLengthSpreadPct": 1.2 }
            }
            """;

        var oldRes = FloorHeatingJsonSerializer.DeserializeResult(legacyRoomResult);
        Assert.True(oldRes.Success);
        Assert.Equal(0.0, oldRes.Circuits[0].EquivalentHydraulicLengthMm);
        Assert.Equal(0, oldRes.Circuits[0].ElbowCount);
        Assert.Equal(0.0, oldRes.Metrics.HydraulicLengthSpreadPct);
        Assert.Equal(0.0, oldRes.Metrics.PressureDropProxySpreadPct);

        const string v26RoomResult = """
            {
              "success": true,
              "circuits": [{
                "circuitIndex": 0,
                "zoneId": "Z0",
                "primitives": [],
                "supplyPort": { "x": 0, "y": 0 },
                "returnPort": { "x": 50, "y": 0 },
                "activeLengthMm": 50000,
                "internalTransitLengthMm": 2000,
                "externalTransitLengthMm": 5000,
                "equivalentHydraulicLengthMm": 58950.5,
                "elbowCount": 26,
                "uTurnCount": 1,
                "totalTurnAngleDeg": 2520.0
              }],
              "zones": [],
              "expansionJointLines": [],
              "vanishZones": [],
              "unreachableZones": [],
              "diagnostics": [],
              "metrics": {
                "circuitLengthSpreadPct": 1.8,
                "hydraulicLengthSpreadPct": 2.1,
                "pressureDropProxySpreadPct": 0.9
              }
            }
            """;

        var newRes = FloorHeatingJsonSerializer.DeserializeResult(v26RoomResult);
        Assert.Equal(58950.5, newRes.Circuits[0].EquivalentHydraulicLengthMm, 1);
        Assert.Equal(26, newRes.Circuits[0].ElbowCount);
        Assert.Equal(1, newRes.Circuits[0].UTurnCount);
        Assert.Equal(2520.0, newRes.Circuits[0].TotalTurnAngleDeg, 1);
        Assert.Equal(2.1, newRes.Metrics.HydraulicLengthSpreadPct, 1);
        Assert.Equal(0.9, newRes.Metrics.PressureDropProxySpreadPct, 1);

        const string v26Plan = """
            {
              "circuits": [{
                "roomId": "R1",
                "circuitIndex": 0,
                "supplyPortIndex": 0,
                "returnPortIndex": 1,
                "pipeOuterDiameterMm": 16,
                "runs": [],
                "transitions": [{
                  "profileIndex": 0,
                  "originXY": { "x": 0, "y": 0 },
                  "forwardXY": { "x": 1, "y": 0 },
                  "slot": {
                    "slotIndex": 0, "startPrimitiveIndex": 0, "endPrimitiveIndex": 0,
                    "portIn": { "x": 0, "y": 0 }, "portOut": { "x": 166, "y": 100 },
                    "insertPoint": { "x": 83, "y": 50 }, "forwardDir": { "x": 1, "y": 0 },
                    "rotationRad": 0, "axialLengthMm": 166, "lateralOffsetMm": 100, "nominalOffsetMm": 100,
                    "offsetSign": 1, "bendRadiusMm": 80, "arcSweepDeg": 45, "analyticalLengthMm": 193.5, "hasStraightPipes": true
                  },
                  "dualElbow3d": {
                    "deltaZMm": 100, "bendRadiusMm": 80, "elbowAngleDeg": 45, "straightPipeMm": 75.1,
                    "horizontalRunMm": 166, "firstApexOffsetMm": 33.1, "secondApexOffsetMm": 132.9, "apexToApex3dMm": 141.4
                  }
                }]
              }],
              "horizontal": { "errorCount": 0 },
              "vertical": { "errorCount": 0 }
            }
            """;

        var plan = FloorHeatingJsonSerializer.DeserializeRevitFloorPlan(v26Plan);
        Assert.NotNull(plan.Circuits[0].Transitions[0].DualElbow3d);
        Assert.Equal(75.1, plan.Circuits[0].Transitions[0].DualElbow3d!.StraightPipeMm, 1);
        Assert.Equal(45.0, plan.Circuits[0].Transitions[0].DualElbow3d!.ElbowAngleDeg, 1);
    }

    /// <summary>Проверяет, что Q7 ForeignTransitAreaM2 и ForeignTransitLengthMm учитываются в тепловом расчёте без ручного обхода полигонов.</summary>
    [Fact]
    public void TransitThermalEngine_UsesQ7ForeignTransitAreaM2_WhenProvidedByCore()
    {
        var settings = new FhProjectSettings
        {
            RoutingMode = FhFloorRoutingMode.SingleLayerCutout,
            Rooms = new Dictionary<string, FhRoomDesignSettings>
            {
                ["R_CORR"] = new FhRoomDesignSettings { IsHeated = true, HeatLossValue = 80.0 },
                ["R_DEST"] = new FhRoomDesignSettings { IsHeated = true, HeatLossValue = 80.0 }
            }
        };

        var p0 = new FhPoint(0.0, 0.0);
        var p1 = new FhPoint(2000.0, 0.0);
        var pas = new FhFloorPassage("R_CORR", "D1", [new FhLineSegment(p0, p1, FhBranchRole.TransitSupply)], [new FhLineSegment(p1, p0, FhBranchRole.TransitReturn)]);
        var tr = new FhFloorTransit("R_DEST", 0, 0, 1, [pas], 0.0) { LengthMm = 4000.0 };
        var corrLayout = new FhFloorRoomLayout("R_CORR", null, Array.Empty<FhHole>(), Array.Empty<FhCircuitLayout>(), Array.Empty<FhZonePartition>(), Array.Empty<FhContour>(), Array.Empty<FhUnreachableZone>())
        {
            ForeignTransitLengthMm = 12_000.0,
            ForeignTransitAreaM2 = 4.5
        };
        var layout = new FhFloorLayoutResult(true, [corrLayout], [tr], 1, null, Array.Empty<FhDiagnostic>(), Array.Empty<string>());

        var (_, map) = FloorHeatingTransitThermalEngine.EvaluateFloor(settings, [("R_CORR", 20.0), ("R_DEST", 15.0)], layout);
        Assert.Equal(4.5, map["R_CORR"].TransitAreaM2, 2);
        Assert.Equal(15.5, map["R_CORR"].EffectiveHeatedAreaM2, 2);
    }

    /// <summary>Проверяет, что Q7 на проходной комнате не отключает учёт собственного прохода целевой комнаты и не затирает малую точную площадь.</summary>
    [Fact]
    public void TransitThermalEngine_Q7MixedWithOwnPassageAndSmallArea_PreservesBoth()
    {
        var settings = new FhProjectSettings
        {
            RoutingMode = FhFloorRoutingMode.SingleLayerCutout,
            Rooms = new Dictionary<string, FhRoomDesignSettings>
            {
                ["R_CORR"] = new FhRoomDesignSettings { IsHeated = true, HeatLossValue = 80.0 },
                ["R_DEST"] = new FhRoomDesignSettings { IsHeated = true, HeatLossValue = 80.0 }
            }
        };

        var p0 = new FhPoint(0.0, 0.0);
        var p1 = new FhPoint(3000.0, 0.0);
        var pasForeign = new FhFloorPassage("R_CORR", "D1", [new FhLineSegment(p0, p1, FhBranchRole.TransitSupply)], [new FhLineSegment(p1, p0, FhBranchRole.TransitReturn)]);
        var pasOwn = new FhFloorPassage("R_DEST", "D1", [new FhLineSegment(p0, p1, FhBranchRole.TransitSupply)], [new FhLineSegment(p1, p0, FhBranchRole.TransitReturn)]);
        var tr = new FhFloorTransit("R_DEST", 0, 0, 1, [pasForeign, pasOwn], 0.0) { LengthMm = 12_000.0 };
        var corrLayout = new FhFloorRoomLayout("R_CORR", null, Array.Empty<FhHole>(), Array.Empty<FhCircuitLayout>(), Array.Empty<FhZonePartition>(), Array.Empty<FhContour>(), Array.Empty<FhUnreachableZone>())
        {
            ForeignTransitLengthMm = 6_000.0,
            ForeignTransitAreaM2 = 0.03 // Малая точная площадь ≤ 0.05 м² не должна затираться эвристикой.
        };
        var destLayout = new FhFloorRoomLayout("R_DEST", null, Array.Empty<FhHole>(), Array.Empty<FhCircuitLayout>(), Array.Empty<FhZonePartition>(), Array.Empty<FhContour>(), Array.Empty<FhUnreachableZone>())
        {
            ForeignTransitLengthMm = 0.0,
            ForeignTransitAreaM2 = 0.0
        };
        var layout = new FhFloorLayoutResult(true, [corrLayout, destLayout], [tr], 1, null, Array.Empty<FhDiagnostic>(), Array.Empty<string>());

        var (_, map) = FloorHeatingTransitThermalEngine.EvaluateFloor(settings, [("R_CORR", 20.0), ("R_DEST", 15.0)], layout);
        // Точная малая площадь Q7 не должна быть перезаписана оценкой 6.0 * 0.065 = 0.39 м².
        Assert.Equal(0.03, map["R_CORR"].TransitAreaM2, 3);
        // Собственный проход целевой комнаты R_DEST не должен потеряться при заполненном Q7 у R_CORR.
        Assert.True(map["R_DEST"].TransitPipeLengthInRoomM >= 5.9);
        Assert.True(map["R_DEST"].TransitHeatGainUpWatts > 0.5);
    }

    /// <summary>Живой прогон обновлённой DLL agk_fh_core.dll v2.6 на фикстуре реального дома с Q8/Q7 и профилем DualElbow.</summary>
    [Fact]
    public void NativeCoreV26_RealHouse_ReturnsQ8TelemetryQ7ForeignTransitsAndZeroHorizontalSBends()
    {
        if (!NativeFloorHeatingBridge.IsAvailable)
            return;

        var fixturePath = Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..",
            "SmartCon.IntegrationTests", "FloorHeating", "Fixtures", "user_apt_CollectorInCorridor.json");
        Assert.True(File.Exists(fixturePath), "Фикстура не найдена: " + fixturePath);

        var baseGraph = FloorHeatingJsonSerializer.DeserializeFloorGraph(File.ReadAllText(fixturePath));
        var (eq45, eq90, eq180) = FloorHeatingHydraulicsEngine.ComputeFittingEquivalentLengthsMm(
            16.0, 2.2, 0.007, FhBendMode.Manual5d);

        var rooms = baseGraph.Rooms.Select(r => r with
        {
            Params = r.Params with
            {
                SBendProfile = FhSBendProfile.DualElbow,
                Elbow45EqLengthMm = eq45,
                Elbow90EqLengthMm = eq90,
                UTurn180EqLengthMm = eq180,
                BalanceMode = FhCircuitBalanceMode.PressureDropProxy
            }
        }).ToList();

        var graphDualLayer = baseGraph with
        {
            Rooms = rooms,
            Mode = FhFloorRoutingMode.DualLayerSubSlab,
            SBendProfile = FhSBendProfile.DualElbow
        };
        var graphSingleLayer = baseGraph with
        {
            Rooms = rooms,
            Mode = FhFloorRoutingMode.SingleLayerCutout,
            SBendProfile = FhSBendProfile.DualElbow
        };

        var adapter = new FloorHeatingCoreAdapter();
        var outDual = adapter.RouteFloor(graphDualLayer, prepareRevitPlan: true);
        Assert.True(outDual.Layout.Success);
        Assert.All(outDual.Layout.Rooms.SelectMany(r => r.Circuits), c =>
        {
            Assert.True(c.EquivalentHydraulicLengthMm > c.ActiveLengthMm);
            Assert.True(c.ElbowCount > 0);
            Assert.True(c.TotalTurnAngleDeg > 0.0);
            Assert.True(c.SBendSlots is null || c.SBendSlots.Count == 0);
        });
        var corrDual = outDual.Layout.Rooms.Single(r => r.RoomId == "R_3_539656");
        Assert.True(corrDual.ForeignTransitLengthMm > 1000.0);
        Assert.Equal(0.0, corrDual.ForeignTransitAreaM2, 4);

        var outSingle = adapter.RouteFloor(graphSingleLayer, prepareRevitPlan: true);
        Assert.True(outSingle.Layout.Success);
        var corrSingle = outSingle.Layout.Rooms.Single(r => r.RoomId == "R_3_539656");
        Assert.True(corrSingle.ForeignTransitLengthMm > 1000.0);
        Assert.True(corrSingle.ForeignTransitAreaM2 > 0.5);
    }

    /// <summary>Проверяет десериализацию замечаний аудитора сборки Revit со строковым и числовым уровнем <see cref="FhRevitAssemblyIssueSeverity.Info"/>.</summary>
    [Fact]
    public void RevitAssemblyIssue_SeverityInfo_DeserializesWithoutError()
    {
        const string planJson = """
            {
              "rooms": [],
              "circuits": [],
              "transitions": [],
              "horizontal": {
                "errorCount": 0,
                "issues": [
                  { "severity": "Warning", "code": "PIPE_TIGHT_BETWEEN_FITTINGS", "message": "Тесная прямая", "circuitIndex": 1, "location": { "x": 10, "y": 20 } },
                  { "severity": "Info", "code": "DUAL_ELBOW_USED", "message": "Применён DualElbow", "circuitIndex": 1, "location": { "x": 30, "y": 40 } },
                  { "severity": 2, "code": "INFO_NUM", "message": "Числовой уровень Info", "circuitIndex": 2 }
                ]
              },
              "vertical": { "errorCount": 0, "issues": [] }
            }
            """;

        var plan = FloorHeatingJsonSerializer.DeserializeRevitFloorPlan(planJson);
        var report = plan.Horizontal;
        Assert.NotNull(report);
        Assert.Equal(3, report!.Issues.Count);
        Assert.Equal(FhRevitAssemblyIssueSeverity.Warning, report.Issues[0].Severity);
        Assert.Equal(FhRevitAssemblyIssueSeverity.Info, report.Issues[1].Severity);
        Assert.Equal(FhRevitAssemblyIssueSeverity.Info, report.Issues[2].Severity);
        Assert.True(report.IsConnectorAndCurveValid);
    }
}
