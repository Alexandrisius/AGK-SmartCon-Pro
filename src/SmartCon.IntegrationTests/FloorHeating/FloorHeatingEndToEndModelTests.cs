using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using Nice3point.TUnit.Revit;
using Nice3point.TUnit.Revit.Executors;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.IntegrationTests.Support;
using SmartCon.Revit.FloorHeating;
using SmartCon.Revit.Transactions;
using TUnit.Core.Executors;

namespace SmartCon.IntegrationTests.FloorHeating;

/// <summary>
/// Сквозной интеграционный тест полного конвейера тёплого пола внутри реального Revit (без ручного запуска):
/// строит пару помещений стенами, расставляет внутри <see cref="Room"/> или <see cref="Space"/>,
/// считывает их границы через <see cref="RevitFloorHeatingGeometryExtractor"/>, передаёт точку коллектора
/// в <see cref="FloorHeatingCoreAdapter"/> и раскладывает чистые трубы по обеим отметкам (без фитингов).
/// </summary>
public sealed class FloorHeatingEndToEndModelTests : RevitApiTest
{
    private Document? _document;
    private RevitTransactionService? _transactions;
    private RevitFloorHeatingLayoutBuilder? _builder;
    private Level? _level;

    private Document Doc => _document!;
    private RevitTransactionService Tx => _transactions!;
    private RevitFloorHeatingLayoutBuilder Builder => _builder!;
    private Level BaseLevel => _level!;

    [Before(Test)]
    [HookExecutor<RevitThreadExecutor>]
    public void SeedDocument()
    {
        _document = Application.NewProjectDocument(UnitSystem.Metric);
        if (!ModelSeed.HasPipeTypes(Doc))
            Skip.Test("В шаблоне проекта по умолчанию нет PipeType/PipingSystemType.");

        _transactions = new RevitTransactionService(new StubRevitContext(Doc));
        _builder = new RevitFloorHeatingLayoutBuilder(_transactions);

        _transactions.RunInTransaction(Doc, "Ensure base level", doc =>
        {
            using var levels = new FilteredElementCollector(doc).OfClass(typeof(Level));
            _level = levels.FirstElement() as Level ?? ModelSeed.CreateLevel(doc, 0.0);
        });
    }

    [After(Test)]
    [HookExecutor<RevitThreadExecutor>]
    public void CloseDocument()
    {
        _document?.Close(false);
    }

    [Test]
    public async Task Walls_WithRooms_CollectorPoint_BuildsFloorPipesWithoutFittings()
    {
        // Arrange: создаём стенами 3 смежных прямоугольных помещения (левая комната, коридор, правая комната).
        var rooms = new List<SpatialElement>();
        Tx.RunInTransaction(Doc, "Seed walls and rooms", doc =>
        {
            BuildThreeRoomShellWalls(doc, BaseLevel.Id);
            doc.Regenerate();
            rooms.Add(CreateRoom(doc, BaseLevel, 1500.0, 2000.0, "Room_Left"));
            rooms.Add(CreateRoom(doc, BaseLevel, 4200.0, 2000.0, "Corridor"));
            rooms.Add(CreateRoom(doc, BaseLevel, 7000.0, 2000.0, "Room_Right"));
            doc.Regenerate();
        });

        await VerifyEndToEndAsync(rooms, collectorHostIndex: 1, generationTag: "SC.FH.E2E.Room");
    }

    [Test]
    public async Task Walls_WithSpaces_CollectorPoint_BuildsFloorPipesWithoutFittings()
    {
        // Arrange: та же коробка из стен, но внутри расставлены инженерные MEP Space.
        var spaces = new List<SpatialElement>();
        Tx.RunInTransaction(Doc, "Seed walls and spaces", doc =>
        {
            BuildThreeRoomShellWalls(doc, BaseLevel.Id);
            doc.Regenerate();
            spaces.Add(CreateSpace(doc, BaseLevel, 1500.0, 2000.0, "Space_Left"));
            spaces.Add(CreateSpace(doc, BaseLevel, 4200.0, 2000.0, "Space_Corridor"));
            spaces.Add(CreateSpace(doc, BaseLevel, 7000.0, 2000.0, "Space_Right"));
            doc.Regenerate();
        });

        await VerifyEndToEndAsync(spaces, collectorHostIndex: 1, generationTag: "SC.FH.E2E.Space");
    }

