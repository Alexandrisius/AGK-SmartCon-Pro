using System.IO;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Юнит-тесты антикоррупционного адаптера <see cref="FloorHeatingCoreAdapter"/>:
/// in-memory расчёт комнаты, мультиколлекторного этажа с вертикальными переходами ΔZ,
/// round-trip JSON-дампа и приоритета жёсткой сборки <c>Pipe + Elbow + UTurn + SBend</c>.
/// </summary>
public sealed class FloorHeatingCoreAdapterTests
{
    private readonly IFloorHeatingCoreAdapter _adapter = new FloorHeatingCoreAdapter();

    private static FhContour Rect(double x0, double y0, double w, double h) =>
        new([new FhPoint(x0, y0), new FhPoint(x0 + w, y0), new FhPoint(x0 + w, y0 + h), new FhPoint(x0, y0 + h)]);

    [Fact]
    public void GenerateRoom_InMemory_ReturnsPreviewPolylinesAndExactSpecSummaryWithoutCadSlots()
    {
        // Arrange: компактная ванная 2×2.5 м, шаг 150 мм, 5×d (бесплатное превью).
        var request = new FhRoomLayoutRequest(
            "bath_adapter",
            Rect(0, 0, 2000, 2500),
            [],
            new FhEntryPortal(new FhPoint(1000, 0), PreferredEdgeId: 0),
            new FhLayoutParams { PitchMm = 150, BendMode = FhBendMode.Manual5d, SnapGridMm = 50 });

        // Act
        var result = _adapter.GenerateRoom(request);

        // Assert: точные инженерные сводки сохранены, а CAD-дуги и UTurnSlots намеренно вырезаны из бесплатного превью.
        Assert.True(result.Success);
        Assert.Single(result.Circuits);
        Assert.Null(result.Circuits[0].UTurnSlots);
        Assert.Null(result.Circuits[0].SBendSlots);
        Assert.NotEmpty(result.Circuits[0].Primitives);
        Assert.All(result.Circuits[0].Primitives, p => Assert.IsType<FhLineSegment>(p));
        Assert.Single(result.CircuitSpecSummaries);
        Assert.True(result.CircuitSpecSummaries[0].StraightLengthMm > 1000.0);
        Assert.True(result.CircuitSpecSummaries[0].UTurnCount > 0);
        Assert.True(result.CircuitSpecSummaries[0].ElbowCount > 0);
        Assert.NotEmpty(result.CircuitSpecSummaries[0].BendTerms);
    }

