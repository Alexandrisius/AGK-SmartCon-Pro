using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Модульные тесты справочника теплоносителей (<see cref="FloorHeatingFluidCatalog"/>),
/// точной аналитической экспоненты остывания в транзитах (<see cref="FloorHeatingTransitThermalEngine"/>),
/// влияния гликолей на гидравлику (<see cref="FloorHeatingHydraulicsEngine"/>) и вычета пользовательских зон без ТП.
/// </summary>
public sealed class FloorHeatingFluidAndExclusionTests
{
    /// <summary>Проверяет табличные свойства гликолей (ASHRAE / Melinder): рост вязкости и падение c_p относительно воды.</summary>
    [Fact]
    public void FluidCatalog_GlycolsAt40C_HaveLowerCpAndHigherViscosityThanWater()
    {
        var water = FloorHeatingFluidCatalog.GetProperties(FhHeatCarrierType.Water, 40.0);
        var pg30 = FloorHeatingFluidCatalog.GetProperties(FhHeatCarrierType.PropyleneGlycol30, 40.0);
        var pg40 = FloorHeatingFluidCatalog.GetProperties(FhHeatCarrierType.PropyleneGlycol40, 40.0);
        var pg50 = FloorHeatingFluidCatalog.GetProperties(FhHeatCarrierType.PropyleneGlycol50, 40.0);
        var eg40 = FloorHeatingFluidCatalog.GetProperties(FhHeatCarrierType.EthyleneGlycol40, 40.0);

        Assert.InRange(water.SpecificHeatJPerKgK, 4170.0, 4195.0);
        Assert.True(pg30.SpecificHeatJPerKgK < water.SpecificHeatJPerKgK);
        Assert.True(pg40.SpecificHeatJPerKgK < pg30.SpecificHeatJPerKgK);
        Assert.True(pg50.SpecificHeatJPerKgK < pg40.SpecificHeatJPerKgK);
        Assert.InRange(pg40.SpecificHeatJPerKgK, 3750.0, 3790.0);
        Assert.InRange(eg40.SpecificHeatJPerKgK, 3520.0, 3550.0);

        // Вязкость пропиленгликоля 40% при 40 °C в ~3.3 раза выше воды и резко растёт при охлаждении до 0 °C.
        Assert.True(pg40.KinematicViscosityM2S > water.KinematicViscosityM2S * 2.5);
        var pg40Cold = FloorHeatingFluidCatalog.GetProperties(FhHeatCarrierType.PropyleneGlycol40, 0.0);
        Assert.True(pg40Cold.KinematicViscosityM2S > pg40.KinematicViscosityM2S * 4.0);
    }

    /// <summary>Проверяет, что два коллектора (вода и пропиленгликоль 40%) считают гидравлику независимо: гликоль даёт выше расход, ниже Re и в холодном режиме ощутимо выше ΔP.</summary>
    [Fact]
    public void Hydraulics_PropyleneGlycol40Collector_IncreasesFlowAndPressureDropComparedToWater()
    {
        var settings = new FhProjectSettings
        {
            Collectors =
            [
                new FhCollectorSettings { CollectorId = "C1", SupplyTempC = 42.0, ReturnTempC = 35.0, HeatCarrier = FhHeatCarrierType.Water },
                new FhCollectorSettings { CollectorId = "C2", SupplyTempC = 42.0, ReturnTempC = 35.0, HeatCarrier = FhHeatCarrierType.PropyleneGlycol40 },
                new FhCollectorSettings { CollectorId = "C3", SupplyTempC = 20.0, ReturnTempC = 13.0, HeatCarrier = FhHeatCarrierType.Water },
                new FhCollectorSettings { CollectorId = "C4", SupplyTempC = 20.0, ReturnTempC = 13.0, HeatCarrier = FhHeatCarrierType.PropyleneGlycol40 }
            ]
        };

        FhRevitFloorCircuit MakeCircuit(string colId, string roomId)
        {
            var p0 = new FhPoint(0.0, 0.0);
            var p1 = new FhPoint(80_000.0, 0.0);
            var layout = new FhCircuitLayout(0, roomId, [new FhLineSegment(p0, p1, FhBranchRole.LoopSupply)], p0, p1, 80_000.0, 0.0, 0.0);
            return new FhRevitFloorCircuit(roomId, 0, 0, 1, 16.0, [new FhRevitFloorRun(0.0, layout)], Array.Empty<FhRevitFloorTransition>())
            {
                CollectorId = colId
            };
        }

        var rigid = new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true };
        var plan = new FhRevitFloorPlan(
            [MakeCircuit("C1", "R1"), MakeCircuit("C2", "R2"), MakeCircuit("C3", "R3"), MakeCircuit("C4", "R4")],
            rigid,
            null);
        var thermal = new Dictionary<string, FhRoomThermalResult>
        {
            ["R1"] = new FhRoomThermalResult { RoomId = "R1", OwnLoopsDesignHeatWatts = 1200.0 },
            ["R2"] = new FhRoomThermalResult { RoomId = "R2", OwnLoopsDesignHeatWatts = 1200.0 },
            ["R3"] = new FhRoomThermalResult { RoomId = "R3", OwnLoopsDesignHeatWatts = 800.0 },
            ["R4"] = new FhRoomThermalResult { RoomId = "R4", OwnLoopsDesignHeatWatts = 800.0 }
        };

