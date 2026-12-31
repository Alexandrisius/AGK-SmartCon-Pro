using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Живые контрактные и поведенческие тесты нативного ядра <c>agk_fh_core.dll</c> v3.2 (без Revit):
/// ориентация швов (<c>CORE-02</c>), рантовые зоны с <c>OuterOffsetMm</c> (<c>FM-04</c>),
/// наклонный план 45° (<c>SE(2)</c>) и вывод назад (<c>FM-08</c>),
/// бесплатное превью с <c>Custom</c>-радиусом и советником балансировки (<c>CORE-06</c>),
/// а также инкрементальный кэш этажа <see cref="NativeFloorPreviewSession"/> (<c>FM-07</c>).
/// </summary>
public sealed class FloorHeatingV32NativeCoreTests
{
    private readonly FloorHeatingCoreAdapter _adapter = new();

    /// <summary>Создаёт прямоугольный CCW-контур заданного размера в миллиметрах.</summary>
    private static FhContour Rect(double x0, double y0, double w, double h) =>
        new([new FhPoint(x0, y0), new FhPoint(x0 + w, y0), new FhPoint(x0 + w, y0 + h), new FhPoint(x0, y0 + h)]);

    /// <summary>Поворачивает 2D-точку вокруг начала координат по предварительно вычисленным косинусу и синусу угла.</summary>
    private static FhPoint Rotate(FhPoint p, double cos, double sin) =>
        new(p.X * cos - p.Y * sin, p.X * sin + p.Y * cos);

    /// <summary>Проверяет CORE-02: переключение ориентации деформационных швов Auto / Horizontal / Vertical на многоконтурной комнате.</summary>
    [Fact]
    public void Core02_SplitOrientation_AutoHorizontalVertical_SucceedsAndHonorsOrientation()
    {
        if (!NativeFloorHeatingBridge.IsAvailable)
            return;

        FhRoomLayoutResult Run(FhZoneSplitOrientation orientation)
        {
            var req = new FhRoomLayoutRequest(
                "split_room",
                Rect(0, 0, 8000, 6000),
                [],
                new FhEntryPortal(new FhPoint(4000, 0), PreferredEdgeId: 0),
                new FhLayoutParams
                {
                    PitchMm = 150.0,
                    BendMode = FhBendMode.Manual5d,
                    MaxLoopLengthMm = 100_000.0,
                    SBendProfile = FhSBendProfile.DualElbow,
                    SplitOrientation = orientation
                });
            return _adapter.GenerateRoom(req);
        }

        var autoRes = Run(FhZoneSplitOrientation.Auto);
        var horizRes = Run(FhZoneSplitOrientation.Horizontal);
        var vertRes = Run(FhZoneSplitOrientation.Vertical);

        Assert.True(autoRes.Success);
        Assert.True(horizRes.Success);
        Assert.True(vertRes.Success);
        Assert.True(autoRes.Circuits.Count >= 2, "Ожидалось ≥ 2 контура для комнаты 8×6 м с шагом 150 мм.");
        Assert.True(horizRes.Circuits.Count >= 2);
        Assert.True(vertRes.Circuits.Count >= 2);

        // Проверяем, что ядро либо реально применило указанную ориентацию швов, либо честно выдало SPLIT_ORIENTATION_FALLBACK.
        var horizHasFallback = horizRes.Diagnostics.Any(d => d.Code == "SPLIT_ORIENTATION_FALLBACK");
        var vertHasFallback = vertRes.Diagnostics.Any(d => d.Code == "SPLIT_ORIENTATION_FALLBACK");
        if (!horizHasFallback && horizRes.ExpansionJointLines.Count > 0)
        {
            var anyHoriz = horizRes.ExpansionJointLines.Any(line =>
                line.Points.Count >= 2 &&
                System.Math.Abs(line.Points[line.Points.Count - 1].X - line.Points[0].X) >=
                System.Math.Abs(line.Points[line.Points.Count - 1].Y - line.Points[0].Y));
            Assert.True(anyHoriz, "Ожидался горизонтальный деформационный шов при SplitOrientation=Horizontal.");
        }
        if (!vertHasFallback && vertRes.ExpansionJointLines.Count > 0)
        {
            var anyVert = vertRes.ExpansionJointLines.Any(line =>
                line.Points.Count >= 2 &&
                System.Math.Abs(line.Points[line.Points.Count - 1].Y - line.Points[0].Y) >=
                System.Math.Abs(line.Points[line.Points.Count - 1].X - line.Points[0].X));
            Assert.True(anyVert, "Ожидался вертикальный деформационный шов при SplitOrientation=Vertical.");
        }
    }