    [Fact]
    public void RouteFloor_TwoCollectors_DualLayer_ProducesRigidPlanAndVerticalTransitions()
    {
        // Arrange: две жилые комнаты по краям общего коридора, два независимых коллектора (C1 и C2).
        var roomLeft = new FhFloorRoom(
            "R_Left",
            Rect(0, 0, 3000, 3500),
            [],
            new FhLayoutParams { PitchMm = 200, BendMode = FhBendMode.Manual5d, MaxLoopLengthMm = 120_000, AllowInternalParallelism = false },
            IsHeated: true)
        {
            CollectorId = "C1"
        };
        var corridor = new FhFloorRoom(
            "Corridor",
            Rect(3000, 0, 2000, 3500),
            [],
            new FhLayoutParams { PitchMm = 200, BendMode = FhBendMode.Manual5d, MaxLoopLengthMm = 120_000, AllowInternalParallelism = false },
            IsHeated: false);
        var roomRight = new FhFloorRoom(
            "R_Right",
            Rect(5000, 0, 3000, 3500),
            [],
            new FhLayoutParams { PitchMm = 200, BendMode = FhBendMode.Manual5d, MaxLoopLengthMm = 120_000, AllowInternalParallelism = false },
            IsHeated: true)
        {
            CollectorId = "C2"
        };

        var c1 = new FhFloorCollector("Corridor", new FhPoint(3000, 500), SpanMm: 600, PortPitchMm: 50, ForwardDir: new FhPoint(1, 0))
        {
            CollectorId = "C1",
            MaxCircuits = 4
        };
        var c2 = new FhFloorCollector("Corridor", new FhPoint(5000, 500), SpanMm: 600, PortPitchMm: 50, ForwardDir: new FhPoint(-1, 0))
        {
            CollectorId = "C2",
            MaxCircuits = 4
        };

        var doorLeft = new FhDoorPortal("D1", "Corridor", "R_Left", new FhPoint(3000, 1500), new FhPoint(0, 1), 0, 800);
        var doorRight = new FhDoorPortal("D2", "Corridor", "R_Right", new FhPoint(5000, 1500), new FhPoint(0, 1), 0, 800);

        var graph = new FhFloorGraph(
            Collector: c1,
            Rooms: [roomLeft, corridor, roomRight],
            Doors: [doorLeft, doorRight],
            Mode: FhFloorRoutingMode.DualLayerSubSlab,
            GridOrigin: new FhPoint(0, 0),
            ElevationShiftMm: 100.0)
        {
            Collectors = [c1, c2]
        };

        // Act: без активной лицензии платный этап Prepare возвращает LICENSE_*, а бесплатная маршрутизация этажа успешна.
        var output = _adapter.RouteFloor(graph, prepareRevitPlan: true);

        // Assert: бесплатная маршрутизация этажа успешна, отдаёт точные сводки и не раскрывает CAD-слоты.
        Assert.True(output.Layout.Success, string.Join("; ", output.Layout.Diagnostics.Select(d => d.Code + ":" + d.Message)));
        Assert.NotNull(output.Layout.CollectorForwardDirs);
        Assert.Contains("C1", output.Layout.CollectorForwardDirs!.Keys);
        Assert.Contains("C2", output.Layout.CollectorForwardDirs!.Keys);
        Assert.Equal(true, output.Layout.PreviewIsFullyRigid);
        Assert.True(output.Layout.CircuitSpecSummaries.Count >= 2);
        Assert.All(output.Layout.Transits, t =>
        {
            Assert.Null(t.SupplyRise);
            Assert.Null(t.ReturnRise);
        });

        // Проверяем 100% точную бесплатную гидравлику по CircuitSpecSummaries без RevitFloorPlan.
        var previewSettings = new FhProjectSettings
        {
            Collectors =
            [
                new FhCollectorSettings { CollectorId = "C1", RoomId = "Corridor", CenterPoint = c1.CenterPoint },
                new FhCollectorSettings { CollectorId = "C2", RoomId = "Corridor", CenterPoint = c2.CenterPoint }
            ]
        };
        var previewHyd = FloorHeatingHydraulicsEngine.EvaluateFloorPreview(
            output.Layout,
            previewSettings,
            new Dictionary<string, FhRoomThermalResult>());
        Assert.Equal(output.Layout.CircuitSpecSummaries.Count, previewHyd.Count);
        Assert.All(previewHyd, h =>
        {
            Assert.True(h.TotalLengthM > 10.0);
            Assert.True(h.ElbowCount > 0);
            Assert.True(h.TotalPressureDropKpa > 0.0);
        });

        if (output.RevitPlan is null)
        {
            Assert.True(FhLicenseErrorCodes.IsLicenseError(output.RevitPrepareError), output.RevitPrepareError);
            return;
        }

        // Если лицензия активна, сверяем совпадение бесплатной и платной гидравлики.
        var revitHyd = FloorHeatingHydraulicsEngine.EvaluateFloor(
            output.RevitPlan,
            previewSettings,
            new Dictionary<string, FhRoomThermalResult>());
        Assert.Equal(revitHyd.Count, previewHyd.Count);
        for (var i = 0; i < revitHyd.Count; i++)
        {
            Assert.InRange(Math.Abs(revitHyd[i].TotalLengthM - previewHyd[i].TotalLengthM), 0.0, 0.25);
            Assert.InRange(Math.Abs(revitHyd[i].TotalPressureDropKpa - previewHyd[i].TotalPressureDropKpa), 0.0, 0.25);
        }

        Assert.True(output.RevitPlan.IsFullyRigidRevitBuild);
        Assert.Contains(output.RevitPlan.Circuits, c => c.CollectorId == "C1");
        Assert.Contains(output.RevitPlan.Circuits, c => c.CollectorId == "C2");
        Assert.Contains(output.RevitPlan.Circuits, c => c.Transitions.Count == 2);

        // Проверяем перевод вертикальной утки из (пробег, отметка) в мировые XY + Z.
        var firstTransition = output.RevitPlan.Circuits.First(c => c.Transitions.Count > 0).Transitions[0];
        var vPlan = FloorHeatingRevitPlanBuilder.BuildFloorTransitionPlan(
            firstTransition,
            new FhBuildOptions { OriginOffsetXMm = 1000.0, OriginOffsetYMm = 2000.0 });
        Assert.True(vPlan.IsVerticalTransition);
        Assert.True(vPlan.AxialLengthMm > 50.0);
        Assert.True(vPlan.LateralOffsetMm > 50.0);
    }

