using System.IO;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Юнит-тесты JSON-сериализатора контрактов и чистого планировщика <see cref="FloorHeatingRevitPlanBuilder"/>.
/// Не требуют запущенного Revit и проверяют совместимость с реальным JSON ядра <c>AGK.FloorHeating.Core</c>.
/// </summary>
public sealed class FloorHeatingPlanBuilderTests
{
    private static string LoadFixtureJson(string fileName)
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "SmartCon.IntegrationTests", "FloorHeating", "Fixtures", fileName));
        Assert.True(File.Exists(path), "Фикстура не найдена: " + path);
        return File.ReadAllText(path);
    }

    [Theory]
    [InlineData("pryamoug_3x6_p200_5d.json", 1, 0)]
    [InlineData("vannaya_2x2_5_p150_5d.json", 1, 4)]
    [InlineData("srez_ugla_45_p200_5d.json", 1, 0)]
    [InlineData("zal_2_kolonny_p200_5d.json", 3, 2)]
    public void DeserializeResult_RealCoreFixtures_PreservesCircuitsAndOmegaFlags(
        string fileName,
        int expectedCircuits,
        int expectedOmegaArcs)
    {
        // Act
        var result = FloorHeatingJsonSerializer.DeserializeResult(LoadFixtureJson(fileName));

        // Assert
        Assert.True(result.Success);
        Assert.Equal(expectedCircuits, result.Circuits.Count);
        var actualOmega = result.Circuits
            .SelectMany(c => c.Primitives)
            .OfType<FhCircularArc>()
            .Count(a => a.IsOmegaOrS);
        Assert.Equal(expectedOmegaArcs, actualOmega);
        Assert.True(result.Metrics.TotalPipeLengthM > 10.0);
    }

    [Fact]
    public void BuildPlans_TangentCornerElbow_Converts90DegArcToApexAndElbowHint()
    {
        // Arrange: простая Г-образная трасса с дугой 90° радиусом 80 мм.
        var arc = new FhCircularArc(
            Center: new FhPoint(1000, 80),
            RadiusMm: 80,
            StartAngleRad: -Math.PI * 0.5,
            SweepAngleRad: Math.PI * 0.5,
            Role: FhBranchRole.LoopSupply);
        var circuit = new FhCircuitLayout(
            CircuitIndex: 0,
            ZoneId: "z0",
            Primitives:
            [
                new FhLineSegment(new FhPoint(0, 0), arc.Start, FhBranchRole.LoopSupply),
                arc,
                new FhLineSegment(arc.End, new FhPoint(1080, 1000), FhBranchRole.LoopSupply)
            ],
            SupplyPort: new FhPoint(0, 0),
            ReturnPort: new FhPoint(1080, 1000),
            ActiveLengthMm: 2000,
            InternalTransitLengthMm: 0,
            ExternalTransitLengthMm: 0);
        var layout = new FhRoomLayoutResult { Success = true, Circuits = [circuit] };

        // Act
        var plan = FloorHeatingRevitPlanBuilder.BuildPlans(
            layout,
            new FhBuildOptions { ArcStrategy = FhArcStrategy.TangentCornerElbow })[0];

        // Assert: две прямые трубы сходятся точно в вершине угла (1080, 0), отвод имеет R=80 мм.
        Assert.Equal(2, plan.Segments.Count);
        Assert.Equal(1080.0, plan.Segments[0].EndMm.X, precision: 3);
        Assert.Equal(0.0, plan.Segments[0].EndMm.Y, precision: 3);
        Assert.Equal(1080.0, plan.Segments[1].StartMm.X, precision: 3);
        Assert.Equal(0.0, plan.Segments[1].StartMm.Y, precision: 3);
        Assert.Single(plan.ElbowHints);
        Assert.Equal(80.0, plan.ElbowHints[0].TargetRadiusMm, precision: 3);
        Assert.Equal(90.0, plan.ElbowHints[0].TurnAngleDeg, precision: 2);
        Assert.True(plan.ElbowHints[0].IsFromTangentCorner);
    }

    [Fact]
    public void BuildPlans_VannayaWithOmega_GroupsSpecialBendsAndHonorsModes()
    {
        // Arrange
        var layout = FloorHeatingJsonSerializer.DeserializeResult(LoadFixtureJson("vannaya_2x2_5_p150_5d.json"));

        // Act: 3 режима спецэлементов
        var chordPlan = FloorHeatingRevitPlanBuilder.BuildPlans(
            layout, new FhBuildOptions { SpecialBendMode = FhSpecialBendMode.ChordSegments })[0];
        var flexPlan = FloorHeatingRevitPlanBuilder.BuildPlans(
            layout, new FhBuildOptions { SpecialBendMode = FhSpecialBendMode.FlexPipe })[0];
        var gapPlan = FloorHeatingRevitPlanBuilder.BuildPlans(
            layout, new FhBuildOptions { SpecialBendMode = FhSpecialBendMode.LeaveGapForFamily })[0];

        // Assert: все сегменты строго >= лимита Revit (2.54 мм), омега-группы выделены одинаково.
        Assert.All(chordPlan.Segments, s => Assert.True(s.LengthMm >= FloorHeatingRevitPlanBuilder.RevitMinPipeLengthMm));
        Assert.All(flexPlan.Segments, s => Assert.True(s.LengthMm >= FloorHeatingRevitPlanBuilder.RevitMinPipeLengthMm));
        Assert.NotEmpty(flexPlan.SpecialBends);
        Assert.Equal(flexPlan.SpecialBends.Count, gapPlan.SpecialBends.Count);
        Assert.True(chordPlan.Segments.Count > flexPlan.Segments.Count);
        Assert.Contains(flexPlan.Segments, s => s.BreakChainBefore.HasValue);
    }

    [Fact]
    public void BuildPlans_ShortSegmentBelowRevitLimit_IsSkippedWithDiagnosticIssue()
    {
        // Arrange: короткий отрезок 1.2 мм (< 2.54 мм) должен быть отброшен с диагностикой.
        var circuit = new FhCircuitLayout(
            CircuitIndex: 0,
            ZoneId: "z0",
            Primitives:
            [
                new FhLineSegment(new FhPoint(0, 0), new FhPoint(500, 0), FhBranchRole.LoopSupply),
                new FhLineSegment(new FhPoint(500, 0), new FhPoint(500, 1.2), FhBranchRole.LoopSupply),
                new FhLineSegment(new FhPoint(500, 1.2), new FhPoint(500, 600), FhBranchRole.LoopSupply)
            ],
            SupplyPort: new FhPoint(0, 0),
            ReturnPort: new FhPoint(500, 600),
            ActiveLengthMm: 1101.2,
            InternalTransitLengthMm: 0,
            ExternalTransitLengthMm: 0);
        var layout = new FhRoomLayoutResult { Success = true, Circuits = [circuit] };

        // Act
        var plan = FloorHeatingRevitPlanBuilder.BuildPlans(layout, new FhBuildOptions())[0];

        // Assert
        Assert.Equal(2, plan.Segments.Count);
        Assert.Contains(plan.Issues, i => i.Kind == FhBuildIssueKind.SegmentTooShort);
    }

    [Fact]
    public void BuildPlans_OriginOffset_ShiftsSpecialBendArcsAndMatchesStartEnd()
    {
        // Arrange: проверяем, что смещение OriginOffset применяется к дугам внутри SpecialBends.Arcs (регрессия FlexPipe).
        var layout = FloorHeatingJsonSerializer.DeserializeResult(LoadFixtureJson("vannaya_2x2_5_p150_5d.json"));
        var basePlan = FloorHeatingRevitPlanBuilder.BuildPlans(
            layout, new FhBuildOptions { SpecialBendMode = FhSpecialBendMode.FlexPipe })[0];
        var shiftedPlan = FloorHeatingRevitPlanBuilder.BuildPlans(
            layout,
            new FhBuildOptions
            {
                SpecialBendMode = FhSpecialBendMode.FlexPipe,
                OriginOffsetXMm = 4000.0,
                OriginOffsetYMm = -250.0
            })[0];

        // Assert
        Assert.Equal(basePlan.SpecialBends.Count, shiftedPlan.SpecialBends.Count);
        for (var i = 0; i < basePlan.SpecialBends.Count; i++)
        {
            var a = basePlan.SpecialBends[i];
            var b = shiftedPlan.SpecialBends[i];
            Assert.Equal(a.Arcs[0].Center.X + 4000.0, b.Arcs[0].Center.X, precision: 3);
            Assert.Equal(a.Arcs[0].Center.Y - 250.0, b.Arcs[0].Center.Y, precision: 3);
            Assert.Equal(b.StartMm.X, b.Arcs[0].Start.X, precision: 3);
            Assert.Equal(b.StartMm.Y, b.Arcs[0].Start.Y, precision: 3);
            Assert.Equal(b.EndMm.X, b.Arcs[b.Arcs.Count - 1].End.X, precision: 3);
            Assert.Equal(b.EndMm.Y, b.Arcs[b.Arcs.Count - 1].End.Y, precision: 3);
        }
    }

    [Fact]
    public void BuildPlans_Consecutive90DegArcs_ProducesValidElbowHintsAndTail()
    {
        // Arrange: две подряд 90°-дуги без прямой вставки между ними.
        var arc1 = new FhCircularArc(new FhPoint(100, 80), 80, -Math.PI * 0.5, Math.PI * 0.5, FhBranchRole.LoopSupply);
        var arc2 = new FhCircularArc(new FhPoint(100, 80), 80, 0.0, Math.PI * 0.5, FhBranchRole.LoopSupply);
        var circuit = new FhCircuitLayout(
            CircuitIndex: 0,
            ZoneId: "z0",
            Primitives: [new FhLineSegment(new FhPoint(0, 0), arc1.Start, FhBranchRole.LoopSupply), arc1, arc2],
            SupplyPort: new FhPoint(0, 0),
            ReturnPort: arc2.End,
            ActiveLengthMm: 350,
            InternalTransitLengthMm: 0,
            ExternalTransitLengthMm: 0);
        var layout = new FhRoomLayoutResult { Success = true, Circuits = [circuit] };

        // Act
        var plan = FloorHeatingRevitPlanBuilder.BuildPlans(
            layout, new FhBuildOptions { ArcStrategy = FhArcStrategy.TangentCornerElbow })[0];

        // Assert: 3 прямые трубы (вход, вертикальная перемычка между апексами, хвост) и 2 подсказки отводов с валидными индексами.
        Assert.Equal(3, plan.Segments.Count);
        Assert.Equal(2, plan.ElbowHints.Count);
        Assert.All(plan.ElbowHints, h =>
        {
            Assert.InRange(h.FirstSegmentIndex, 0, plan.Segments.Count - 1);
            Assert.InRange(h.SecondSegmentIndex, 0, plan.Segments.Count - 1);
            Assert.NotEqual(h.FirstSegmentIndex, h.SecondSegmentIndex);
        });
    }

    [Fact]
    public void BuildPlans_ShortSegmentAfterSpecialBend_PreservesBreakGroupAndSkipsCrossGapElbowHint()
    {
        // Arrange: после спецэлемента идёт сверхкороткий отрезок 1.0 мм, затем нормальный участок 500 мм.
        var omega = new FhCircularArc(new FhPoint(500, 80), 80, -Math.PI * 0.5, Math.PI, FhBranchRole.CenterTurn, IsOmegaOrS: true);
        var circuit = new FhCircuitLayout(
            CircuitIndex: 0,
            ZoneId: "z0",
            Primitives:
            [
                new FhLineSegment(new FhPoint(0, 0), omega.Start, FhBranchRole.LoopSupply),
                omega,
                new FhLineSegment(omega.End, new FhPoint(501.0, 160), FhBranchRole.LoopReturn),
                new FhLineSegment(new FhPoint(501.0, 160), new FhPoint(0, 160), FhBranchRole.LoopReturn)
            ],
            SupplyPort: new FhPoint(0, 0),
            ReturnPort: new FhPoint(0, 160),
            ActiveLengthMm: 1200,
            InternalTransitLengthMm: 0,
            ExternalTransitLengthMm: 0);
        var layout = new FhRoomLayoutResult { Success = true, Circuits = [circuit] };

        // Act
        var plan = FloorHeatingRevitPlanBuilder.BuildPlans(
            layout, new FhBuildOptions { SpecialBendMode = FhSpecialBendMode.FlexPipe })[0];

        // Assert: разрыв цепочки не потерялся и перешёл на следующий валидный сегмент (диапазон fallback-групп 20_000+).
        Assert.Equal(2, plan.Segments.Count);
        Assert.Equal(20_000, plan.Segments[1].BreakChainBefore);
        Assert.Empty(plan.ElbowHints);
    }

    [Fact]
    public void BuildPlans_TinyNormalArcAfterSpecialBend_DoesNotCreateCrossGapElbowHint()
    {
        // Arrange: сразу после спецэлемента стоит малая обычная 90°-дуга (R=2 мм < MinPipeSegmentLengthMm=3 мм),
        // поэтому входной участок до её апекса отбрасывается (addedIdx == null -> firstSegIdx = -1) и BreakGroup сохраняется.
        var omega = new FhCircularArc(new FhPoint(500, 80), 80, -Math.PI * 0.5, Math.PI, FhBranchRole.CenterTurn, IsOmegaOrS: true);
        var tinyArc = new FhCircularArc(new FhPoint(500, 162), 2.0, -Math.PI * 0.5, Math.PI * 0.5, FhBranchRole.LoopReturn);
        var circuit = new FhCircuitLayout(
            CircuitIndex: 0,
            ZoneId: "z0",
            Primitives:
            [
                new FhLineSegment(new FhPoint(0, 0), omega.Start, FhBranchRole.LoopSupply),
                omega,
                tinyArc,
                new FhLineSegment(tinyArc.End, new FhPoint(502.0, 600.0), FhBranchRole.LoopReturn)
            ],
            SupplyPort: new FhPoint(0, 0),
            ReturnPort: new FhPoint(502.0, 600.0),
            ActiveLengthMm: 1200,
            InternalTransitLengthMm: 0,
            ExternalTransitLengthMm: 0);
        var layout = new FhRoomLayoutResult { Success = true, Circuits = [circuit] };

        // Act
        var plan = FloorHeatingRevitPlanBuilder.BuildPlans(
            layout, new FhBuildOptions { SpecialBendMode = FhSpecialBendMode.FlexPipe })[0];

        // Assert: разрыв цепочки дожил до следующей прямой, и ложный отвод через спецэлемент не создан.
        Assert.Equal(2, plan.Segments.Count);
        Assert.Equal(20_000, plan.Segments[1].BreakChainBefore);
        Assert.Empty(plan.ElbowHints);
    }
}