    /// <summary>Проверяет FM-04: рантовая зона с индивидуальным отступом от витража (OuterOffsetMm = 350 мм) и раздельный EN 1264-3.</summary>
    [Fact]
    public void Fm04_PerimeterZoneWithOuterOffset_ReturnsGeometryAndSplitsThermalCalculation()
    {
        if (!NativeFloorHeatingBridge.IsAvailable)
            return;

        var living = new FhFloorRoom(
            "R_Vitrazh",
            Rect(0, 0, 5000, 4000),
            [],
            new FhLayoutParams
            {
                PitchMm = 200.0,
                BendMode = FhBendMode.Manual5d,
                MaxLoopLengthMm = 120_000.0,
                SBendProfile = FhSBendProfile.DualElbow,
                PerimeterZoneMode = FhPerimeterZoneMode.AnisotropicSpiral,
                PerimeterSupplyFirst = true
            },
            IsHeated: true,
            BoundaryEdges:
            [
                new FhEdgeMeta(0),
                new FhEdgeMeta(1),
                new FhEdgeMeta(2, IsExteriorWall: true, ThermalZoneTag: "perimeter",
                    PerimeterZone: new FhEdgePerimeterZoneSpec(WidthMm: 1000.0, PitchMm: 100.0, OuterOffsetMm: 350.0)),
                new FhEdgeMeta(3)
            ])
        { CollectorId = "C1" };

        var hall = new FhFloorRoom(
            "R_Hall",
            Rect(5000, 0, 2000, 4000),
            [],
            new FhLayoutParams { PitchMm = 200.0, BendMode = FhBendMode.Manual5d, SBendProfile = FhSBendProfile.DualElbow },
            IsHeated: false);

        var col = new FhFloorCollector("R_Hall", new FhPoint(7000, 2000), 600, 50, ForwardDir: new FhPoint(-1, 0))
        { CollectorId = "C1", MaxCircuits = 6 };
        var door = new FhDoorPortal("D1", "R_Hall", "R_Vitrazh", new FhPoint(5000, 2000), new FhPoint(0, 1), -450, 450);
        var graph = new FhFloorGraph(col, [living, hall], [door], FhFloorRoutingMode.DualLayerSubSlab, new FhPoint(0, 0), 100.0)
        { Collectors = [col], SBendProfile = FhSBendProfile.DualElbow };

        var output = _adapter.RouteFloor(graph, prepareRevitPlan: false);
        Assert.True(output.Layout.Success, string.Join("; ", output.Layout.Diagnostics.Select(d => d.Code + ":" + d.Message)));

        var livingLayout = output.Layout.Rooms.Single(r => r.RoomId == "R_Vitrazh");
        Assert.NotNull(livingLayout.PerimeterZones);
        Assert.NotEmpty(livingLayout.PerimeterZones!);

        var settings = new FhProjectSettings
        {
            Collectors = [new FhCollectorSettings { CollectorId = "C1", RoomId = "R_Hall", SupplyTempC = 42, ReturnTempC = 35 }],
            Rooms = new Dictionary<string, FhRoomDesignSettings>
            {
                ["R_Vitrazh"] = new()
                {
                    IsHeated = true,
                    PitchMm = 200.0,
                    EdgePerimeterZones = [new FhEdgePerimeterZoneSetting(2, 1000.0, 100.0, OuterOffsetMm: 350.0)]
                },
                ["R_Hall"] = new() { IsHeated = false }
            }
        };
        var (_, thermalMap) = FloorHeatingTransitThermalEngine.EvaluateFloor(
            settings,
            [("R_Vitrazh", 20.0), ("R_Hall", 8.0)],
            output.Layout,
            new Dictionary<string, double> { ["R_Vitrazh"] = 200.0, ["R_Hall"] = 200.0 });

        var tr = thermalMap["R_Vitrazh"];
        Assert.True(tr.PerimeterZoneAreaM2 is > 1.0);
        Assert.True(tr.CoreZoneAreaM2 is > 5.0);
        Assert.True(tr.PerimeterZoneUpwardWPerM2 > tr.ActualUpwardWPerM2);
    }