    [Fact]
    public void FloorDump_RoundTripJson_PreservesCollectorsAndRebuildsIdentically()
    {
        // Arrange
        var c1 = new FhFloorCollector("Corridor", new FhPoint(0, 500), 600, ForwardDir: new FhPoint(1, 0)) { CollectorId = "C1", MaxCircuits = 6 };
        var graph = new FhFloorGraph(
            Collector: c1,
            Rooms:
            [
                new FhFloorRoom("Corridor", Rect(0, 0, 2000, 3000), [], new FhLayoutParams { PitchMm = 200 }, IsHeated: false),
                new FhFloorRoom("Room1", Rect(2000, 0, 3000, 3000), [], new FhLayoutParams { PitchMm = 200 }, IsHeated: true) { CollectorId = "C1" }
            ],
            Doors: [new FhDoorPortal("D1", "Corridor", "Room1", new FhPoint(2000, 1200), new FhPoint(0, 1), 0, 800)],
            Mode: FhFloorRoutingMode.DualLayerSubSlab)
        {
            Collectors = [c1]
        };

        var tempDir = Path.Combine(Path.GetTempPath(), "SmartConTests_FhDump_" + Guid.NewGuid().ToString("N"));
        try
        {
            // Act
            var dumpPath = FloorHeatingJsonSerializer.SaveFloorDump(tempDir, "test_floor", graph);
            var restored = FloorHeatingJsonSerializer.DeserializeFloorGraph(File.ReadAllText(dumpPath));

            // Assert
            Assert.Single(restored.EffectiveCollectors);
            Assert.Equal("C1", restored.EffectiveCollectors[0].CollectorId);
            Assert.Equal(6, restored.EffectiveCollectors[0].MaxCircuits);
            Assert.Equal(FhFloorRoutingMode.DualLayerSubSlab, restored.Mode);
            Assert.Equal(2, restored.Rooms.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildCircuitPlan_UTurnFamilyWithoutSlots_LeavesGapWithoutFlexOrChords()
    {
        // Arrange: спецдуга без заполненных UTurnSlots в режиме UTurnFamily не должна подменяться хордами.
        var omega = new FhCircularArc(
            new FhPoint(500, 80), 80, -Math.PI * 0.5, Math.PI,
            FhBranchRole.CenterTurn, IsOmegaOrS: true, ArcKind: FhArcKind.OmegaHead, SpecialGroupId: 7);
        var circuit = new FhCircuitLayout(
            0, "z0",
            [
                new FhLineSegment(new FhPoint(0, 0), omega.Start, FhBranchRole.LoopSupply),
                omega,
                new FhLineSegment(omega.End, new FhPoint(0, 160), FhBranchRole.LoopReturn)
            ],
            new FhPoint(0, 0), new FhPoint(0, 160), 1100, 0, 0);

        // Act
        var plan = FloorHeatingRevitPlanBuilder.BuildCircuitPlan(
            circuit,
            new FhBuildOptions { SpecialBendMode = FhSpecialBendMode.UTurnFamily });

        // Assert: ровно 2 прямые трубы с разрывом и предупреждением SpecialBendFallback, 0 хорд.
        Assert.Equal(2, plan.Segments.Count);
        Assert.NotNull(plan.Segments[1].BreakChainBefore);
        Assert.Contains(plan.Issues, i => i.Kind == FhBuildIssueKind.SpecialBendFallback);
    }

    [Fact]
    public void NonRigidRevitFloorPlan_ReportsFalseOnIsFullyRigidRevitBuild()
    {
        // Arrange: искусственный отчёт с ошибкой жёсткой сборки.
        var plan = new FhRevitFloorPlan(
            Circuits: [],
            Horizontal: new FhRevitAssemblyReport
            {
                IsConnectorAndCurveValid = true,
                IsFullyRigidRevitBuild = false,
                Issues = [new FhRevitAssemblyIssue(FhRevitAssemblyIssueSeverity.Error, "NON_RIGID_TEST", "Нужна ручная доводка")]
            },
            Vertical: null);

        // Assert
        Assert.False(plan.IsFullyRigidRevitBuild);
    }

    [Fact]
    public void RouteFloor_PreservesAllLayoutParamsInHeatingAreas()
    {
        // Arrange: задаём нестандартные значения полей, которые раньше терялись при маппинге HeatingAreas.
        var customParams = new FhLayoutParams
        {
            PitchMm = 150,
            DefaultExteriorWallOffsetMm = 120,
            DefaultInteriorWallOffsetMm = 160,
            DefaultHoleOffsetMm = 140,
            MinTransitPitchMm = 80,
            TargetLengthSpreadPct = 12,
            MaxAllowedSpreadPct = 18,
            MaxCenterGapMm = 260,
            EnableAdaptiveInfill = false,
            ExternalTransitLengthMm = 1500,
            Pattern = FhLayoutPattern.Snail,
            MaxZoneAspectRatio = 2.8,
            EnableComfortLoopFallback = false,
            AllowInternalParallelism = false
        };

        var c1 = new FhFloorCollector("Corridor", new FhPoint(0, 2000), 1000, ForwardDir: new FhPoint(1, 0))
        {
            CollectorId = "C1",
            MaxCircuits = 6
        };
        var graph = new FhFloorGraph(
            Collector: c1,
            Rooms:
            [
                new FhFloorRoom("Corridor", Rect(0, 0, 4000, 4500), [], customParams, IsHeated: true) { CollectorId = "C1" },
                new FhFloorRoom("Room1", Rect(4000, 0, 3500, 4500), [], new FhLayoutParams { PitchMm = 200 }, IsHeated: true) { CollectorId = "C1" }
            ],
            Doors: [new FhDoorPortal("D1", "Corridor", "Room1", new FhPoint(4000, 1600), new FhPoint(0, 1), 0, 800)],
            Mode: FhFloorRoutingMode.SingleLayerCutout)
        {
            Collectors = [c1]
        };

        // Act: бесплатная маршрутизация этажа должна сохранить все поля LayoutParams независимо от лицензии на Prepare.
        var output = _adapter.RouteFloor(graph, prepareRevitPlan: false);

        // Assert
        Assert.True(output.Layout.Success, string.Join("; ", output.Layout.Diagnostics.Select(d => d.Code + ":" + d.Message)));
        var areas = output.Layout.Rooms.First(r => r.RoomId == "Corridor").HeatingAreas;
        Assert.NotEmpty(areas);
        var area = areas[0];
        var p = area.Request.Params;
        Assert.Equal(customParams.DefaultExteriorWallOffsetMm, p.DefaultExteriorWallOffsetMm);
        Assert.Equal(customParams.DefaultInteriorWallOffsetMm, p.DefaultInteriorWallOffsetMm);
        Assert.Equal(customParams.DefaultHoleOffsetMm, p.DefaultHoleOffsetMm);
        Assert.Equal(customParams.MinTransitPitchMm, p.MinTransitPitchMm);
        Assert.Equal(customParams.TargetLengthSpreadPct, p.TargetLengthSpreadPct);
        Assert.Equal(customParams.MaxAllowedSpreadPct, p.MaxAllowedSpreadPct);
        Assert.Equal(customParams.MaxCenterGapMm, p.MaxCenterGapMm);
        Assert.Equal(customParams.EnableAdaptiveInfill, p.EnableAdaptiveInfill);
        // Ядро явно обнуляет ExternalTransitLengthMm=0 для внутренних HeatingAreas комнаты со шкафом.
        Assert.Equal(0, p.ExternalTransitLengthMm);
        Assert.Equal(customParams.Pattern, p.Pattern);
        Assert.Equal(customParams.MaxZoneAspectRatio, p.MaxZoneAspectRatio);
        Assert.Equal(customParams.EnableComfortLoopFallback, p.EnableComfortLoopFallback);
        Assert.Equal(customParams.AllowInternalParallelism, p.AllowInternalParallelism);
    }

    [Fact]
    public void BuildCircuitPlan_ShortLineAfterUTurn_DoesNotLinkSlotToDistantSegmentAndKeepsBreak()
    {
        // Arrange: после UTurn идёт слишком короткий прямой отрезок (1 мм), за ним нормальный сегмент.
        var uArc = new FhCircularArc(
            new FhPoint(500, 100), 100, -Math.PI * 0.5, Math.PI,
            FhBranchRole.CenterTurn, IsOmegaOrS: true, ArcKind: FhArcKind.U180Turn, SpecialGroupId: 1);
        var slot = new FhUTurnSlot(
            SlotIndex: 0,
            Kind: FhUTurnSlotKind.PlainU180,
            StartPrimitiveIndex: 1,
            EndPrimitiveIndex: 1,
            PortIn: uArc.Start,
            PortOut: uArc.End,
            InsertPoint: new FhPoint(500, 100),
            ForwardDir: new FhPoint(1, 0),
            RotationRad: 0,
            SpanMm: 200,
            NominalPitchMm: 200,
            DepthMm: 100,
            BendRadiusMm: 100,
            AnalyticalLengthMm: uArc.LengthMm,
            IsCoplanarPorts: true,
            IsCenterTurn: true,
            SpecialGroupId: 1);

        var circuit = new FhCircuitLayout(
            0, "z0",
            [
                new FhLineSegment(new FhPoint(0, 0), uArc.Start, FhBranchRole.LoopSupply),
                uArc,
                new FhLineSegment(uArc.End, new FhPoint(499, 200), FhBranchRole.LoopReturn),
                new FhLineSegment(new FhPoint(499, 200), new FhPoint(0, 200), FhBranchRole.LoopReturn)
            ],
            new FhPoint(0, 0), new FhPoint(0, 200), 1300, 0, 0,
            UTurnSlots: [slot]);

        // Act
        var plan = FloorHeatingRevitPlanBuilder.BuildCircuitPlan(
            circuit,
            new FhBuildOptions { SpecialBendMode = FhSpecialBendMode.UTurnFamily });

        // Assert: разрыв цепочки отводов сохранён, а OutSegmentIndex НЕ привязался к дальнему сегменту.
        Assert.Equal(2, plan.Segments.Count);
        Assert.NotNull(plan.Segments[1].BreakChainBefore);
        Assert.Single(plan.UTurns);
        Assert.Equal(0, plan.UTurns[0].InSegmentIndex);
        Assert.Null(plan.UTurns[0].OutSegmentIndex);
        Assert.Contains(plan.Issues, i => i.Kind == FhBuildIssueKind.SegmentTooShort);
    }

    [Fact]
    public void BuildCircuitPlan_NormalArcAfterUTurn_DoesNotLinkSlotToSegmentAfterArc()
    {
        // Arrange: после UTurn идёт обычная 90°-дуга (без промежуточного Line), затем прямая.
        var uArc = new FhCircularArc(
            new FhPoint(500, 100), 100, -Math.PI * 0.5, Math.PI,
            FhBranchRole.CenterTurn, IsOmegaOrS: true, ArcKind: FhArcKind.U180Turn, SpecialGroupId: 1);
        var normalArc = new FhCircularArc(
            new FhPoint(500, 280), 80, -Math.PI * 0.5, -Math.PI * 0.5,
            FhBranchRole.LoopReturn, IsOmegaOrS: false);
        var slot = new FhUTurnSlot(
            SlotIndex: 0,
            Kind: FhUTurnSlotKind.PlainU180,
            StartPrimitiveIndex: 1,
            EndPrimitiveIndex: 1,
            PortIn: uArc.Start,
            PortOut: uArc.End,
            InsertPoint: new FhPoint(500, 100),
            ForwardDir: new FhPoint(1, 0),
            RotationRad: 0,
            SpanMm: 200,
            NominalPitchMm: 200,
            DepthMm: 100,
            BendRadiusMm: 100,
            AnalyticalLengthMm: uArc.LengthMm,
            IsCoplanarPorts: true,
            IsCenterTurn: true,
            SpecialGroupId: 1);

        var circuit = new FhCircuitLayout(
            0, "z0",
            [
                new FhLineSegment(new FhPoint(0, 0), uArc.Start, FhBranchRole.LoopSupply),
                uArc,
                normalArc,
                new FhLineSegment(normalArc.End, new FhPoint(0, normalArc.End.Y), FhBranchRole.LoopReturn)
            ],
            new FhPoint(0, 0), new FhPoint(0, normalArc.End.Y), 1500, 0, 0,
            UTurnSlots: [slot]);

        // Act
        var plan = FloorHeatingRevitPlanBuilder.BuildCircuitPlan(
            circuit,
            new FhBuildOptions { SpecialBendMode = FhSpecialBendMode.UTurnFamily });

        // Assert: OutSegmentIndex не должен «перепрыгнуть» обычную дугу к следующему FhLineSegment.
        Assert.Single(plan.UTurns);
        Assert.Equal(0, plan.UTurns[0].InSegmentIndex);
        Assert.Null(plan.UTurns[0].OutSegmentIndex);
    }
}
