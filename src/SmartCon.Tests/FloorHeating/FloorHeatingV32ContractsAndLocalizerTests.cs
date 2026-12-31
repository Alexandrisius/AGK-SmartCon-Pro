using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Revit.FloorHeating;
using Xunit;

namespace SmartCon.Tests.FloorHeating;

/// <summary>
/// Модульные тесты контрактов <c>agk_fh_core.dll</c> v3.2, валидации входных данных (<c>NaN/Infinity</c>),
/// русской локализации диагностик и советника балансировки (<c>CORE-06</c>),
/// геометрических помощников <see cref="FloorHeatingPlacementHelper"/> и прямого расчёта <see cref="FhVerticalDualElbowProfile"/>.
/// </summary>
public sealed class FloorHeatingV32ContractsAndLocalizerTests
{
    /// <summary>Создаёт прямоугольный CCW-контур заданного размера в миллиметрах.</summary>
    private static FhContour Rect(double x0, double y0, double w, double h) =>
        new([new FhPoint(x0, y0), new FhPoint(x0 + w, y0), new FhPoint(x0 + w, y0 + h), new FhPoint(x0, y0 + h)]);

    /// <summary>Проверяет JSON round-trip всех новых полей проекта v3.2 и автомиграцию старых проектов на профиль DualElbow.</summary>
    [Fact]
    public void ProjectSettings_V32FieldsRoundTrip_AndLegacyMigrationToDualElbow()
    {
        var original = new FhProjectSettings
        {
            MaxAllowedSpreadPct = 5.0,
            WallPenetrationSleeveDiameterMm = 32.0,
            Collectors =
            [
                new FhCollectorSettings
                {
                    CollectorId = "C1",
                    RoomId = "R_Hall",
                    AllowRearWallExit = true
                }
            ],
            Rooms = new Dictionary<string, FhRoomDesignSettings>
            {
                ["R_Living"] = new FhRoomDesignSettings
                {
                    SplitOrientation = FhZoneSplitOrientation.Vertical,
                    EdgeOverrideOffsets = [new FhEdgeOverrideOffsetSetting(2, 380.0)],
                    ManualExclusions =
                    [
                        new FhManualExclusionZone
                        {
                            Id = "ex1",
                            Label = "Кухня",
                            XMm = 100,
                            YMm = 200,
                            WidthMm = 2400,
                            HeightMm = 600,
                            WarmPerimeterBand = new FhWarmPerimeterBandOptions(true, 2, 150.0, 420.0)
                        }
                    ]
                }
            }
        };

        var json = FloorHeatingJsonSerializer.SerializeProjectSettings(original);
        var back = FloorHeatingJsonSerializer.DeserializeProjectSettings(json);

        Assert.Equal(FhSBendProfile.DualElbow, back.SBendProfile);
        Assert.Equal(5.0, back.MaxAllowedSpreadPct);
        Assert.Equal(32.0, back.WallPenetrationSleeveDiameterMm);
        Assert.True(Assert.Single(back.Collectors).AllowRearWallExit);
        var living = back.Rooms["R_Living"];
        Assert.Equal(FhZoneSplitOrientation.Vertical, living.SplitOrientation);
        var ov = Assert.Single(living.EdgeOverrideOffsets);
        Assert.Equal(2, ov.EdgeIndex);
        Assert.Equal(380.0, ov.OffsetMm);
        var wb = Assert.Single(living.ManualExclusions).WarmPerimeterBand;
        Assert.NotNull(wb);
        Assert.True(wb!.Enabled);
        Assert.Equal(2, wb.PipeCount);
        Assert.Equal(150.0, wb.ExclusionOffsetMm);
        Assert.Equal(420.0, wb.CustomBandWidthMm);

        // Обратная совместимость: старый JSON v1 без новых полей и с AdskEqualLength90 мигрирует на DualElbow.
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "sBendProfile": "AdskEqualLength90",
              "pipeOuterDiameterMm": 16,
              "rooms": { "R_Old": { "isHeated": true, "pitchMm": 200 } }
            }
            """;
        var migrated = FloorHeatingJsonSerializer.DeserializeProjectSettings(legacyJson);
        Assert.Equal(FhProjectSettings.CurrentSchemaVersion, migrated.SchemaVersion);
        Assert.Equal(FhSBendProfile.DualElbow, migrated.SBendProfile);
        Assert.Null(migrated.MaxAllowedSpreadPct);
        Assert.Null(migrated.WallPenetrationSleeveDiameterMm);
        Assert.Equal(FhZoneSplitOrientation.Auto, migrated.Rooms["R_Old"].SplitOrientation);
    }

    /// <summary>Проверяет десериализацию новых полей BalanceAdvice (camelCase enum из Rust) и CacheStats в FhFloorLayoutResult.</summary>
    [Fact]
    public void FloorLayoutResult_BalanceAdviceAndCacheStats_DeserializeCamelCaseFromCore()
    {
        const string v32ResultJson = """
            {
              "success": true,
              "rooms": [],
              "transits": [],
              "iterations": 2,
              "diagnostics": [],
              "unservedRoomIds": [],
              "balanceAdvice": {
                "collectors": [
                  { "collectorId": "C1", "circuitCount": 4, "minLengthM": 24.5, "maxLengthM": 78.2, "medianLengthM": 64.0, "spreadPct": 68.7 }
                ],
                "suggestions": [
                  {
                    "kind": "mergeWithAdjacentRoom",
                    "collectorId": "C1",
                    "roomId": "R_Bath",
                    "targetRoomId": "R_Bed",
                    "targetCollectorId": null,
                    "currentLengthM": 24.5,
                    "collectorMedianLengthM": 64.0,
                    "suggestedPitchMm": null,
                    "estimatedNewLengthM": 71.0,
                    "estimatedSpreadReductionPct": 41.2,
                    "reason": ""
                  },
                  {
                    "kind": "reducePitch",
                    "collectorId": "C1",
                    "roomId": "R_Hall",
                    "targetRoomId": null,
                    "targetCollectorId": null,
                    "currentLengthM": 35.0,
                    "collectorMedianLengthM": 64.0,
                    "suggestedPitchMm": 150,
                    "estimatedNewLengthM": 52.0,
                    "estimatedSpreadReductionPct": 22.5,
                    "reason": ""
                  }
                ]
              },
              "cacheStats": {
                "l0Hits": 1, "l0Misses": 2,
                "l1Hits": 0, "l1Misses": 2,
                "l2Hits": 1, "l2Misses": 1,
                "l3Hits": 3, "l3Misses": 1,
                "l5Hits": 2, "l5Misses": 1,
                "totalHits": 7, "totalMisses": 7
              }
            }
            """;

        var parsed = FloorHeatingJsonSerializer.DeserializeFloorResult(v32ResultJson);
        Assert.NotNull(parsed.BalanceAdvice);
        var col = Assert.Single(parsed.BalanceAdvice!.Collectors);
        Assert.Equal("C1", col.CollectorId);
        Assert.Equal(68.7, col.SpreadPct, 1);
        Assert.Equal(2, parsed.BalanceAdvice.Suggestions.Count);
        Assert.Equal(FhFloorBalanceSuggestionKind.MergeWithAdjacentRoom, parsed.BalanceAdvice.Suggestions[0].Kind);
        Assert.Equal(FhFloorBalanceSuggestionKind.ReducePitch, parsed.BalanceAdvice.Suggestions[1].Kind);
        Assert.Equal(150.0, parsed.BalanceAdvice.Suggestions[1].SuggestedPitchMm);

        Assert.NotNull(parsed.CacheStats);
        Assert.Equal(1UL, parsed.CacheStats!.L0Hits);
        Assert.Equal(3UL, parsed.CacheStats.L3Hits);
        Assert.Equal(7UL, parsed.CacheStats.TotalHits);
    }

    /// <summary>Проверяет, что FloorHeatingInputValidator отклоняет NaN, Infinity и null во всех ветках DTO.</summary>
    [Fact]
    public void InputValidator_RejectsNaNInfinityAndNulls_AcceptsFiniteInputs()
    {
        var validReq = new FhRoomLayoutRequest(
            "R1",
            Rect(0, 0, 4000, 3000),
            [new FhHole("H1", Rect(500, 500, 600, 600), FhHoleKind.UserExclusion,
                WarmPerimeterBand: new FhWarmPerimeterBandOptions(true, 1, 150.0, 300.0))],
            new FhEntryPortal(new FhPoint(2000, 0)),
            new FhLayoutParams { PitchMm = 150.0, SplitOrientation = FhZoneSplitOrientation.Horizontal },
            BoundaryEdges: [new FhEdgeMeta(0, true, OverrideOffsetMm: 250.0, PerimeterZone: new FhEdgePerimeterZoneSpec(800, 100, OuterOffsetMm: 100))]);

        Assert.True(FloorHeatingInputValidator.TryValidateRoomRequest(validReq, out var okErr));
        Assert.Null(okErr);

        // NaN в вершине границы.
        var badBoundary = validReq with { Boundary = new FhContour([new FhPoint(double.NaN, 0), new FhPoint(1000, 0), new FhPoint(1000, 1000)]) };
        Assert.False(FloorHeatingInputValidator.TryValidateRoomRequest(badBoundary, out var err1));
        Assert.Contains("INVALID_INPUT", err1);

        // Infinity в шаге трубы.
        var badPitch = validReq with { Params = validReq.Params with { PitchMm = double.PositiveInfinity } };
        Assert.False(FloorHeatingInputValidator.TryValidateRoomRequest(badPitch, out var err2));
        Assert.Contains("pitchMm", err2);

        // NaN в рантовом OuterOffsetMm.
        var badPerim = validReq with
        {
            BoundaryEdges = [new FhEdgeMeta(0, true, PerimeterZone: new FhEdgePerimeterZoneSpec(800, 100, OuterOffsetMm: double.NaN))]
        };
        Assert.False(FloorHeatingInputValidator.TryValidateRoomRequest(badPerim, out var err3));
        Assert.Contains("outerOffsetMm", err3);

        // NaN в WarmPerimeterBand.
        var badBand = validReq with
        {
            Holes = [new FhHole("H1", Rect(500, 500, 600, 600), FhHoleKind.UserExclusion,
                WarmPerimeterBand: new FhWarmPerimeterBandOptions(true, 1, double.NegativeInfinity))]
        };
        Assert.False(FloorHeatingInputValidator.TryValidateRoomRequest(badBand, out var err4));
        Assert.Contains("warmPerimeterBand", err4);

        // Граф этажа: валидный vs NaN в двери vs null-элемент в списке комнат.
        var col = new FhFloorCollector("R1", new FhPoint(0, 1000), 600, 50, ForwardDir: new FhPoint(1, 0)) { CollectorId = "C1" };
        var room = new FhFloorRoom("R1", Rect(0, 0, 4000, 3000), [], new FhLayoutParams { PitchMm = 200 }, true);
        var door = new FhDoorPortal("D1", "R1", "R2", new FhPoint(4000, 1000), new FhPoint(0, 1), -400, 400) { WallThicknessMm = 120 };
        var validGraph = new FhFloorGraph(col, [room], [door], FhFloorRoutingMode.DualLayerSubSlab, new FhPoint(0, 0), 100.0) { Collectors = [col] };

        Assert.True(FloorHeatingInputValidator.TryValidateFloorGraph(validGraph, out _));

        var badDoorGraph = validGraph with { Doors = [door with { WallThicknessMm = double.NaN }] };
        Assert.False(FloorHeatingInputValidator.TryValidateFloorGraph(badDoorGraph, out var err5));
        Assert.Contains("wallThicknessMm", err5);

        var nullRoomGraph = validGraph with { Rooms = [room, null!] };
        Assert.False(FloorHeatingInputValidator.TryValidateFloorGraph(nullRoomGraph, out var err6));
        Assert.Contains("rooms[1]", err6);
    }

    /// <summary>Проверяет полную русскую локализацию всех новых кодов диагностик v2.7–v3.2 и stealth-алиасов без сырых кодов.</summary>
    [Theory]
    [InlineData("CORRIDOR_POCKET_HEATED_BY_TRANSITS", "1,75 м²")]
    [InlineData("SPLIT_ORIENTATION_FALLBACK", "ориентация деформационных швов")]
    [InlineData("RING_FLOW_SPLIT", "кольцевом коридоре")]
    [InlineData("F_RING_SPLIT", "кольцевом коридоре")]
    [InlineData("RING_ALT_SPANNING_TREE", "альтернативный кольцевой")]
    [InlineData("F_ALT_TREE", "альтернативный кольцевой")]
    [InlineData("COLLECTOR_REASSIGNED", "перераспределено между коллекторами")]
    [InlineData("SPLIT_BUNDLE_MULTI_PORTAL", "двухпоточной")]
    [InlineData("F_SPLIT_FEED", "двухпоточной")]
    [InlineData("HOMOTOPY_SPAN_TOO_NARROW", "физически не вмещает")]
    [InlineData("H_SPAN", "физически не вмещает")]
    [InlineData("MICRO_HAIRPIN_SANITIZED", "микроусики")]
    [InlineData("CIRCUIT_LENGTH_EXCEEDS_LIMIT", "лимит бухты")]
    [InlineData("COLLECTOR_RECOMMENDED_CIRCUITS_EXCEEDED", "более 12 контуров")]
    [InlineData("COLLECTOR_CAPACITY_EXCEEDED", "физический лимит выходов")]
    [InlineData("PAYLOAD_TOO_LARGE", "32 МБ")]
    [InlineData("LIMIT_EXCEEDED", "защитные лимиты")]
    [InlineData("HOLES_MERGED", "объединены в единый вырез")]
    [InlineData("HOLE_INTERSECTS_WALL", "подрезана по контуру")]
    [InlineData("HOLES_ENCLOSED_ISLAND", "изолированного островка")]
    [InlineData("LENGTH_BALANCE_EXCEEDED", "расходомерами")]
    public void DiagnosticLocalizer_AllV32CodesAndAliases_ReturnRussianText(string code, string expectedFragment)
    {
        var measured = code == "CORRIDOR_POCKET_HEATED_BY_TRANSITS" ? 1.75 : (double?)null;
        var diag = new FhDiagnostic(FhDiagnosticSeverity.Info, code, string.Empty, MeasuredValue: measured);

        var text = FloorHeatingDiagnosticLocalizer.LocalizeDiagnostic(diag);

        Assert.NotEqual(code, text);
        Assert.Contains(expectedFragment, text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Проверяет локализацию FFI-ошибок DoS-лимитов и всех 4 типов рекомендаций советника балансировки CORE-06.</summary>
    [Fact]
    public void DiagnosticLocalizer_DoSErrorsAndAllBalanceSuggestionKinds_FormatReadableRussian()
    {
        Assert.Contains("32 МБ", FloorHeatingDiagnosticLocalizer.LocalizeErrorCode("PAYLOAD_TOO_LARGE"));
        Assert.Contains("512", FloorHeatingDiagnosticLocalizer.LocalizeErrorCode("LIMIT_EXCEEDED"));
        Assert.Contains("NaN", FloorHeatingDiagnosticLocalizer.LocalizeErrorCode("INVALID_INPUT"));

        var advice = new FhFloorBalanceAdvice(
            [new FhCollectorBalanceSummary("C1", 5, 22.0, 88.0, 62.0, 75.0)],
            [
                new FhFloorBalanceSuggestion(FhFloorBalanceSuggestionKind.MergeWithAdjacentRoom, "C1", "R1", "R2", null, 22.0, 62.0, null, 70.5, 35.0, string.Empty),
                new FhFloorBalanceSuggestion(FhFloorBalanceSuggestionKind.ReducePitch, "C1", "R3", null, null, 34.0, 62.0, 150.0, 51.0, 18.4, string.Empty),
                new FhFloorBalanceSuggestion(FhFloorBalanceSuggestionKind.IncreaseCircuitCount, "C1", "R4", null, null, 88.0, 62.0, null, 58.0, 27.1, string.Empty),
                new FhFloorBalanceSuggestion(FhFloorBalanceSuggestionKind.MoveBoundaryRoomToCollector, "C1", "R5", null, "C2", 45.0, 62.0, null, 45.0, 12.0, string.Empty)
            ]);

        var roomNames = new Dictionary<string, string>
        {
            ["R1"] = "Санузел",
            ["R2"] = "Спальня",
            ["R3"] = "Прихожая",
            ["R4"] = "Гостиная",
            ["R5"] = "Кабинет"
        };
        var colNames = new Dictionary<string, string> { ["C1"] = "Шкаф 1", ["C2"] = "Шкаф 2" };

        var localized = FloorHeatingDiagnosticLocalizer.LocalizeBalanceAdvice(advice, roomNames, colNames)!;

        Assert.Contains("Санузел", localized.Suggestions[0].Reason);
        Assert.Contains("Спальня", localized.Suggestions[0].Reason);
        Assert.Contains("150 мм", localized.Suggestions[1].Reason);
        Assert.Contains("Прихожая", localized.Suggestions[1].Reason);
        Assert.Contains("+1 контур", localized.Suggestions[2].Reason);
        Assert.Contains("Гостиная", localized.Suggestions[2].Reason);
        Assert.Contains("Шкаф 1", localized.Suggestions[3].Reason);
        Assert.Contains("Шкаф 2", localized.Suggestions[3].Reason);
    }

    /// <summary>Проверяет привязку коллектора на наклонных стенах SE(2) (45°/30°) и защиту от коллинеарной двери за концом ребра.</summary>
    [Fact]
    public void PlacementHelper_NormalizeCollectorPlacement_HandlesAngledWallsAndDoorBounds()
    {
        // Повёрнутый на 45° квадрат со стороной 4000 мм (CCW).
        var s = System.Math.Sqrt(2.0) * 0.5;
        var side = 4000.0;
        var p0 = new FhPoint(0.0, 0.0);
        var p1 = new FhPoint(side * s, side * s);
        var p2 = new FhPoint(0.0, 2.0 * side * s);
        var p3 = new FhPoint(-side * s, side * s);
        var rotatedRoom = new[] { p0, p1, p2, p3 };

        // Точка коллектора в 20 мм от наклонного ребра p0→p1 в его середине.
        var mid = new FhPoint(0.5 * (p0.X + p1.X) - 20.0 * s, 0.5 * (p0.Y + p1.Y) + 20.0 * s);
        var col = new FhCollectorSettings { CollectorId = "C1", RoomId = "R_Rot", CenterPoint = mid, SpanMm = 800.0 };

        // Коллинеарная дверь далеко за концом ребра (s = 5000 мм > len = 4000 мм) не должна сдвигать коллектор.
        var farDoor = new FhDoorPortal(
            "D_Far", "R_Rot", "R_Other",
            new FhPoint(5000.0 * s, 5000.0 * s),
            new FhPoint(s, s),
            -450.0, 450.0)
        { WallThicknessMm = 120.0 };

        var (center, fwd) = FloorHeatingPlacementHelper.NormalizeCollectorPlacement(col, "R_Rot", rotatedRoom, [farDoor]);

        Assert.NotNull(fwd);
        // Единичная внутренняя нормаль для ребра (s, s) в CCW-полигоне — (-s, s).
        Assert.Equal(-s, fwd!.Value.X, 3);
        Assert.Equal(s, fwd.Value.Y, 3);
        Assert.Equal(0.5 * (p0.X + p1.X), center.X, 1);
        Assert.Equal(0.5 * (p0.Y + p1.Y), center.Y, 1);

        // Дверь прямо в середине того же ребра должна сдвинуть коллектор из проёма.
        var blockingDoor = new FhDoorPortal(
            "D_Mid", "R_Rot", "R_Other",
            new FhPoint(2000.0 * s, 2000.0 * s),
            new FhPoint(s, s),
            -450.0, 450.0)
        { WallThicknessMm = 120.0 };

        var (shifted, _) = FloorHeatingPlacementHelper.NormalizeCollectorPlacement(col, "R_Rot", rotatedRoom, [blockingDoor]);
        var shiftedAlong = shifted.X * s + shifted.Y * s;
        Assert.True(System.Math.Abs(shiftedAlong - 2000.0) >= 840.0, "Коллектор должен выйти из зоны дверного проёма.");

        // Коллектор далеко внутри комнаты (> 50 мм от стен) остаётся на исходных координатах.
        var innerCol = col with { CenterPoint = new FhPoint(0.0, side * s), ForwardDir = new FhPoint(0, -1) };
        var (unchanged, unchangedFwd) = FloorHeatingPlacementHelper.NormalizeCollectorPlacement(innerCol, "R_Rot", rotatedRoom, []);
        Assert.Equal(innerCol.CenterPoint, unchanged);
        Assert.Equal(innerCol.ForwardDir, unchangedFwd);
    }

    /// <summary>Проверяет геометрический fallback определения наружных граней (CCW и CW) для двух смежных комнат.</summary>
    [Fact]
    public void PlacementHelper_DetectGeometricExteriorEdges_ExcludesSharedPartitionForCcwAndCw()
    {
        // Левая комната (CCW): 0..3000 × 0..4000; правая (CW — обратный обход): 3150..6150 × 0..4000 (перегородка 150 мм).
        var leftCcw = new FhPoint[] { new(0, 0), new(3000, 0), new(3000, 4000), new(0, 4000) };
        var rightCw = new FhPoint[] { new(3150, 0), new(3150, 4000), new(6150, 4000), new(6150, 0) };
        var door = new FhDoorPortal("D1", "R_L", "R_R", new FhPoint(3075, 2000), new FhPoint(0, 1), -450, 450) { WallThicknessMm = 150 };

        var map = FloorHeatingPlacementHelper.DetectGeometricExteriorEdges(
            [("R_L", leftCcw), ("R_R", rightCw)],
            [door]);

        // У левой комнаты ребро 1 (x = 3000) — общая перегородка; наружные: 0, 2, 3.
        Assert.Equal(new[] { 0, 2, 3 }, map["R_L"]);
        // У правой комнаты (CW) ребро 0 (x = 3150) — общая перегородка; наружные: 1, 2, 3.
        Assert.Equal(new[] { 1, 2, 3 }, map["R_R"]);
    }

    /// <summary>Проверяет проброс DualElbow3d в BuildFloorTransitionPlan, точный расчёт в MeasureCircuitGeometry и EquivalentHydraulicLengthM.</summary>
    [Fact]
    public void DualElbow3d_FlowsThroughPlanBuilderAndHydraulicsEngine_WithZeroSBends()
    {
        var de = new FhVerticalDualElbowProfile(
            DeltaZMm: 100.0,
            BendRadiusMm: 80.0,
            ElbowAngleDeg: 45.0,
            StraightPipeMm: 75.1,
            HorizontalRunMm: 166.0,
            FirstApexOffsetMm: 33.137,
            SecondApexOffsetMm: 132.863,
            ApexToApex3dMm: 141.421);

        var slot = new FhSBendSlot(
            0, 0, 0,
            new FhPoint(0, -100), new FhPoint(166, 0), new FhPoint(83, -50),
            new FhPoint(1, 0), 0, 166, 100, 100, 1, 80, 45, 193.5, true);
        var transition = new FhRevitFloorTransition(0, new FhPoint(1000, 500), new FhPoint(1, 0), slot, de);

        var instancePlan = FloorHeatingRevitPlanBuilder.BuildFloorTransitionPlan(transition, new FhBuildOptions());
        Assert.NotNull(instancePlan.DualElbow3d);
        Assert.Equal(de, instancePlan.DualElbow3d);

        // Проверяем точный прямой расчёт в MeasureCircuitGeometry без S-уток.
        var circuit = new FhRevitFloorCircuit(
            "R1", 0, 0, 1, 16.0,
            Runs: [],
            Transitions: [transition])
        { CollectorId = "C1" };

        var geom = FloorHeatingHydraulicsEngine.MeasureCircuitGeometry(circuit, innerDiameterMm: 11.6, defaultBendRadiusMm: 80.0);

        var expectedArcMm = 2.0 * (2.0 * System.Math.PI * 80.0 * (45.0 / 360.0));
        var tanRun = 80.0 * System.Math.Tan((45.0 * System.Math.PI / 180.0) * 0.5);
        var pad1 = System.Math.Max(0.0, de.FirstApexOffsetMm - tanRun);
        var pad2 = System.Math.Max(0.0, (de.HorizontalRunMm - de.SecondApexOffsetMm) - tanRun);
        var expectedStraightMm = pad1 + pad2 + de.StraightPipeMm;

        Assert.Equal(expectedStraightMm / 1000.0, geom.StraightM, 4);
        Assert.Equal(expectedArcMm / 1000.0, geom.ElbowsM, 4);
        Assert.Equal(2, geom.ElbowCount);
        Assert.Equal(0, geom.PlanSBendCount);
        Assert.Equal(0, geom.VertSBendCount);
        Assert.True(geom.SumZeta > 0.0);

        // Проверяем проброс EquivalentHydraulicLengthM при EvaluateFloor.
        var plan = new FhRevitFloorPlan([circuit], new FhRevitAssemblyReport(), null);
        var layout = new FhFloorLayoutResult(
            true,
            [
                new FhFloorRoomLayout("R1", null, [],
                [
                    new FhCircuitLayout(0, "Z0", [], new FhPoint(0, 0), new FhPoint(50, 0), 50_000, 1_000, 2_000)
                    {
                        EquivalentHydraulicLengthMm = 58_420.0
                    }
                ], [], [], []) { CollectorId = "C1" }
            ],
            [], 1, null, [], []);
        var settings = new FhProjectSettings { Collectors = [new FhCollectorSettings { CollectorId = "C1", RoomId = "R1" }] };
        var thermal = new Dictionary<string, FhRoomThermalResult> { ["R1"] = new() { RoomId = "R1", AreaM2 = 12.0, RequiredHeatWatts = 960.0 } };

        var hyd = FloorHeatingHydraulicsEngine.EvaluateFloor(plan, settings, thermal, layout);
        Assert.Equal(58.42, Assert.Single(hyd).EquivalentHydraulicLengthM);
    }

    /// <summary>Проверяет точное сохранение флагов наружных стен при упрощении коллинеарных рёбер и развороте CW → CCW.</summary>
    [Fact]
    public void GeometryExtractorHelpers_SimplifyAndEnsureCcw_PreserveExteriorEdgeFlags()
    {
        // Прямоугольник 4000×3000 в CW-обходе с лишней коллинеарной точкой на верхнем наружном ребре.
        var pts = new List<FhPoint>
        {
            new(0, 0),
            new(0, 3000),      // ребро 0: x=0 (внутреннее)
            new(2000, 3000),   // ребро 1: y=3000 левая половина (наружное)
            new(4000, 3000),   // ребро 2: y=3000 правая половина (внутреннее, но после слияния с ребром 1 должно стать true)
            new(4000, 0)       // ребро 3: x=4000 (внутреннее), ребро 4: y=0 (наружное)
        };
        var flags = new List<bool> { false, true, false, false, true };

        var (simplified, simpFlags) = RevitFloorHeatingGeometryExtractor.SimplifyCollinearWithFlags(pts, flags);
        Assert.Equal(4, simplified.Points.Count);
        Assert.Equal(new[] { false, true, false, true }, simpFlags);

        // Разворот CW → CCW должен точно сопоставить каждое новое ребро k старому ребру (n - 2 - k + n) % n.
        var (ccw, ccwFlags) = RevitFloorHeatingGeometryExtractor.EnsureCcwWithEdgeFlags(simplified, simpFlags);
        Assert.Equal(4, ccw.Points.Count);
        for (var k = 0; k < ccw.Points.Count; k++)
        {
            var a = ccw.Points[k];
            var b = ccw.Points[(k + 1) % ccw.Points.Count];
            var isHorizontal = System.Math.Abs(a.Y - b.Y) < 1e-3;
            // Оба горизонтальных ребра (y=0 и y=3000) были наружными, вертикальные — внутренними.
            Assert.Equal(isHorizontal, ccwFlags[k]);
        }
    }

    /// <summary>Проверяет, что при дефиците тепла на минимальном шаге 100 мм подсказка не советует уменьшать шаг дальше.</summary>
    [Fact]
    public void ThermalEngine_DeficitAtMinPitch100_AdvisesSupplyOrExtraHeaterInsteadOfPitchReduction()
    {
        var project = new FhProjectSettings();
        var bath100 = new FhRoomDesignSettings
        {
            IsHeated = true,
            HeatLossMode = FhHeatLossMode.SpecificWPerM2,
            HeatLossValue = 100.0,
            IndoorTempC = 24.0,
            MaxSurfaceTempC = 31.0,
            PitchMm = 100.0
        };
        var bath200 = bath100 with { PitchMm = 200.0 };

        var res100 = FloorHeatingThermalEngine.CalculateRoom("R_Bath", 27.3, bath100, project.Pie, project, 42.0, 35.0);
        var res200 = FloorHeatingThermalEngine.CalculateRoom("R_Bath", 27.3, bath200, project.Pie, project, 42.0, 35.0);

        Assert.NotNull(res100.Note);
        Assert.DoesNotContain("уменьшение шага", res100.Note, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("дополнительный прибор", res100.Note, StringComparison.OrdinalIgnoreCase);

        Assert.NotNull(res200.Note);
        Assert.Contains("уменьшение шага", res200.Note, StringComparison.OrdinalIgnoreCase);
    }
}