    /// <summary>Проверяет FM-08: наклонный план под 45° (SE(2)) с наклонной дверью и коллектором, а также флаг AllowRearWallExit.</summary>
    [Fact]
    public void Fm08_Angled45DegFloorAndAllowRearWallExit_RouteSuccessfully()
    {
        if (!NativeFloorHeatingBridge.IsAvailable)
            return;

        // 1. Повёрнутый на 45° двухкомнатный этаж (SE(2)).
        var angle = System.Math.PI / 4.0;
        var c = System.Math.Cos(angle);
        var s = System.Math.Sin(angle);
        FhContour RotRect(double x0, double y0, double w, double h) =>
            new([
                Rotate(new FhPoint(x0, y0), c, s),
                Rotate(new FhPoint(x0 + w, y0), c, s),
                Rotate(new FhPoint(x0 + w, y0 + h), c, s),
                Rotate(new FhPoint(x0, y0 + h), c, s)
            ]);

        var roomRot = new FhFloorRoom(
            "R_Rot1",
            RotRect(0, 0, 4000, 3500),
            [],
            new FhLayoutParams { PitchMm = 200.0, BendMode = FhBendMode.Manual5d, SBendProfile = FhSBendProfile.DualElbow },
            IsHeated: true);
        var hallRot = new FhFloorRoom(
            "R_RotHall",
            RotRect(4000, 0, 2000, 3500),
            [],
            new FhLayoutParams { PitchMm = 200.0, BendMode = FhBendMode.Manual5d, SBendProfile = FhSBendProfile.DualElbow },
            IsHeated: false);

        var colRot = new FhFloorCollector(
            "R_RotHall",
            Rotate(new FhPoint(6000, 1750), c, s),
            SpanMm: 700.0,
            PortPitchMm: 50.0,
            ForwardDir: Rotate(new FhPoint(-1, 0), c, s))
        { CollectorId = "C1", MaxCircuits = 6 };
        var doorRot = new FhDoorPortal(
            "D_Rot",
            "R_RotHall",
            "R_Rot1",
            Rotate(new FhPoint(4000, 1750), c, s),
            Rotate(new FhPoint(0, 1), c, s),
            -450.0,
            450.0);

        var graphRot = new FhFloorGraph(colRot, [roomRot, hallRot], [doorRot], FhFloorRoutingMode.DualLayerSubSlab, new FhPoint(0, 0), 100.0)
        { Collectors = [colRot], SBendProfile = FhSBendProfile.DualElbow };

        var outRot = _adapter.RouteFloor(graphRot, prepareRevitPlan: false);
        Assert.True(outRot.Layout.Success, "SE(2) 45°: " + string.Join("; ", outRot.Layout.Diagnostics.Select(d => d.Code + ":" + d.Message)));
        Assert.Equal(true, outRot.Layout.PreviewIsFullyRigid);

        // 2. Вывод труб назад через перегородку за шкафом (AllowRearWallExit = true).
        var backRoom = new FhFloorRoom(
            "R_Back",
            Rect(0, 0, 3500, 3500),
            [],
            new FhLayoutParams { PitchMm = 200.0, BendMode = FhBendMode.Manual5d, SBendProfile = FhSBendProfile.DualElbow },
            IsHeated: true);
        var frontHall = new FhFloorRoom(
            "R_FrontHall",
            Rect(3650, 0, 2500, 3500),
            [],
            new FhLayoutParams { PitchMm = 200.0, BendMode = FhBendMode.Manual5d, SBendProfile = FhSBendProfile.DualElbow },
            IsHeated: false);
        var rearCol = new FhFloorCollector("R_FrontHall", new FhPoint(3650, 2200), 600, 50, ForwardDir: new FhPoint(1, 0))
        {
            CollectorId = "C1",
            MaxCircuits = 6,
            AllowRearWallExit = true
        };
        var narrowDoor = new FhDoorPortal("D_Back", "R_FrontHall", "R_Back", new FhPoint(3575, 700), new FhPoint(0, 1), -400, 400)
        { WallThicknessMm = 150.0 };
        var rearGraph = new FhFloorGraph(rearCol, [backRoom, frontHall], [narrowDoor], FhFloorRoutingMode.DualLayerSubSlab, new FhPoint(0, 0), 100.0)
        {
            Collectors = [rearCol],
            SBendProfile = FhSBendProfile.DualElbow,
            AllowWallPenetrationFallback = true
        };

        var outRear = _adapter.RouteFloor(rearGraph, prepareRevitPlan: false);
        Assert.True(outRear.Layout.Success, "AllowRearWallExit: " + string.Join("; ", outRear.Layout.Diagnostics.Select(d => d.Code + ":" + d.Message)));
        Assert.NotEmpty(outRear.Layout.Rooms.Single(r => r.RoomId == "R_Back").Circuits);
    }