    private async Task VerifyEndToEndAsync(
        IReadOnlyList<SpatialElement> spatialElements,
        int collectorHostIndex,
        string generationTag)
    {
        var leftId = RevitFloorHeatingGeometryExtractor.BuildStableRoomId(spatialElements[0]);
        var corridorId = RevitFloorHeatingGeometryExtractor.BuildStableRoomId(spatialElements[1]);
        var rightId = RevitFloorHeatingGeometryExtractor.BuildStableRoomId(spatialElements[2]);

        // Внутренние чистые границы отделки (Finish) считываем через экстрактор; для явных дверей задаём ось и толщину стены.
        var corridorRoom = RevitFloorHeatingGeometryExtractor.ExtractFloorRoom(
            spatialElements[collectorHostIndex],
            new FhLayoutParams { PitchMm = 200 },
            isHeated: false,
            boundaryLocation: SpatialElementBoundaryLocation.Finish);
        var leftRoom = RevitFloorHeatingGeometryExtractor.ExtractFloorRoom(
            spatialElements[0],
            new FhLayoutParams { PitchMm = 200 },
            boundaryLocation: SpatialElementBoundaryLocation.Finish);
        var rightRoom = RevitFloorHeatingGeometryExtractor.ExtractFloorRoom(
            spatialElements[2],
            new FhLayoutParams { PitchMm = 200 },
            boundaryLocation: SpatialElementBoundaryLocation.Finish);
        var minX = corridorRoom.Boundary.Points.Min(p => p.X);
        var maxX = corridorRoom.Boundary.Points.Max(p => p.X);
        var minY = corridorRoom.Boundary.Points.Min(p => p.Y);
        var midY = 0.5 * (minY + corridorRoom.Boundary.Points.Max(p => p.Y));
        var leftWallThickMm = System.Math.Round(minX - leftRoom.Boundary.Points.Max(p => p.X), 2);
        var rightWallThickMm = System.Math.Round(rightRoom.Boundary.Points.Min(p => p.X) - maxX, 2);

        // Явные дверные порталы на осях внутренних стен (Finish + реальная толщина WallThicknessMm).
        var doors = new List<FhDoorPortal>
        {
            new("D_Left", corridorId, leftId, new FhPoint(minX - leftWallThickMm * 0.5, midY - 600.0), new FhPoint(0.0, 1.0), -400.0, 400.0)
            {
                WallThicknessMm = leftWallThickMm
            },
            new("D_Right", corridorId, rightId, new FhPoint(maxX + rightWallThickMm * 0.5, midY + 600.0), new FhPoint(0.0, 1.0), -400.0, 400.0)
            {
                WallThicknessMm = rightWallThickMm
            }
        };

        var collectorPoint = new FhPoint(0.5 * (minX + maxX), minY);
        var graph = RevitFloorHeatingGeometryExtractor.ExtractFloorGraph(
            Doc,
            spatialElements,
            collectorHost: spatialElements[collectorHostIndex],
            collectorPointMm: collectorPoint,
            defaultParams: new FhLayoutParams
            {
                PitchMm = 200,
                BendMode = FhBendMode.Manual5d,
                MaxLoopLengthMm = 120_000,
                AllowInternalParallelism = false,
                SBendProfile = FhSBendProfile.SmoothMinRadius
            },
            collectorSpanMm: 1000.0,
            collectorForwardDir: null,
            mode: FhFloorRoutingMode.DualLayerSubSlab,
            elevationShiftMm: 100.0,
            unheatedElementIds: new HashSet<long> { spatialElements[collectorHostIndex].Id.GetValue() },
            explicitDoors: doors,
            boundaryLocation: SpatialElementBoundaryLocation.Finish);

        // Act: расчёт ядром через ACL-адаптер и раскладка чистых труб без отводов и семейств фитингов.
        var adapter = new FloorHeatingCoreAdapter();
        var routing = adapter.RouteFloor(graph, prepareRevitPlan: true);
        var diagSummary = string.Join("; ", routing.Layout.Diagnostics.Select(d => d.Code + ": " + d.Message)) +
                          " | corridor=" + string.Join(",", corridorRoom.Boundary.Points.Select(p => "(" + p.X.ToString("0.##", CultureInfo.InvariantCulture) + "," + p.Y.ToString("0.##", CultureInfo.InvariantCulture) + ")")) +
                          " | collector=(" + collectorPoint.X.ToString("0.##", CultureInfo.InvariantCulture) + "," + collectorPoint.Y.ToString("0.##", CultureInfo.InvariantCulture) + ")";
        await Assert.That(routing.Layout.Success).IsTrue().Because(diagSummary);
        await Assert.That(routing.RevitPlan).IsNotNull();
        await Assert.That(routing.RevitPlan!.IsFullyRigidRevitBuild).IsTrue();

        var buildRes = Builder.BuildFloorPlan(Doc, routing.RevitPlan, new FhBuildOptions
        {
            CreateElbows = false,
            RequireFullyRigidBuild = false,
            SpecialBendMode = FhSpecialBendMode.UTurnFamily,
            GenerationTag = generationTag
        });

        var missingUTurns = buildRes.Circuits.SelectMany(c => c.Issues)
            .Count(i => i.Kind == FhBuildIssueKind.MissingFittingFamily &&
                        i.Message.IndexOf("U-калач", StringComparison.Ordinal) >= 0);
        var pipeFails = buildRes.Circuits.SelectMany(c => c.Issues)
            .Count(i => i.Kind == FhBuildIssueKind.PipeCreationFailed);

        // Проверяем, что трубы реально созданы на двух разных отметках Z (транзит под утеплителем и петля в стяжке).
        var distinctElevationsMm = buildRes.Circuits
            .SelectMany(c => c.CreatedElementIds)
            .Select(id => Doc.GetElement(ElementIdCompat.Create(id)))
            .OfType<Autodesk.Revit.DB.Plumbing.Pipe>()
            .Select(p => p.Location is LocationCurve lc ? System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(lc.Curve.GetEndPoint(0).Z), 1) : 0.0)
            .Distinct()
            .OrderBy(z => z)
            .ToList();

