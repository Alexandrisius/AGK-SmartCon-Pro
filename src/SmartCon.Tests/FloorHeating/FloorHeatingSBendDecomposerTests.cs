using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Модульные тесты аналитического разложения S-смещений (<see cref="FloorHeatingSBendDecomposer"/>)
/// и его интеграции в <see cref="FloorHeatingRevitPlanBuilder"/> и <see cref="FloorHeatingHydraulicsEngine"/>.
/// </summary>
public sealed class FloorHeatingSBendDecomposerTests
{
    /// <summary>Проверяет вертикальный переход SmoothMinRadius (H=100, L=148.324, R_target=80): чистая труба 20 мм, R≈79 мм, θ≈61.4°.</summary>
    [Fact]
    public void TryDecompose_VerticalTransitionSmooth100mm_ProducesRealisticRadiusAnd20mmBridge()
    {
        var lMm = System.Math.Sqrt(4.0 * 80.0 * 100.0 - 100.0 * 100.0); // 148.32397 мм
        var decomp = FloorHeatingSBendDecomposer.TryDecompose(lMm, 100.0, targetRadiusMm: 80.0, preferredBridgeMm: 20.0);

        Assert.NotNull(decomp);
        Assert.InRange(decomp!.BendRadiusMm, 78.5, 79.5);
        Assert.InRange(decomp.TurnAngleDeg, 61.0, 62.0);
        Assert.InRange(decomp.ClearBridgeLengthMm, 19.9, 20.1);
        Assert.InRange(decomp.ApexBridgeLengthMm - 2.0 * decomp.TangentCutbackMm, 19.9, 20.1);
        Assert.Equal(0.0, decomp.LeadStraightMm, 4);

        // Проверяем точное совпадение угла между апексами Q1 и Q2 с заявленным TurnAngleDeg.
        var dx = decomp.Apex2AxialMm - decomp.Apex1AxialMm;
        var geomAngleDeg = System.Math.Atan2(100.0, dx) * (180.0 / System.Math.PI);
        Assert.InRange(System.Math.Abs(geomAngleDeg - decomp.TurnAngleDeg), 0.0, 0.01);
    }

    /// <summary>Проверяет реальные горизонтальные веерные и компактные S-слоты SmoothMinRadius.</summary>
    [Theory]
    [InlineData(116.19, 50.0, 80.0, 77.0, 80.5, 39.0, 42.0, 20.0)]
    [InlineData(159.69, 150.0, 80.0, 78.5, 80.5, 79.0, 81.0, 20.0)]
    [InlineData(600.0, 50.0, 80.0, 79.9, 80.1, 14.9, 15.1, 160.0)]
    [InlineData(600.0, 300.0, 80.0, 79.9, 80.1, 27.5, 29.0, 590.0)]
    [InlineData(173.21, 100.0, 100.0, 98.5, 100.1, 54.0, 56.0, 20.0)]
    public void TryDecompose_RealSmoothSlots_MaintainsRadiusAngleAndBridgeBounds(
        double axialMm,
        double lateralMm,
        double targetR,
        double minR,
        double maxR,
        double minDeg,
        double maxDeg,
        double minClearBridgeMm)
    {
        var decomp = FloorHeatingSBendDecomposer.TryDecompose(axialMm, lateralMm, targetR, preferredBridgeMm: 20.0);

        Assert.NotNull(decomp);
        Assert.InRange(decomp!.BendRadiusMm, minR, maxR);
        Assert.InRange(decomp.TurnAngleDeg, minDeg, maxDeg);
        Assert.True(decomp.ClearBridgeLengthMm >= minClearBridgeMm - 0.1,
            $"Ожидалась прямая вставка >= {minClearBridgeMm} мм, получено {decomp.ClearBridgeLengthMm:F2} мм.");

        // Проверка замкнутости касательных: |Q2 - Q1| - 2*t == ClearBridgeLengthMm и направление Q1->Q2 == TurnAngleDeg.
        var dx = decomp.Apex2AxialMm - decomp.Apex1AxialMm;
        var geomAngleDeg = System.Math.Atan2(lateralMm, dx) * (180.0 / System.Math.PI);
        Assert.InRange(System.Math.Abs(geomAngleDeg - decomp.TurnAngleDeg), 0.0, 0.02);
        Assert.InRange(System.Math.Abs((decomp.ApexBridgeLengthMm - 2.0 * decomp.TangentCutbackMm) - decomp.ClearBridgeLengthMm), 0.0, 0.05);
    }