    /// <summary>Проверяет OP_PREVIEW_FLOOR с Custom-радиусом, разными диаметрами и советником балансировки CORE-06.</summary>
    [Fact]
    public void PreviewFloor_CustomRadiusMixedDiameters_ReturnsSpecSummariesAndBalanceAdvice()
    {
        if (!NativeFloorHeatingBridge.IsAvailable)
            return;

        // Несбалансированный этаж: большая гостиная (Ø20, шаг 150, Custom R=90) + крошечный санузел (Ø16, шаг 200).
        var bigRoom = new FhFloorRoom(
            "R_BigLiving",
            Rect(0, 0, 5500, 4000),
            [],
            new FhLayoutParams
            {
                PitchMm = 150.0,
                PipeOuterDiameterMm = 20.0,
                BendMode = FhBendMode.Custom,
                CustomMinBendRadiusMm = 90.0,
                MaxLoopLengthMm = 120_000.0,
                SBendProfile = FhSBendProfile.DualElbow
            },
            IsHeated: true);
        var tinyBath = new FhFloorRoom(
            "R_TinyBath",
            Rect(5650, 2200, 2000, 1800),
            [],
            new FhLayoutParams
            {
                PitchMm = 200.0,
                PipeOuterDiameterMm = 16.0,
                BendMode = FhBendMode.Manual5d,
                MaxLoopLengthMm = 120_000.0,
                SBendProfile = FhSBendProfile.DualElbow
            },
            IsHeated: true);
        var hall = new FhFloorRoom(
            "R_Hall",
            Rect(5650, 0, 2000, 2050),
            [],
            new FhLayoutParams { PitchMm = 200.0, BendMode = FhBendMode.Manual5d, SBendProfile = FhSBendProfile.DualElbow },
            IsHeated: false);

        var col = new FhFloorCollector("R_Hall", new FhPoint(7650, 1000), 700, 50, ForwardDir: new FhPoint(-1, 0))
        { CollectorId = "C1", MaxCircuits = 8 };
        var d1 = new FhDoorPortal("D1", "R_Hall", "R_BigLiving", new FhPoint(5575, 1000), new FhPoint(0, 1), -450, 450) { WallThicknessMm = 150.0 };
        var d2 = new FhDoorPortal("D2", "R_Hall", "R_TinyBath", new FhPoint(6650, 2125), new FhPoint(1, 0), -400, 400) { WallThicknessMm = 150.0 };

        var graph = new FhFloorGraph(col, [bigRoom, tinyBath, hall], [d1, d2], FhFloorRoutingMode.DualLayerSubSlab, new FhPoint(0, 0), 100.0)
        { Collectors = [col], SBendProfile = FhSBendProfile.DualElbow };

        var output = _adapter.RouteFloor(graph, prepareRevitPlan: false);
        Assert.True(output.Layout.Success, string.Join("; ", output.Layout.Diagnostics.Select(d => d.Code + ":" + d.Message)));
        Assert.Equal(true, output.Layout.PreviewIsFullyRigid);
        Assert.NotNull(output.Layout.CircuitSpecSummaries);
        Assert.True(output.Layout.CircuitSpecSummaries!.Count >= 2);
        Assert.All(output.Layout.CircuitSpecSummaries, s =>
        {
            Assert.True(s.StraightLengthMm > 1000.0);
            Assert.True(s.ElbowCount > 0);
        });

        // Советник балансировки CORE-06 обязан присутствовать в ответе OP_PREVIEW_FLOOR.
        Assert.NotNull(output.Layout.BalanceAdvice);
        var colBal = Assert.Single(output.Layout.BalanceAdvice!.Collectors);
        Assert.Equal("C1", colBal.CollectorId);
        Assert.True(colBal.MaxLengthM > colBal.MinLengthM);
        Assert.True(colBal.SpreadPct > 10.0);
        Assert.NotEmpty(output.Layout.BalanceAdvice.Suggestions);
        Assert.All(output.Layout.BalanceAdvice.Suggestions, s => Assert.False(string.IsNullOrWhiteSpace(s.Reason)));
    }

