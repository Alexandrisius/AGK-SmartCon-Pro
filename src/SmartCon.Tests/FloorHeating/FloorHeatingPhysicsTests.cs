using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Тесты теплотехники (Valtec 6.2 / 6.3 / 6.4) и пофитинговой гидравлики (Дарси–Вейсбах + Σζ без коэффициента 1.3).
/// </summary>
public sealed class FloorHeatingPhysicsTests
{
    [Fact]
    public void ValtecAnalytical_ForwardAndInverse_AreConsistent()
    {
        var project = new FhProjectSettings
        {
            ThermalMethod = FhThermalMethod.ValtecAnalytical,
            PipeOuterDiameterMm = 16.0,
            PipeWallThicknessMm = 2.2,
            PipeLambda = 0.38
        };
        var pie = FhFloorPieSettings.Default();
        var room = new FhRoomDesignSettings
        {
            HeatLossMode = FhHeatLossMode.SpecificWPerM2,
            HeatLossValue = 80.0,
            IndoorTempC = 20.0,
            CoveringPresetId = "ceramic_tile",
            PitchMm = 150.0,
            MaxSurfaceTempC = 29.0
        };

        var r1 = FloorHeatingThermalEngine.CalculateRoom("R1", 20.0, room, pie, project, 40.0, 35.0);
        Assert.True(r1.RequiredFluidAvgTempC > 30.0 && r1.RequiredFluidAvgTempC < 55.0);
        Assert.True(r1.FloorMinTempC <= r1.FloorAvgTempC);
        Assert.True(r1.FloorAvgTempC <= r1.FloorMaxTempC);
        Assert.True(r1.ResistanceUp > 0.1 && r1.ResistanceDown > 1.0);

        // Повторный расчёт при найденной t₀ должен дать удельный поток вверх, близкий к требуемым 80 Вт/м².
        var tReq = r1.RequiredFluidAvgTempC;
        var r2 = FloorHeatingThermalEngine.CalculateRoom("R1", 20.0, room, pie, project, tReq + 2.5, tReq - 2.5);
        Assert.InRange(r2.ActualUpwardWPerM2, 76.0, 84.0);
    }

    [Fact]
    public void ValtecCoefficients_HigherCoveringResistance_ReducesHeatOutput()
    {
        var project = new FhProjectSettings { ThermalMethod = FhThermalMethod.ValtecCoefficients };
        var pie = FhFloorPieSettings.Default();
        var tile = new FhRoomDesignSettings { CoveringPresetId = "ceramic_tile", PitchMm = 150.0, HeatLossValue = 70.0 };
        var carpet = new FhRoomDesignSettings { CoveringPresetId = "carpet_thin", PitchMm = 150.0, HeatLossValue = 70.0 };

        var rTile = FloorHeatingThermalEngine.CalculateRoom("R1", 15.0, tile, pie, project, 40.0, 35.0);
        var rCarpet = FloorHeatingThermalEngine.CalculateRoom("R1", 15.0, carpet, pie, project, 40.0, 35.0);

        Assert.True(rTile.ActualUpwardWPerM2 > rCarpet.ActualUpwardWPerM2 * 1.4);
        Assert.True(rCarpet.RequiredFluidAvgTempC > rTile.RequiredFluidAvgTempC);
    }

    [Fact]
    public void ValtecAnalytical_OnGround_UsesFormula634()
    {
        var pieSlab = new FhFloorPieSettings
        {
            IsOnGround = false,
            LayersBelow = new[] { new FhFloorLayer("ЭППС", 100, 0.035) }
        };
        var pieGround = pieSlab with { IsOnGround = true, GroundZone = 2 };

        var rSlab = FloorHeatingThermalEngine.ComputeDownwardResistance(pieSlab);
        var rGround = FloorHeatingThermalEngine.ComputeDownwardResistance(pieGround);
        Assert.True(rGround > rSlab + 1.5);
    }

