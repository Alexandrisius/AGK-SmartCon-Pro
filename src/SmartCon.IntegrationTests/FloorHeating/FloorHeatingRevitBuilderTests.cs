using System.Globalization;
using System.IO;
using Autodesk.Revit.DB;
using Nice3point.TUnit.Revit;
using Nice3point.TUnit.Revit.Executors;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.IntegrationTests.Support;
using SmartCon.Revit.FloorHeating;
using SmartCon.Revit.Transactions;
using TUnit.Core.Executors;

namespace SmartCon.IntegrationTests.FloorHeating;

/// <summary>
/// Интеграционные тесты построения труб и отводов тёплого пола внутри реального процесса Revit.
/// Работают напрямую с JSON-фикстурами из <c>AGK.FloorHeating.Core</c> (без <c>System.Text.Json</c>
/// в коде теста — ADR-051 / правило 8) и без типов RevitAPIUI (правило 5).
/// </summary>
public sealed class FloorHeatingRevitBuilderTests : RevitApiTest
{
    private Document? _document;
    private RevitTransactionService? _transactions;
    private RevitFloorHeatingLayoutBuilder? _builder;
    private RevitFloorHeatingFamilyProvider? _familyProvider;

    private Document Doc => _document!;
    private RevitFloorHeatingLayoutBuilder Builder => _builder!;
    private RevitFloorHeatingFamilyProvider FamilyProvider => _familyProvider!;

    [Before(Test)]
    [HookExecutor<RevitThreadExecutor>]
    public void SeedDocument()
    {
        _document = Application.NewProjectDocument(UnitSystem.Metric);
        if (!ModelSeed.HasPipeTypes(Doc))
        {
            Skip.Test("В шаблоне проекта по умолчанию нет PipeType/PipingSystemType — тест построения труб ТП пропущен");
        }

        _transactions = new RevitTransactionService(new StubRevitContext(Doc));
        _builder = new RevitFloorHeatingLayoutBuilder(_transactions);
        _familyProvider = new RevitFloorHeatingFamilyProvider(_transactions);

        // Убеждаемся, что в документе есть уровень (базовый шаблон обычно уже содержит Level 1).
        _transactions.RunInTransaction(Doc, "Ensure level", doc =>
        {
            using var levels = new FilteredElementCollector(doc).OfClass(typeof(Level));
            if (levels.GetElementCount() == 0)
            {
                ModelSeed.CreateLevel(doc, 0.0);
            }
        });
    }

    [After(Test)]
    [HookExecutor<RevitThreadExecutor>]
    public void CloseDocument()
    {
        _document?.Close(false);
    }

    [Test]
    public async Task BuildFromJson_Pryamoug3x6_TangentElbowVsChords_LogsMetrics()
    {
        var json = LoadFixture("pryamoug_3x6_p200_5d.json");

        var tangentOpts = new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            ArcStrategy = FhArcStrategy.TangentCornerElbow,
            SpecialBendMode = FhSpecialBendMode.ChordSegments,
            GenerationTag = "SC.FH.Probe.Tangent"
        };
        var tangentRes = Builder.BuildFromJson(Doc, json, tangentOpts);
        LogBuildProbe("pryamoug_3x6 [TangentElbow]", tangentRes);