    /// <summary>Проверяет зажим малого угла (&lt; 12°) на длинном прогоне через симметричные прямые подходы.</summary>
    [Fact]
    public void TryDecompose_VeryLongRunSmallOffset_ClampsAngleAboveRevitMinimum()
    {
        var decomp = FloorHeatingSBendDecomposer.TryDecompose(2000.0, 25.0, targetRadiusMm: 80.0, preferredBridgeMm: 20.0);

        Assert.NotNull(decomp);
        Assert.True(decomp!.TurnAngleDeg >= FloorHeatingSBendDecomposer.MinElbowAngleDeg);
        Assert.True(decomp.LeadStraightMm > 500.0);
        Assert.Equal(80.0, decomp.BendRadiusMm, 3);
    }

    /// <summary>Проверяет, что PlanBuilder всегда раскладывает горизонтальный S-слот на 3 прямые + 2 отвода без S-уток.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void BuildCircuitPlan_HorizontalSBendSlot_AlwaysDecomposesToDualElbow(int offsetSign)
    {
        var portIn = new FhPoint(500.0, 0.0);
        var portOut = new FhPoint(648.32, offsetSign * 100.0);
        var inStart = new FhPoint(0.0, 0.0);
        var outEnd = new FhPoint(1200.0, offsetSign * 100.0);

        var prims = new FhPathPrimitive[]
        {
            new FhLineSegment(inStart, portIn, FhBranchRole.LoopSupply),
            new FhLineSegment(portIn, portOut, FhBranchRole.LoopSupply),
            new FhLineSegment(portOut, outEnd, FhBranchRole.LoopSupply)
        };
        var slot = new FhSBendSlot(
            SlotIndex: 0, StartPrimitiveIndex: 1, EndPrimitiveIndex: 1,
            PortIn: portIn, PortOut: portOut, InsertPoint: new FhPoint(574.16, offsetSign * 50.0),
            ForwardDir: new FhPoint(1.0, 0.0), RotationRad: 0.0,
            AxialLengthMm: 148.32, LateralOffsetMm: 100.0, NominalOffsetMm: 100, OffsetSign: offsetSign,
            BendRadiusMm: 80.0, ArcSweepDeg: 68.0, AnalyticalLengthMm: 190.0, HasStraightPipes: true);
        var circuit = new FhCircuitLayout(0, "R1", prims, inStart, outEnd, 1400.0, 0.0, 0.0) { SBendSlots = [slot] };

        var dualPlan = FloorHeatingRevitPlanBuilder.BuildCircuitPlan(circuit, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            CreateElbows = true,
            SpecialBendMode = FhSpecialBendMode.UTurnFamily
        });