        SmartConLogger.Info(
            "E2E_FLOOR [" + generationTag + "]" +
            " circuits=" + buildRes.Circuits.Count +
            " pipes=" + buildRes.TotalPipesCreated +
            " pipeFails=" + pipeFails +
            " waitingUTurns=" + missingUTurns +
            " levelsZMm=[" + string.Join(", ", distinctElevationsMm.Select(z => z.ToString("F1", CultureInfo.InvariantCulture))) + "]" +
            " analyticalM=" + (buildRes.TotalAnalyticalLengthMm / 1000.0).ToString("F2", CultureInfo.InvariantCulture) +
            " actualM=" + (buildRes.TotalActualRevitLengthMm / 1000.0).ToString("F2", CultureInfo.InvariantCulture) +
            " ms=" + buildRes.ElapsedMs.ToString("F0", CultureInfo.InvariantCulture));

        var deleted = Builder.ClearGenerated(Doc, generationTag);
        var deletedAgain = Builder.ClearGenerated(Doc, generationTag);

        using (Assert.Multiple())
        {
            await Assert.That(buildRes.Success).IsTrue();
            await Assert.That(pipeFails).IsEqualTo(0);
            await Assert.That(buildRes.TotalPipesCreated).IsGreaterThan(30);
            await Assert.That(buildRes.Circuits.Count).IsGreaterThanOrEqualTo(2);
            await Assert.That(distinctElevationsMm.Count).IsGreaterThanOrEqualTo(2);
            await Assert.That(deleted).IsGreaterThanOrEqualTo(buildRes.TotalPipesCreated);
            await Assert.That(deletedAgain).IsEqualTo(0);
        }
    }

    private static void BuildThreeRoomShellWalls(Document doc, ElementId levelId)
    {
        // Наружный прямоугольник 8.5 × 4.0 м и две внутренние перегородки на x = 3.0 м и x = 5.4 м.
        const double heightFt = 10.0;
        CreateWall(doc, levelId, 0, 0, 8500, 0, heightFt);
        CreateWall(doc, levelId, 8500, 0, 8500, 4000, heightFt);
        CreateWall(doc, levelId, 8500, 4000, 0, 4000, heightFt);
        CreateWall(doc, levelId, 0, 4000, 0, 0, heightFt);
        CreateWall(doc, levelId, 3000, 0, 3000, 4000, heightFt);
        CreateWall(doc, levelId, 5400, 0, 5400, 4000, heightFt);
    }

    private static void CreateWall(Document doc, ElementId levelId, double x1Mm, double y1Mm, double x2Mm, double y2Mm, double heightFt)
    {
        var p1 = new XYZ(FloorHeatingRevitPlanBuilder.MmToFeet(x1Mm), FloorHeatingRevitPlanBuilder.MmToFeet(y1Mm), 0.0);
        var p2 = new XYZ(FloorHeatingRevitPlanBuilder.MmToFeet(x2Mm), FloorHeatingRevitPlanBuilder.MmToFeet(y2Mm), 0.0);
        Wall.Create(doc, Line.CreateBound(p1, p2), levelId, structural: false);
    }

    private static Room CreateRoom(Document doc, Level level, double xMm, double yMm, string name)
    {
        var room = doc.Create.NewRoom(level, new UV(FloorHeatingRevitPlanBuilder.MmToFeet(xMm), FloorHeatingRevitPlanBuilder.MmToFeet(yMm)));
        room.Name = name;
        return room;
    }

    private static Space CreateSpace(Document doc, Level level, double xMm, double yMm, string name)
    {
        var space = doc.Create.NewSpace(level, new UV(FloorHeatingRevitPlanBuilder.MmToFeet(xMm), FloorHeatingRevitPlanBuilder.MmToFeet(yMm)));
        space.Name = name;
        return space;
    }
}