    [Fact]
    public void Hydraulics_MatchesFlowFormulaAndBalancesCriticalLoop()
    {
        var prj = new FhProjectSettings
        {
            PipeOuterDiameterMm = 16.0,
            PipeWallThicknessMm = 2.2,
            PipeRoughnessMm = 0.007,
            Collectors = new List<FhCollectorSettings>
            {
                new() { CollectorId = "C1", SupplyTempC = 40.0, ReturnTempC = 35.0, LoopValveKv = 1.2 }
            }
        };

        var longPrims = new List<FhPathPrimitive>
        {
            new FhLineSegment(new FhPoint(0, 0), new FhPoint(80_000, 0), FhBranchRole.LoopSupply)
        };
        var shortPrims = new List<FhPathPrimitive>
        {
            new FhLineSegment(new FhPoint(0, 0), new FhPoint(30_000, 0), FhBranchRole.LoopSupply)
        };
        var uSlot = new FhUTurnSlot(
            0, FhUTurnSlotKind.PlainU180, -1, -1,
            new FhPoint(0, 0), new FhPoint(0, 150), new FhPoint(0, 75), new FhPoint(1, 0),
            0, 150, 150, 75, 75, Math.PI * 75, true, true);

        var cLong = new FhRevitFloorCircuit(
            "R1", 0, 0, 1, 16,
            new[] { new FhRevitFloorRun(0, new FhCircuitLayout(0, "Z1", longPrims, new(0, 0), new(0, 150), 80_000, 0, 0, UTurnSlots: new[] { uSlot })) },
            Array.Empty<FhRevitFloorTransition>())
        { CollectorId = "C1" };

        var cShort = new FhRevitFloorCircuit(
            "R2", 1, 2, 3, 16,
            new[] { new FhRevitFloorRun(0, new FhCircuitLayout(1, "Z2", shortPrims, new(0, 0), new(0, 150), 30_000, 0, 0)) },
            Array.Empty<FhRevitFloorTransition>())
        { CollectorId = "C1" };

        var plan = new FhRevitFloorPlan(
            new[] { cLong, cShort },
            new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true },
            null);

        var thermal = new Dictionary<string, FhRoomThermalResult>
        {
            ["R1"] = new() { RoomId = "R1", RequiredHeatWatts = 1200, DownwardLossWatts = 100 },
            ["R2"] = new() { RoomId = "R2", RequiredHeatWatts = 600, DownwardLossWatts = 50 }
        };

        var res = FloorHeatingHydraulicsEngine.EvaluateFloor(plan, prj, thermal);
        Assert.Equal(2, res.Count);
        var longRes = res[0];
        var shortRes = res[1];