        Assert.Equal(3, dualPlan.Segments.Count);
        Assert.Equal(2, dualPlan.ElbowHints.Count);
        Assert.All(dualPlan.ElbowHints, h =>
        {
            Assert.InRange(h.TargetRadiusMm, 78.5, 79.5);
            Assert.InRange(h.TurnAngleDeg, 61.0, 62.0);
        });
        // Сопряжение цепочки: конец #0 == начало #1 (Q1), конец #1 == начало #2 (Q2), нет разрывов BreakChainBefore.
        Assert.True(dualPlan.Segments[0].EndMm.DistanceTo(dualPlan.Segments[1].StartMm) < 0.01);
        Assert.True(dualPlan.Segments[1].EndMm.DistanceTo(dualPlan.Segments[2].StartMm) < 0.01);
        Assert.All(dualPlan.Segments, s => Assert.Null(s.BreakChainBefore));
    }

    /// <summary>Проверяет, что BuildFloorTransitionPlan сохраняет явные отметки PortInElevationMm и PortOutElevationMm.</summary>
    [Fact]
    public void BuildFloorTransitionPlan_PreservesExplicitPortElevations()
    {
        var slot = new FhSBendSlot(
            SlotIndex: 0, StartPrimitiveIndex: 0, EndPrimitiveIndex: 0,
            PortIn: new FhPoint(0.0, -100.0), PortOut: new FhPoint(148.32, 0.0),
            InsertPoint: new FhPoint(74.16, -50.0), ForwardDir: new FhPoint(1.0, 0.0),
            RotationRad: 0.0, AxialLengthMm: 148.32, LateralOffsetMm: 100.0, NominalOffsetMm: 100, OffsetSign: 1,
            BendRadiusMm: 80.0, ArcSweepDeg: 68.0, AnalyticalLengthMm: 190.0, HasStraightPipes: true);
        var transition = new FhRevitFloorTransition(0, new FhPoint(1000.0, 2000.0), new FhPoint(0.0, 1.0), slot);

        var plan = FloorHeatingRevitPlanBuilder.BuildFloorTransitionPlan(transition, new FhBuildOptions());

        Assert.True(plan.IsVerticalTransition);
        Assert.Equal(-100.0, plan.PortInElevationMm, 3);
        Assert.Equal(0.0, plan.PortOutElevationMm, 3);
    }

    /// <summary>Проверяет, что legacy JSON без поля schemaVersion автоматически мигрирует на целевой профиль DualElbow (v3).</summary>
    [Fact]
    public void DeserializeProjectSettings_LegacyJsonWithoutSchemaVersion_MigratesToDualElbow()
    {
        const string legacyJson = """{"sBendProfile":"AdskEqualLength90","pipeOuterDiameterMm":16}""";

        var loaded = FloorHeatingJsonSerializer.DeserializeProjectSettings(legacyJson);

        Assert.Equal(FhProjectSettings.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.Equal(FhSBendProfile.DualElbow, loaded.SBendProfile);
    }

    /// <summary>Проверяет, что любой старый JSON с AdskEqualLength90 или SmoothMinRadius (в т.ч. v1/v2) нормализуется на DualElbow.</summary>
    [Theory]
    [InlineData("""{"schemaVersion":1,"sBendProfile":"AdskEqualLength90"}""")]
    [InlineData("""{"schemaVersion":2,"sBendProfile":"AdskEqualLength90","useDualElbowForSBends":false}""")]
    [InlineData("""{"schemaVersion":2,"sBendProfile":"SmoothMinRadius"}""")]
    public void DeserializeProjectSettings_LegacyProfile_AlwaysNormalizesToDualElbow(string json)
    {
        var loaded = FloorHeatingJsonSerializer.DeserializeProjectSettings(json);

        Assert.Equal(FhProjectSettings.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.Equal(FhSBendProfile.DualElbow, loaded.SBendProfile);
    }

    /// <summary>Проверяет, что MeasureCircuitGeometry всегда считает S-слоты и вертикальные переходы как 2 отвода + прямая труба (0 S-уток).</summary>
    [Fact]
    public void MeasureCircuitGeometry_AlwaysCountsZeroSBendsAndAccurateDualElbowLength()
    {
        var hSlot = new FhSBendSlot(
            SlotIndex: 0, StartPrimitiveIndex: 0, EndPrimitiveIndex: 0,
            PortIn: new FhPoint(0.0, 0.0), PortOut: new FhPoint(600.0, 50.0),
            InsertPoint: new FhPoint(300.0, 25.0), ForwardDir: new FhPoint(1.0, 0.0),
            RotationRad: 0.0, AxialLengthMm: 600.0, LateralOffsetMm: 50.0, NominalOffsetMm: 50, OffsetSign: 1,
            BendRadiusMm: 80.0, ArcSweepDeg: 15.0, AnalyticalLengthMm: 603.0, HasStraightPipes: true);
        var vSlot = new FhSBendSlot(
            SlotIndex: 0, StartPrimitiveIndex: 0, EndPrimitiveIndex: 0,
            PortIn: new FhPoint(0.0, -100.0), PortOut: new FhPoint(148.32, 0.0),
            InsertPoint: new FhPoint(74.16, -50.0), ForwardDir: new FhPoint(1.0, 0.0),
            RotationRad: 0.0, AxialLengthMm: 148.32, LateralOffsetMm: 100.0, NominalOffsetMm: 100, OffsetSign: 1,
            BendRadiusMm: 80.0, ArcSweepDeg: 68.0, AnalyticalLengthMm: 190.0, HasStraightPipes: true);

        var runLayout = new FhCircuitLayout(
            0, "R1",
            [new FhLineSegment(new FhPoint(0.0, 0.0), new FhPoint(600.0, 50.0), FhBranchRole.LoopSupply)],
            new FhPoint(0.0, 0.0), new FhPoint(600.0, 50.0), 603.0, 0.0, 0.0)
        { SBendSlots = [hSlot] };
        var circuit = new FhRevitFloorCircuit(
            "R1", 0, 0, 1, 16.0,
            [new FhRevitFloorRun(0.0, runLayout)],
            [new FhRevitFloorTransition(0, new FhPoint(600.0, 50.0), new FhPoint(1.0, 0.0), vSlot)]);

        var dual = FloorHeatingHydraulicsEngine.MeasureCircuitGeometry(circuit, 11.6, 80.0);

        Assert.Equal(0, dual.PlanSBendCount);
        Assert.Equal(0, dual.VertSBendCount);
        Assert.Equal(4, dual.ElbowCount);
        Assert.InRange(dual.StraightM + dual.ElbowsM, 0.78, 0.81); // ~0.604 м + ~0.189 м
    }
}