    /// <summary>Проверяет FM-07: жизненный цикл IFloorPreviewSession, кэш-хиты L0/частичные, Clear, защиту от sessionId=0 и потокобезопасность.</summary>
    [Fact]
    public async Task Fm07_PreviewSession_CacheHitsPartialInvalidationClearAndConcurrency()
    {
        if (!NativeFloorHeatingBridge.IsAvailable)
            return;

        FhFloorGraph BuildTwoRoomGraph(double room2PitchMm)
        {
            var r1 = new FhFloorRoom("R1", Rect(0, 0, 3500, 3500), [],
                new FhLayoutParams { PitchMm = 200.0, BendMode = FhBendMode.Manual5d, SBendProfile = FhSBendProfile.DualElbow }, true);
            var r2 = new FhFloorRoom("R2", Rect(5650, 0, 3500, 3500), [],
                new FhLayoutParams { PitchMm = room2PitchMm, BendMode = FhBendMode.Manual5d, SBendProfile = FhSBendProfile.DualElbow }, true);
            var hall = new FhFloorRoom("R_Hall", Rect(3650, 0, 1850, 3500), [],
                new FhLayoutParams { PitchMm = 200.0, BendMode = FhBendMode.Manual5d, SBendProfile = FhSBendProfile.DualElbow }, false);
            var col = new FhFloorCollector("R_Hall", new FhPoint(4575, 0), 700, 50, ForwardDir: new FhPoint(0, 1))
            { CollectorId = "C1", MaxCircuits = 6 };
            var d1 = new FhDoorPortal("D1", "R_Hall", "R1", new FhPoint(3575, 1750), new FhPoint(0, 1), -450, 450) { WallThicknessMm = 150.0 };
            var d2 = new FhDoorPortal("D2", "R_Hall", "R2", new FhPoint(5575, 1750), new FhPoint(0, 1), -450, 450) { WallThicknessMm = 150.0 };
            return new FhFloorGraph(col, [r1, r2, hall], [d1, d2], FhFloorRoutingMode.DualLayerSubSlab, new FhPoint(0, 0), 100.0)
            { Collectors = [col], SBendProfile = FhSBendProfile.DualElbow };
        }

        using var session = _adapter.CreatePreviewSession();
        Assert.True(session.IsActive);
        Assert.True(session.SessionId is > 0);

        // Защита от случайного сброса всех сессий: TryCloseFloorSession(0) возвращает false и не трогает нашу сессию.
        Assert.False(NativeFloorHeatingBridge.TryCloseFloorSession(0, out _));

        var g1 = BuildTwoRoomGraph(200.0);

        // 1. Холодный прогон — L0 miss.
        var first = _adapter.RouteFloor(g1, session, prepareRevitPlan: false);
        Assert.True(first.Layout.Success);
        Assert.NotNull(first.Layout.CacheStats);
        Assert.Equal(0UL, first.Layout.CacheStats!.L0Hits);
        Assert.True(first.Layout.CacheStats.L0Misses >= 1UL);

        // 2. Повторный идентичный прогон — L0 hit и идентичные длины контуров.
        var second = _adapter.RouteFloor(g1, session, prepareRevitPlan: false);
        Assert.True(second.Layout.Success);
        Assert.NotNull(second.Layout.CacheStats);
        Assert.True(second.Layout.CacheStats!.L0Hits >= 1UL, "Ожидалось L0-попадание кэша при повторном идентичном графе.");
        var len1 = first.Layout.Rooms.SelectMany(r => r.Circuits).Select(c => c.ActiveLengthMm).ToList();
        var len2 = second.Layout.Rooms.SelectMany(r => r.Circuits).Select(c => c.ActiveLengthMm).ToList();
        Assert.Equal(len1, len2);

        // 3. Изменение шага только в R2 — кэш переиспользует незатронутые узлы (L3/L5 hits или рост TotalHits).
        var g2 = BuildTwoRoomGraph(150.0);
        var third = _adapter.RouteFloor(g2, session, prepareRevitPlan: false);
        Assert.True(third.Layout.Success);
        Assert.NotNull(third.Layout.CacheStats);
        Assert.True(third.Layout.CacheStats!.TotalHits >= second.Layout.CacheStats.TotalHits);

        // 4. Явный сброс кэша сбрасывает счётчики и очищает DAG.
        session.Clear();
        var afterClear = _adapter.RouteFloor(g1, session, prepareRevitPlan: false);
        Assert.True(afterClear.Layout.Success);
        Assert.NotNull(afterClear.Layout.CacheStats);
        Assert.Equal(0UL, afterClear.Layout.CacheStats!.L0Hits);

        // 5. Конкурентный стресс: параллельные RouteFloor + Clear + Dispose не бросают исключений.
        var t1 = Task.Run(() => _adapter.RouteFloor(g1, session, prepareRevitPlan: false));
        var t2 = Task.Run(() => session.Clear());
        var t3 = Task.Run(() => _adapter.RouteFloor(g2, session, prepareRevitPlan: false));
        await Task.WhenAll(t1, t2, t3);

        session.Dispose();
        Assert.False(session.IsActive);
        Assert.Null(session.SessionId);

        // Повторный вызов с уже закрытой сессией безопасно откатывается на stateless-режим.
        var fallback = _adapter.RouteFloor(g1, session, prepareRevitPlan: false);
        Assert.True(fallback.Layout.Success);
    }
}