        // G ≈ 0.86 * Q[кВт] / ΔT[К] → для 1.3 кВт и ΔT=5 К: ≈ 224 кг/ч ≈ 3.7 л/мин.
        Assert.InRange(longRes.MassFlowKgH, 215.0, 232.0);
        Assert.True(longRes.IsCriticalCircuit);
        Assert.False(shortRes.IsCriticalCircuit);
        Assert.True(longRes.SumZeta > 0.1);
        Assert.True(longRes.LocalPressureDropKpa > 0.0);
        Assert.True(longRes.TotalPressureDropKpa > shortRes.TotalPressureDropKpa);
        Assert.True(shortRes.BalancingDropKpa > 0.0);
        Assert.True(shortRes.RecommendedKv < longRes.RecommendedKv);
    }

    [Fact]
    public void PhysicsCalculator_InterfaceEvaluate_ReturnsValidResults()
    {
        IFloorHeatingPhysicsCalculator calc = new FloorHeatingHydraulicsEngine();
        var list = calc.Evaluate(new[]
        {
            new FhCircuitPhysicsInput("C1", "R1", 0, 75_000, 16, 150, 900, 18, 2, 1, 2)
        });
        Assert.Single(list);
        Assert.True(list[0].FlowRateLpm > 1.5);
        Assert.True(list[0].PressureDropKpa > 1.0);
        Assert.True(list[0].VelocityMs > 0.1);
    }

    [Fact]
    public void ProjectSettings_JsonRoundTrip_PreservesPieCollectorsAndRooms()
    {
        var original = new FhProjectSettings
        {
            ThermalMethod = FhThermalMethod.ValtecCoefficients,
            RoutingMode = FhFloorRoutingMode.SingleLayerCutout,
            ElevationShiftMm = 100,
            Collectors = new List<FhCollectorSettings>
            {
                new() { CollectorId = "C1", RoomId = "R_9", CenterPoint = new FhPoint(100, 200), SupplyTempC = 45, ReturnTempC = 35, LoopValveKv = 1.4 }
            },
            Rooms = new Dictionary<string, FhRoomDesignSettings>
            {
                ["R_1"] = new() { HeatLossMode = FhHeatLossMode.TotalWatts, HeatLossValue = 1150, CoveringPresetId = "laminate", ForcedCircuitCount = 2 }
            },
            SpatialKind = FhSpatialKind.Space,
            SelectedElementIds = new List<long> { 101, 102 }
        };

        var json = FloorHeatingJsonSerializer.SerializeProjectSettings(original);
        var restored = FloorHeatingJsonSerializer.DeserializeProjectSettings(json);

        Assert.Equal(FhThermalMethod.ValtecCoefficients, restored.ThermalMethod);
        Assert.Equal(FhFloorRoutingMode.SingleLayerCutout, restored.RoutingMode);
        Assert.Equal(FhSpatialKind.Space, restored.SpatialKind);
        Assert.Single(restored.Collectors);
        Assert.Equal(45, restored.Collectors[0].SupplyTempC);
        Assert.Equal(1150, restored.Rooms["R_1"].HeatLossValue);
        Assert.Equal(2, restored.Rooms["R_1"].ForcedCircuitCount);
        Assert.Equal(2, restored.SelectedElementIds.Count);
    }

    /// <summary>Проверяет строгую монотонность теплоотдачи транзитов по типам изоляции и режиму 2 слоёв.</summary>
    [Fact]
    public void TransitThermal_InsulationAndDualLayer_FollowsPhysicalHierarchy()
    {
        var pieBase = FhFloorPieSettings.Default();
        var prjSingle = new FhProjectSettings { RoutingMode = FhFloorRoutingMode.SingleLayerCutout };
        var prjDual = new FhProjectSettings { RoutingMode = FhFloorRoutingMode.DualLayerSubSlab };

        var mNone = FloorHeatingTransitThermalEngine.BuildTransitPipeModel(
            pieBase with { TransitInsulation = FhTransitInsulation.None }, prjSingle, 0.01, 0.07);
        var mCorr = FloorHeatingTransitThermalEngine.BuildTransitPipeModel(
            pieBase with { TransitInsulation = FhTransitInsulation.CorrugatedSleeve }, prjSingle, 0.01, 0.07);
        var mPe6 = FloorHeatingTransitThermalEngine.BuildTransitPipeModel(
            pieBase with { TransitInsulation = FhTransitInsulation.PeFoam6mm }, prjSingle, 0.01, 0.07);
        var mPe9 = FloorHeatingTransitThermalEngine.BuildTransitPipeModel(
            pieBase with { TransitInsulation = FhTransitInsulation.PeFoam9mm }, prjSingle, 0.01, 0.07);
        var mDual = FloorHeatingTransitThermalEngine.BuildTransitPipeModel(
            pieBase with { TransitInsulation = FhTransitInsulation.PeFoam6mm, DualLayerTransitInsulAboveMm = 30 }, prjDual, 0.01, 0.10);

        var (qNone, _) = FloorHeatingTransitThermalEngine.ComputeLinearHeatFlux(mNone, 38.5, 20.0, 18.0);
        var (qCorr, _) = FloorHeatingTransitThermalEngine.ComputeLinearHeatFlux(mCorr, 38.5, 20.0, 18.0);
        var (qPe6, _) = FloorHeatingTransitThermalEngine.ComputeLinearHeatFlux(mPe6, 38.5, 20.0, 18.0);
        var (qPe9, _) = FloorHeatingTransitThermalEngine.ComputeLinearHeatFlux(mPe9, 38.5, 20.0, 18.0);
        var (qDual, _) = FloorHeatingTransitThermalEngine.ComputeLinearHeatFlux(mDual, 38.5, 20.0, 18.0);

        // Строгая физическая монотонность: голая > гофра > Энергофлекс 6 мм > Энергофлекс 9 мм > 2 слоя в ЭППС.
        Assert.True(qNone > qCorr);
        Assert.True(qCorr > qPe6 * 1.4);
        Assert.True(qPe6 > qPe9);
        Assert.True(qPe6 > qDual * 2.0);
        Assert.InRange(qNone, 6.0, 12.0);
        Assert.InRange(qPe6, 2.5, 6.0);
        Assert.InRange(qDual, 0.4, 2.5);
    }

    /// <summary>Регрессия проходного санузла 19.7 м²: вычет транзитов удерживает ΔP одного контура ниже 20 кПа и не завышает t₀.</summary>
    [Fact]
    public void TransitThermal_PassThroughBathroom_SubtractsTransitHeatAndArea_KeepsSingleLoopUnder20Kpa()
    {
        // Регрессия сценария «Санузел 4 (19.7 м²)» в 1 слое: 10 транзитов занимают ~7.5 м² пола.
        var settings = new FhProjectSettings
        {
            RoutingMode = FhFloorRoutingMode.SingleLayerCutout,
            PipeOuterDiameterMm = 16.0,
            PipeWallThicknessMm = 2.2,
            PipeRoughnessMm = 0.007,
            MaxLoopPressureDropKpa = 20.0,
            Pie = FhFloorPieSettings.Default() with { TransitInsulation = FhTransitInsulation.PeFoam6mm },
            Collectors = new List<FhCollectorSettings>
            {
                new() { CollectorId = "C1", RoomId = "R_BATH", SupplyTempC = 42.0, ReturnTempC = 35.0, LoopValveKv = 1.2 }
            },
            Rooms = new Dictionary<string, FhRoomDesignSettings>
            {
                ["R_BATH"] = new() { IsHeated = true, HeatLossMode = FhHeatLossMode.SpecificWPerM2, HeatLossValue = 80.0, PitchMm = 250.0, MaxSurfaceTempC = 31.0 },
                ["R_CORR"] = new() { IsHeated = false, HeatLossValue = 0.0, IndoorTempC = 20.0 },
                ["R_FAR"] = new() { IsHeated = true, HeatLossMode = FhHeatLossMode.SpecificWPerM2, HeatLossValue = 80.0, PitchMm = 250.0 }
            }
        };

        // Прямоугольный вырез транзитов 4000 × 1900 мм = 7.6 м² в санузле.
        var transitHole = new FhHole("T_CH", new FhContour(new[]
        {
            new FhPoint(0, 0), new FhPoint(4000, 0), new FhPoint(4000, 1900), new FhPoint(0, 1900)
        }), FhHoleKind.TransitChannel);

        // 10 транзитных контуров проходят по 3.8 м через санузел и 6 м через коридор к дальней комнате.
        var transits = new List<FhFloorTransit>();
        for (var i = 0; i < 10; i++)
        {
            var pBath = new FhFloorPassage("R_BATH", "D1",
                new FhPathPrimitive[] { new FhLineSegment(new(0, 0), new(3800, 0), FhBranchRole.TransitSupply) },
                new FhPathPrimitive[] { new FhLineSegment(new(3800, 50), new(0, 50), FhBranchRole.TransitReturn) });
            var pCorr = new FhFloorPassage("R_CORR", "D2",
                new FhPathPrimitive[] { new FhLineSegment(new(0, 0), new(6000, 0), FhBranchRole.TransitSupply) },
                new FhPathPrimitive[] { new FhLineSegment(new(6000, 50), new(0, 50), FhBranchRole.TransitReturn) });
            transits.Add(new FhFloorTransit("R_FAR", i, i * 2, i * 2 + 1, new[] { pBath, pCorr }, 0)
            {
                CollectorId = "C1",
                LengthMm = 19_600
            });
        }

        var bathRoomLayout = new FhFloorRoomLayout(
            "R_BATH", null, new[] { transitHole },
            new[] { new FhCircuitLayout(0, "Z0", new FhPathPrimitive[] { new FhLineSegment(new(0, 0), new(45_000, 0), FhBranchRole.LoopSupply) }, new(0, 0), new(0, 50), 45_000, 0, 0) },
            Array.Empty<FhZonePartition>(), Array.Empty<FhContour>(), Array.Empty<FhUnreachableZone>())
        { CollectorId = "C1" };

        var farCircuits = Enumerable.Range(0, 10)
            .Select(i => new FhCircuitLayout(i, "ZF" + i, new FhPathPrimitive[] { new FhLineSegment(new(0, 0), new(50_000, 0), FhBranchRole.LoopSupply) }, new(0, 0), new(0, 50), 50_000, 0, 19_600))
            .ToList();
        var farRoomLayout = new FhFloorRoomLayout(
            "R_FAR", null, Array.Empty<FhHole>(), farCircuits,
            Array.Empty<FhZonePartition>(), Array.Empty<FhContour>(), Array.Empty<FhUnreachableZone>())
        { CollectorId = "C1" };

        var layout = new FhFloorLayoutResult(true, new[] { bathRoomLayout, farRoomLayout }, transits, 1, null, Array.Empty<FhDiagnostic>(), Array.Empty<string>());
        var (_, map) = FloorHeatingTransitThermalEngine.EvaluateFloor(
            settings,
            new[] { ("R_BATH", 19.7), ("R_CORR", 14.0), ("R_FAR", 120.0) },
            layout);

        var bath = map["R_BATH"];
        Assert.InRange(bath.TransitAreaM2, 7.0, 8.0);
        Assert.InRange(bath.EffectiveHeatedAreaM2, 11.5, 13.0);
        Assert.True(bath.TransitHeatGainUpWatts > 200.0);
        Assert.Equal(1576.0, bath.RequiredHeatWatts, precision: 0);
        // По сравнению с полной нагрузкой 19.7 * 89.2 ≈ 1757 Вт нагрузка собственного контура резко снизилась.
        Assert.True(bath.OwnLoopsDesignHeatWatts.HasValue && bath.OwnLoopsDesignHeatWatts.Value < 1350.0);
        // t₀ треб. считается по остаточной нагрузке (за вычетом транзитов) — не завышается и не провоцирует ложную краевую зону.
        Assert.True(bath.RequiredFluidAvgTempC < 43.0, $"Ожидалось t₀ треб. < 43 °C, получено {bath.RequiredFluidAvgTempC} °C");
        Assert.True(bath.Note is null || !bath.Note.Contains("краевая зона"), $"Ложное предупреждение о краевой зоне: {bath.Note}");

        // Неотапливаемый коридор тоже попал в сводку с реальным приходом тепла от транзитов.
        Assert.True(map.ContainsKey("R_CORR"));
        Assert.False(map["R_CORR"].IsHeated);
        Assert.True(map["R_CORR"].TransitHeatGainUpWatts > 300.0);

        // Дальняя комната фиксирует остывание теплоносителя в подающем транзите.
        var far = map["R_FAR"];
        Assert.True(far.TransitSupplyCoolingC > 0.05);
        Assert.True(far.EffectiveSupplyTempC < 42.0);
        Assert.True(far.ExternalTransitLossPerLoopWatts > 20.0);

        // Гидравлика одного контура санузла длиной 45 м уверенно укладывается ниже 20 кПа (1 контур, а не 2!).
        var bathCircuit = new FhRevitFloorCircuit(
            "R_BATH", 0, 0, 1, 16,
            new[] { new FhRevitFloorRun(0, bathRoomLayout.Circuits[0]) },
            Array.Empty<FhRevitFloorTransition>())
        { CollectorId = "C1" };
        var plan = new FhRevitFloorPlan(
            new[] { bathCircuit },
            new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true },
            null);
        var hyd = FloorHeatingHydraulicsEngine.EvaluateFloor(plan, settings, map);
        Assert.Single(hyd);
        Assert.True(hyd[0].TotalPressureDropKpa < 20.0, $"Ожидалось ΔP < 20 кПа для 1 контура санузла, получено {hyd[0].TotalPressureDropKpa} кПа");
    }

    /// <summary>Проверяет, что нулевая расчётная нагрузка OwnLoopsDesignHeatWatts=0 не откатывается к legacy-ветке RequiredHeatWatts.</summary>
    [Fact]
    public void Hydraulics_ZeroOwnLoopsDesignHeat_UsesMinimalFlowNotLegacyRequiredWatts()
    {
        var prj = new FhProjectSettings
        {
            PipeOuterDiameterMm = 16.0,
            PipeWallThicknessMm = 2.2,
            Collectors = new List<FhCollectorSettings>
            {
                new() { CollectorId = "C1", SupplyTempC = 42.0, ReturnTempC = 35.0, LoopValveKv = 1.2 }
            }
        };
        var c = new FhRevitFloorCircuit(
            "R1", 0, 0, 1, 16,
            new[] { new FhRevitFloorRun(0, new FhCircuitLayout(0, "Z0", new FhPathPrimitive[] { new FhLineSegment(new(0, 0), new(40_000, 0), FhBranchRole.LoopSupply) }, new(0, 0), new(0, 50), 40_000, 0, 0)) },
            Array.Empty<FhRevitFloorTransition>())
        { CollectorId = "C1" };
        var plan = new FhRevitFloorPlan(
            new[] { c },
            new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true },
            null);
        var thermal = new Dictionary<string, FhRoomThermalResult>
        {
            ["R1"] = new() { RoomId = "R1", RequiredHeatWatts = 1600, DownwardLossWatts = 150, OwnLoopsDesignHeatWatts = 0.0, ExternalTransitLossPerLoopWatts = 0.0 }
        };

        var hyd = FloorHeatingHydraulicsEngine.EvaluateFloor(plan, prj, thermal);
        Assert.Single(hyd);
        Assert.Equal(50.0, hyd[0].HeatLoadWatts);
        Assert.True(hyd[0].TotalPressureDropKpa < 1.0);
    }

    /// <summary>Проверяет JSON round-trip полей изоляции транзитов и обратную совместимость со старым JSON.</summary>
    [Fact]
    public void ProjectSettings_JsonRoundTrip_PreservesTransitInsulationAndLegacyDefaults()
    {
        var original = new FhProjectSettings
        {
            Pie = FhFloorPieSettings.Default() with
            {
                TransitInsulation = FhTransitInsulation.PeFoam9mm,
                DualLayerTransitInsulAboveMm = 45.0
            }
        };

        var json = FloorHeatingJsonSerializer.SerializeProjectSettings(original);
        var restored = FloorHeatingJsonSerializer.DeserializeProjectSettings(json);

        Assert.Equal(FhTransitInsulation.PeFoam9mm, restored.Pie.TransitInsulation);
        Assert.Equal(45.0, restored.Pie.DualLayerTransitInsulAboveMm);

        // Обратная совместимость: старый JSON без полей TransitInsulation / DualLayerTransitInsulAboveMm / AutoPitch / OccupancyKind.
        var legacy = FloorHeatingJsonSerializer.DeserializeProjectSettings(
            "{\"pie\":{\"screedAbovePipeMm\":50},\"rooms\":{\"R1\":{\"pitchMm\":200,\"heatLossValue\":80}}}");
        Assert.Equal(50.0, legacy.Pie.ScreedAbovePipeMm);
        Assert.Equal(FhTransitInsulation.PeFoam6mm, legacy.Pie.TransitInsulation);
        Assert.Equal(30.0, legacy.Pie.DualLayerTransitInsulAboveMm);
        Assert.False(legacy.Rooms["R1"].AutoPitch);
        Assert.Equal(FhRoomOccupancyKind.Permanent, legacy.Rooms["R1"].OccupancyKind);
        Assert.Equal(200.0, legacy.Rooms["R1"].PitchMm);
    }

    /// <summary>Проверяет автоматическую классификацию помещений по СП 60.13330.2020 и ГОСТ 30494-2011.</summary>
    [Fact]
    public void RoomProfileClassifier_AssignsNormativeDefaultsByName()
    {
        var bath = FhRoomProfileClassifier.BuildDefaultSettings("Санузел (мастер) 7");
        Assert.Equal(FhRoomOccupancyKind.TemporaryWet, bath.OccupancyKind);
        Assert.True(bath.IsHeated);
        Assert.True(bath.AutoPitch);
        Assert.Equal(100.0, bath.HeatLossValue);
        Assert.Equal(24.0, bath.IndoorTempC);
        Assert.Equal(31.0, bath.MaxSurfaceTempC);

        var entry = FhRoomProfileClassifier.BuildDefaultSettings("Тамбур 1");
        Assert.Equal(FhRoomOccupancyKind.TemporaryEntry, entry.OccupancyKind);
        Assert.True(entry.IsHeated);
        Assert.Equal(100.0, entry.HeatLossValue);
        Assert.Equal(18.0, entry.IndoorTempC);
        Assert.Equal(31.0, entry.MaxSurfaceTempC);

        var corr = FhRoomProfileClassifier.BuildDefaultSettings("Коридор 3");
        Assert.Equal(FhRoomOccupancyKind.Temporary, corr.OccupancyKind);
        Assert.True(corr.IsHeated);
        Assert.Equal(60.0, corr.HeatLossValue);
        Assert.Equal(20.0, corr.IndoorTempC);
        Assert.Equal(31.0, corr.MaxSurfaceTempC);

        var living = FhRoomProfileClassifier.BuildDefaultSettings("Спальня (мастер) 8");
        Assert.Equal(FhRoomOccupancyKind.Permanent, living.OccupancyKind);
        Assert.True(living.IsHeated);
        Assert.Equal(80.0, living.HeatLossValue);
        Assert.Equal(20.0, living.IndoorTempC);
        Assert.Equal(29.0, living.MaxSurfaceTempC);

        var boiler = FhRoomProfileClassifier.BuildDefaultSettings("Котельная 9");
        Assert.Equal(FhRoomOccupancyKind.Technical, boiler.OccupancyKind);
        Assert.False(boiler.IsHeated);
        Assert.Equal(0.0, boiler.HeatLossValue);
        Assert.Equal(18.0, boiler.IndoorTempC);
        Assert.Equal(31.0, boiler.MaxSurfaceTempC);

        // Проверка токенного совпадения "wc": "WC1" → влажное, "Showcase" → постоянное (без ложного срабатывания).
        Assert.Equal(FhRoomOccupancyKind.TemporaryWet, FhRoomProfileClassifier.Classify("WC1"));
        Assert.Equal(FhRoomOccupancyKind.Permanent, FhRoomProfileClassifier.Classify("Showcase"));
    }

    /// <summary>Проверяет автоподбор шага 250 → 200 → 150 → 100 мм: экономичный для жилой и частый для санузла/транзитной комнаты.</summary>
    [Fact]
    public void AutoPitch_SelectsEconomicalStepForLivingAndTighterStepForWetAndTransitDeficit()
    {
        var settings = new FhProjectSettings
        {
            Collectors = new List<FhCollectorSettings>
            {
                new() { CollectorId = "C1", SupplyTempC = 42.0, ReturnTempC = 35.0 }
            },
            Rooms = new Dictionary<string, FhRoomDesignSettings>
            {
                ["R_LIV"] = FhRoomProfileClassifier.BuildDefaultSettings("Спальня 1"),
                ["R_WET"] = FhRoomProfileClassifier.BuildDefaultSettings("Санузел 4"),
                ["R_MAN"] = new() { IsHeated = true, AutoPitch = false, PitchMm = 200.0, HeatLossValue = 100.0, IndoorTempC = 24.0 }
            }
        };

        var rooms = new[] { ("R_LIV", 20.0), ("R_WET", 12.0), ("R_MAN", 12.0) };
        var initial = FloorHeatingAutoPitchEngine.SelectInitialPitches(settings, rooms);

        // Жилая комната на плитке при 42/35 °C покрывает 80 Вт/м² шагом 250 мм.
        Assert.Equal(250.0, initial["R_LIV"]);
        // Санузел при t_в=24 °C и 100 Вт/м² требует шаг плотнее 250 мм (100 или 150 мм).
        Assert.True(initial["R_WET"] <= 150.0, $"Ожидался шаг ≤ 150 мм для санузла 24°C / 100 Вт/м², получено {initial["R_WET"]} мм");
        // Комната с выключенным AutoPitch сохраняет ручной шаг 200 мм.
        Assert.Equal(200.0, initial["R_MAN"]);

        // Имитируем дефицит после 1-го прохода в проходной жилой комнате (половина пола занята изолированными транзитами).
        var fakeThermal = new Dictionary<string, FhRoomThermalResult>
        {
            ["R_LIV"] = new()
            {
                RoomId = "R_LIV",
                IsHeated = true,
                AreaM2 = 20.0,
                EffectiveHeatedAreaM2 = 10.5,
                TransitAreaM2 = 9.5,
                RequiredHeatWatts = 1600.0,
                TransitHeatGainUpWatts = 520.0,
                EffectiveSupplyTempC = 42.0,
                CoversHeatLoss = false,
                SelectedPitchMm = 250.0
            }
        };
        var (refined, changed) = FloorHeatingAutoPitchEngine.RefinePitchesAfterLayout(settings, rooms, fakeThermal, initial);
        Assert.True(changed);
        Assert.True(refined["R_LIV"] < 250.0, $"Ожидалось сужение шага < 250 мм после вычета транзитов, получено {refined["R_LIV"]} мм");
    }

    /// <summary>Проверяет контроль предела температуры по оси трубы ≤ 35 °C по СП 60.13330.2020 (п. 14.18).</summary>
    [Fact]
    public void ThermalEngine_PipeAxisAbove35C_SetsExceedsPipeAxisTemp()
    {
        var project = new FhProjectSettings { ThermalMethod = FhThermalMethod.ValtecAnalytical };
        var pie = FhFloorPieSettings.Default() with { ScreedAbovePipeMm = 30.0 };
        var room = new FhRoomDesignSettings
        {
            IndoorTempC = 20.0,
            CoveringPresetId = "ceramic_tile",
            PitchMm = 250.0,
            MaxSurfaceTempC = 31.0,
            HeatLossValue = 100.0
        };

        // Подача 55/45 °C на тонкой стяжке с шагом 250 мм гарантированно пробивает 35 °C по оси трубы.
        var res = FloorHeatingThermalEngine.CalculateRoom("R_HOT", 15.0, room, pie, project, 55.0, 45.0);
        Assert.True(res.FloorMaxTempC > 35.0);
        Assert.True(res.ExceedsPipeAxisTemp);
        Assert.True(res.ExceedsMaxSurfaceTemp);
        Assert.Contains("35.0", res.Note);
    }
}