        var res = FloorHeatingHydraulicsEngine.EvaluateFloor(plan, settings, thermal);
        var hWaterWarm = res.Single(x => x.CollectorId == "C1");
        var hGlycolWarm = res.Single(x => x.CollectorId == "C2");
        var hWaterCold = res.Single(x => x.CollectorId == "C3");
        var hGlycolCold = res.Single(x => x.CollectorId == "C4");

        // При 42/35 °C гликоль имеет меньшую c_p ⇒ расход выше; вязкость в ~3.3 раза выше ⇒ Re в ~3 раза ниже.
        Assert.True(hGlycolWarm.FlowRateLpm > hWaterWarm.FlowRateLpm * 1.05, "У гликоля 40% расход должен быть выше из-за меньшей теплоёмкости.");
        Assert.True(hGlycolWarm.Reynolds < hWaterWarm.Reynolds * 0.45, "У гликоля 40% число Рейнольдса должно быть резко ниже из-за вязкости.");
        Assert.True(hGlycolWarm.ValvePressureDropKpa > hWaterWarm.ValvePressureDropKpa * 1.15, "Потери на клапане у гликоля выше из-за большего расхода и плотности.");

        // В холодном уличном режиме (20/13 °C) высокая вязкость гликоля резко поднимает общие потери давления ΔP.
        Assert.True(hGlycolCold.TotalPressureDropKpa > hWaterCold.TotalPressureDropKpa * 1.4, "В холодном режиме ΔP гликоля 40% должно быть значительно выше воды.");
    }

    /// <summary>Проверяет точный энергетический баланс экспоненциального остывания, работу при 0 °C / −20 °C и эффект изоляции.</summary>
    [Fact]
    public void ExponentialCooling_ZeroAndSubZeroRoom_PreservesEnergyBalanceAndReflectsInsulation()
    {
        var baseProj = new FhProjectSettings { RoutingMode = FhFloorRoutingMode.SingleLayerCutout };
        var barePie = FhFloorPieSettings.Default() with { TransitInsulation = FhTransitInsulation.None };
        var insPie = FhFloorPieSettings.Default() with { TransitInsulation = FhTransitInsulation.PeFoam6mm };

        var bareModel = FloorHeatingTransitThermalEngine.BuildTransitPipeModel(barePie, baseProj, 0.01, 0.075);
        var insModel = FloorHeatingTransitThermalEngine.BuildTransitPipeModel(insPie, baseProj, 0.01, 0.075);

        var mDot = 0.025; // ~1.5 л/мин
        var cp = 4180.0;
        var (tOutBare, qUpBare, qDownBare) = FloorHeatingTransitThermalEngine.ComputeExponentialSegmentHeatTransfer(
            bareModel, inTempC: 42.0, lengthM: 12.0, roomTempC: 0.0, belowTempC: 10.0, mDot, cp);
        var (tOutIns, qUpIns, _) = FloorHeatingTransitThermalEngine.ComputeExponentialSegmentHeatTransfer(
            insModel, inTempC: 42.0, lengthM: 12.0, roomTempC: 0.0, belowTempC: 10.0, mDot, cp);

        // Закон сохранения энергии: Q_вверх + Q_вниз == ṁ · c_p · (t_вх − t_вых).
        var expectedDropW = mDot * cp * (42.0 - tOutBare);
        Assert.InRange(System.Math.Abs((qUpBare + qDownBare) - expectedDropW), 0.0, 1e-4);

        // Голая труба через 0 °C остывает ощутимо сильнее, чем в Энергофлексе 6 мм.
        Assert.True((42.0 - tOutBare) > (42.0 - tOutIns) * 1.8);
        Assert.True(qUpBare > qUpIns * 1.8);

        // На длинном участке 500 м при −20 °C экспонента даёт физически корректное остывание (не уходит ниже −20 °C),
        // а на сверхдлинном участке 2000 м асимптотически стремится к −20 °C.
        var (tOut500, _, _) = FloorHeatingTransitThermalEngine.ComputeExponentialSegmentHeatTransfer(
            bareModel, inTempC: 40.0, lengthM: 500.0, roomTempC: -20.0, belowTempC: -20.0, mDot, cp);
        Assert.InRange(tOut500, -20.0, 0.0);

        var (tOutExtreme, _, _) = FloorHeatingTransitThermalEngine.ComputeExponentialSegmentHeatTransfer(
            bareModel, inTempC: 40.0, lengthM: 2000.0, roomTempC: -20.0, belowTempC: -20.0, mDot, cp);
        Assert.InRange(tOutExtreme, -20.001, -19.5);
    }

    /// <summary>Проверяет, что ручные зоны без ТП вычитаются из эффективной греющей площади и корректно проходят JSON round-trip.</summary>
    [Fact]
    public void ManualExclusions_ReduceEffectiveHeatedAreaAndRoundTripInJson()
    {
        var excl = new FhManualExclusionZone
        {
            Id = "ex_kitchen",
            Label = "Кухня",
            XMm = 1000.0,
            YMm = 500.0,
            WidthMm = 3000.0,
            HeightMm = 1000.0 // 3.0 м²
        };
        Assert.Equal(3.0, excl.AreaM2, 4);
        Assert.Equal(4, excl.ToContour().Points.Count);

        var settings = new FhProjectSettings
        {
            Collectors = [new FhCollectorSettings { CollectorId = "C1", HeatCarrier = FhHeatCarrierType.EthyleneGlycol30 }],
            Rooms = new Dictionary<string, FhRoomDesignSettings>
            {
                ["R1"] = new FhRoomDesignSettings
                {
                    IsHeated = true,
                    IndoorTempC = 0.0, // Проверяем round-trip нулевой температуры
                    ManualExclusions = [excl]
                }
            }
        };

        var json = FloorHeatingJsonSerializer.SerializeProjectSettings(settings);
        var restored = FloorHeatingJsonSerializer.DeserializeProjectSettings(json);

        Assert.Equal(FhHeatCarrierType.EthyleneGlycol30, restored.Collectors[0].HeatCarrier);
        Assert.Equal(0.0, restored.Rooms["R1"].IndoorTempC, 4);
        Assert.Single(restored.Rooms["R1"].ManualExclusions);
        Assert.Equal("Кухня", restored.Rooms["R1"].ManualExclusions[0].Label);

        var (list, _) = FloorHeatingTransitThermalEngine.EvaluateFloor(restored, [("R1", 15.0)], layout: null);
        Assert.Single(list);
        Assert.Equal(12.0, list[0].EffectiveHeatedAreaM2, 2); // 15.0 - 3.0 = 12.0 м²
    }
}