        var chordOpts = new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            ArcStrategy = FhArcStrategy.ChordSegments,
            SpecialBendMode = FhSpecialBendMode.ChordSegments,
            OriginOffsetXMm = 5000.0,
            GenerationTag = "SC.FH.Probe.Chord"
        };
        var chordRes = Builder.BuildFromJson(Doc, json, chordOpts);
        LogBuildProbe("pryamoug_3x6 [Chords]", chordRes);

        using (Assert.Multiple())
        {
            await Assert.That(tangentRes.Success).IsTrue();
            await Assert.That(tangentRes.TotalPipesCreated).IsGreaterThan(20);
            await Assert.That(tangentRes.TotalActualRevitLengthMm).IsGreaterThan(50_000.0);
            await Assert.That(chordRes.Success).IsTrue();
            await Assert.That(chordRes.TotalPipesCreated).IsGreaterThan(tangentRes.TotalPipesCreated);
        }
    }

    [Test]
    public async Task BuildFromJson_Vannaya_SpecialBends_ChordVsFlexPipeVsGap()
    {
        var json = LoadFixture("vannaya_2x2_5_p150_5d.json");

        var chordRes = Builder.BuildFromJson(Doc, json, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            ArcStrategy = FhArcStrategy.TangentCornerElbow,
            SpecialBendMode = FhSpecialBendMode.ChordSegments,
            GenerationTag = "SC.FH.Van.Chord"
        });
        LogBuildProbe("vannaya_2x2_5 [Special=Chords]", chordRes);

        var flexRes = Builder.BuildFromJson(Doc, json, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            ArcStrategy = FhArcStrategy.TangentCornerElbow,
            SpecialBendMode = FhSpecialBendMode.FlexPipe,
            OriginOffsetXMm = 4000.0,
            GenerationTag = "SC.FH.Van.Flex"
        });
        LogBuildProbe("vannaya_2x2_5 [Special=FlexPipe]", flexRes);

        var gapRes = Builder.BuildFromJson(Doc, json, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            ArcStrategy = FhArcStrategy.TangentCornerElbow,
            SpecialBendMode = FhSpecialBendMode.LeaveGapForFamily,
            OriginOffsetXMm = 8000.0,
            GenerationTag = "SC.FH.Van.Gap"
        });
        LogBuildProbe("vannaya_2x2_5 [Special=Gap]", gapRes);

        // Проверяем, что FlexPipe действительно созданы и смещены по OriginOffsetXMm = 4000 мм (регрессия смещения).
        var flexXs = flexRes.Circuits[0].CreatedElementIds
            .Select(id => Doc.GetElement(SmartCon.Core.Compatibility.ElementIdCompat.Create(id)))
            .OfType<Autodesk.Revit.DB.Plumbing.FlexPipe>()
            .Select(fp => fp.get_BoundingBox(null)?.Min.X * 304.8 ?? 0.0)
            .ToList();

        using (Assert.Multiple())
        {
            await Assert.That(chordRes.Success).IsTrue();
            await Assert.That(flexRes.Success).IsTrue();
            await Assert.That(gapRes.Success).IsTrue();
            await Assert.That(chordRes.TotalPipesCreated).IsGreaterThan(flexRes.TotalPipesCreated);
            await Assert.That(flexRes.TotalFlexPipesCreated).IsEqualTo(2);
            await Assert.That(flexXs.Count).IsEqualTo(2);
            await Assert.That(flexXs[0]).IsGreaterThan(4000.0);
            await Assert.That(flexXs[1]).IsGreaterThan(4000.0);
        }
    }

    [Test]
    public async Task BuildFromJson_SrezUgla45_HandlesNonOrthogonalCorners()
    {
        var json = LoadFixture("srez_ugla_45_p200_5d.json");
        var res = Builder.BuildFromJson(Doc, json, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            ArcStrategy = FhArcStrategy.TangentCornerElbow,
            SpecialBendMode = FhSpecialBendMode.ChordSegments,
            GenerationTag = "SC.FH.Srez45"
        });
        LogBuildProbe("srez_ugla_45 [TangentElbow]", res);

        using (Assert.Multiple())
        {
            await Assert.That(res.Success).IsTrue();
            await Assert.That(res.TotalPipesCreated).IsGreaterThan(40);
            await Assert.That(res.TotalActualRevitLengthMm).IsGreaterThan(80_000.0);
        }
    }

    [Test]
    public async Task BuildFromJson_Zal2Kolonny_MultiCircuit_AndClearGenerated()
    {
        var json = LoadFixture("zal_2_kolonny_p200_5d.json");
        const string tag = "SC.FH.Zal2K";
        var res = Builder.BuildFromJson(Doc, json, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            ArcStrategy = FhArcStrategy.TangentCornerElbow,
            SpecialBendMode = FhSpecialBendMode.ChordSegments,
            GenerationTag = tag
        });
        LogBuildProbe("zal_2_kolonny [TangentElbow]", res);

        var deleted = Builder.ClearGenerated(Doc, tag);
        SmartConLogger.Info("PROBE: zal_2_kolonny ClearGenerated deleted=" + deleted);

        using (Assert.Multiple())
        {
            await Assert.That(res.Success).IsTrue();
            await Assert.That(res.Circuits.Count).IsEqualTo(3);
            await Assert.That(res.TotalPipesCreated).IsGreaterThan(80);
            await Assert.That(deleted).IsGreaterThan(0);
        }
    }

    [Test]
    public async Task BuildFromJson_DefaultTemplateWithoutElbowRule_ReportsElbowFailuresAndKeepsPipes()
    {
        // Контрактный тест: в базовом пустом шаблоне без назначенных отводов
        // трубы всё равно строятся без исключений, а каждый непроставленный отвод честно попадает в Issues.
        using var pipeTypes = new FilteredElementCollector(Doc).OfClass(typeof(Autodesk.Revit.DB.Plumbing.PipeType));
        var firstPipeType = pipeTypes.FirstElement() as Autodesk.Revit.DB.Plumbing.PipeType;
        if (firstPipeType is null ||
            firstPipeType.RoutingPreferenceManager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows) > 0)
        {
            Skip.Test("Тест рассчитан на базовый шаблон без правил отводов в первом PipeType.");
        }

        var json = LoadFixture("pryamoug_3x6_p200_5d.json");
        var res = Builder.BuildFromJson(Doc, json, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            ArcStrategy = FhArcStrategy.TangentCornerElbow,
            SpecialBendMode = FhSpecialBendMode.ChordSegments,
            GenerationTag = "SC.FH.NoElbow"
        });
        var elbowFails = res.Circuits.SelectMany(c => c.Issues)
            .Count(i => i.Kind == FhBuildIssueKind.ElbowCreationFailed);

        using (Assert.Multiple())
        {
            await Assert.That(res.Success).IsTrue();
            await Assert.That(res.TotalPipesCreated).IsGreaterThan(20);
            await Assert.That(res.TotalElbowsCreated).IsEqualTo(0);
            await Assert.That(elbowFails).IsGreaterThan(0);
        }
    }

    [Test]
    public async Task BuildFloorPlan_NonRigidPlan_IsRejectedWithDiagnostic()
    {
        var nonRigid = new FhRevitFloorPlan(
            Circuits: [],
            Horizontal: new FhRevitAssemblyReport
            {
                IsConnectorAndCurveValid = true,
                IsFullyRigidRevitBuild = false
            },
            Vertical: null);

        var res = Builder.BuildFloorPlan(Doc, nonRigid, new FhBuildOptions { RequireFullyRigidBuild = true });

        using (Assert.Multiple())
        {
            await Assert.That(res.Success).IsFalse();
            await Assert.That(res.Issues.Any(i => i.Kind == FhBuildIssueKind.NonRigidBuildRejected)).IsTrue();
        }
    }

    [Test]
    public async Task BuildFloorPlan_LegacyModeWithRequireRigid_IsRejected()
    {
        var runPath = new FhCircuitLayout(
            CircuitIndex: 0,
            ZoneId: "z0",
            Primitives: [new FhLineSegment(new FhPoint(0, 0), new FhPoint(1000, 0), FhBranchRole.LoopSupply)],
            SupplyPort: new FhPoint(0, 0),
            ReturnPort: new FhPoint(1000, 0),
            ActiveLengthMm: 1000,
            InternalTransitLengthMm: 0,
            ExternalTransitLengthMm: 0);
        var validPlan = new FhRevitFloorPlan(
            Circuits: [new FhRevitFloorCircuit("R1", 0, 0, 1, 16, [new FhRevitFloorRun(0, runPath)], [])],
            Horizontal: new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true },
            Vertical: null);

        var flexRes = Builder.BuildFloorPlan(
            Doc, validPlan, new FhBuildOptions { RequireFullyRigidBuild = true, SpecialBendMode = FhSpecialBendMode.FlexPipe });
        var chordRes = Builder.BuildFloorPlan(
            Doc, validPlan, new FhBuildOptions { RequireFullyRigidBuild = true, SpecialBendMode = FhSpecialBendMode.ChordSegments });

        using (Assert.Multiple())
        {
            await Assert.That(flexRes.Success).IsFalse();
            await Assert.That(flexRes.Issues.Any(i => i.Kind == FhBuildIssueKind.NonRigidBuildRejected)).IsTrue();
            await Assert.That(chordRes.Success).IsFalse();
            await Assert.That(chordRes.Issues.Any(i => i.Kind == FhBuildIssueKind.NonRigidBuildRejected)).IsTrue();
        }
    }

    [Test]
    public async Task BuildFloorPlan_MultiRunCircuit_PreservesCircuitIndexAndTag()
    {
        // Два горизонтальных Runs внутри одного этажного контура (#7, коллектор C2) со сквозными индексами 0 и 1 внутри Path.
        var run0 = new FhCircuitLayout(
            CircuitIndex: 0, ZoneId: "z0",
            Primitives: [new FhLineSegment(new FhPoint(0, 0), new FhPoint(1000, 0), FhBranchRole.LoopSupply)],
            SupplyPort: new FhPoint(0, 0), ReturnPort: new FhPoint(1000, 0),
            ActiveLengthMm: 1000, InternalTransitLengthMm: 0, ExternalTransitLengthMm: 0);
        var run1 = new FhCircuitLayout(
            CircuitIndex: 1, ZoneId: "z1",
            Primitives: [new FhLineSegment(new FhPoint(1000, 0), new FhPoint(2000, 0), FhBranchRole.LoopReturn)],
            SupplyPort: new FhPoint(1000, 0), ReturnPort: new FhPoint(2000, 0),
            ActiveLengthMm: 1000, InternalTransitLengthMm: 0, ExternalTransitLengthMm: 0);

        var circuit = new FhRevitFloorCircuit(
            RoomId: "R_Test",
            CircuitIndex: 7,
            SupplyPortIndex: 0,
            ReturnPortIndex: 1,
            PipeOuterDiameterMm: 16,
            Runs: [new FhRevitFloorRun(-100, run0), new FhRevitFloorRun(0, run1)],
            Transitions: [])
        {
            CollectorId = "C2"
        };

        var floorPlan = new FhRevitFloorPlan(
            Circuits: [circuit],
            Horizontal: new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true },
            Vertical: null);

        const string tag = "SC.FH.MultiRun";
        var res = Builder.BuildFloorPlan(Doc, floorPlan, new FhBuildOptions { GenerationTag = tag });
        var elems = res.Circuits[0].CreatedElementIds
            .Select(id => Doc.GetElement(SmartCon.Core.Compatibility.ElementIdCompat.Create(id)))
            .Where(e => e is not null)
            .ToList();
        var commentsEmpty = elems.All(e => string.IsNullOrEmpty(e!.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString()));
        var markersValid = elems.All(e =>
            FloorHeatingElementMarker.TryRead(e!, out var mTag, out var mCol, out var mIdx) &&
            mTag == tag && mCol == "C2" && mIdx == 7);
        var deleted = Builder.ClearGenerated(Doc, tag);
        var deletedAgain = Builder.ClearGenerated(Doc, tag);

        using (Assert.Multiple())
        {
            await Assert.That(res.Success).IsTrue();
            await Assert.That(res.Circuits.Count).IsEqualTo(1);
            await Assert.That(res.Circuits[0].CircuitIndex).IsEqualTo(7);
            await Assert.That(res.Circuits[0].CollectorId).IsEqualTo("C2");
            await Assert.That(res.Circuits[0].ZoneId).IsEqualTo("R_Test");
            await Assert.That(res.TotalPipesCreated).IsEqualTo(2);
            // Скрытый маркер в ExtensibleStorage записан, а видимый параметр Comments пользователя не занят!
            await Assert.That(commentsEmpty).IsTrue();
            await Assert.That(markersValid).IsTrue();
            await Assert.That(deleted).IsGreaterThanOrEqualTo(2);
            await Assert.That(deletedAgain).IsEqualTo(0);
        }
    }

    [Test]
    public async Task EnsureFamilyLoadedFromResource_MissingResource_ReturnsNullSafely()
    {
        var id = FamilyProvider.EnsureFamilyLoadedFromResource(
            Doc,
            "SmartCon_NonExistent_Bend",
            typeof(FloorHeatingRevitBuilderTests).Assembly,
            "NonExistent.Resource.rfa");

        await Assert.That(id).IsNull();
    }

    private static string LoadFixture(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "FloorHeating", "Fixtures", fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("JSON-фикстура тёплого пола не найдена: " + path);
        return File.ReadAllText(path);
    }

    private static void LogBuildProbe(string label, FhLayoutBuildResult res)
    {
        var allIssues = res.Circuits.SelectMany(c => c.Issues).Concat(res.Issues).ToList();
        var elbowFails = allIssues.Count(i => i.Kind == FhBuildIssueKind.ElbowCreationFailed);
        var pipeFails = allIssues.Count(i => i.Kind == FhBuildIssueKind.PipeCreationFailed);
        var flexFails = allIssues.Count(i => i.Kind == FhBuildIssueKind.FlexPipeCreationFailed);
        var shortSkips = allIssues.Count(i => i.Kind == FhBuildIssueKind.SegmentTooShort);
        var analyticalM = res.TotalAnalyticalLengthMm / 1000.0;
        var actualM = res.TotalActualRevitLengthMm / 1000.0;
        var diffPct = analyticalM > 1e-6 ? 100.0 * (actualM - analyticalM) / analyticalM : 0.0;

        SmartConLogger.Info(
            "PROBE: " + label +
            " ok=" + res.Success +
            " circuits=" + res.Circuits.Count +
            " pipes=" + res.TotalPipesCreated +
            " elbows=" + res.TotalElbowsCreated +
            " flex=" + res.TotalFlexPipesCreated +
            " pipeFails=" + pipeFails +
            " elbowFails=" + elbowFails +
            " flexFails=" + flexFails +
            " shortSkips=" + shortSkips +
            " analyticalM=" + analyticalM.ToString("F2", CultureInfo.InvariantCulture) +
            " actualM=" + actualM.ToString("F2", CultureInfo.InvariantCulture) +
            " diff=" + diffPct.ToString("F2", CultureInfo.InvariantCulture) + "%" +
            " ms=" + res.ElapsedMs.ToString("F0", CultureInfo.InvariantCulture));

        // Логируем первые 3 причины сбоев, если они были — это главная диагностическая ценность зонда.
        var sampleFails = allIssues
            .Where(i => i.Kind is FhBuildIssueKind.PipeCreationFailed or FhBuildIssueKind.ElbowCreationFailed or FhBuildIssueKind.FlexPipeCreationFailed)
            .Take(3);
        foreach (var issue in sampleFails)
        {
            SmartConLogger.Info("PROBE_FAIL [" + label + "] " + issue.Kind + ": " + issue.Message);
        }
    }
}
