using System.Globalization;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Plumbing;
using Nice3point.TUnit.Revit;
using Nice3point.TUnit.Revit.Executors;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.IntegrationTests.Support;
using SmartCon.Revit.FloorHeating;
using SmartCon.Revit.Transactions;
using TUnit.Core.Executors;

namespace SmartCon.IntegrationTests.FloorHeating;

/// <summary>
/// Интеграционные тесты возможностей <c>agk_fh_core.dll</c> v3.2 внутри реального Revit:
/// прямое построение 3D-перехода по профилю <see cref="FhVerticalDualElbowProfile"/> (<c>DualElbow3d</c>)
/// без S-уток и <see cref="FlexPipe"/>, автоопределение наружных и внутренних стен в
/// <see cref="RevitFloorHeatingGeometryExtractor.ExtractFloorRoom"/> (<c>FM-04</c>)
/// и сквозной прогон реальной квартиры в целевом профиле <see cref="FhSBendProfile.DualElbow"/>.
/// </summary>
public sealed class FloorHeatingV32IntegrationTests : RevitApiTest
{
    private const string RealHouseFixtureName = "user_apt_CollectorInCorridor.json";

    private Document? _document;
    private RevitTransactionService? _transactions;
    private RevitFloorHeatingLayoutBuilder? _builder;
    private RevitFloorHeatingFamilyProvider? _provider;
    private long _levelId;

    private Document Doc => _document!;
    private RevitTransactionService Tx => _transactions!;
    private RevitFloorHeatingLayoutBuilder Builder => _builder!;
    private RevitFloorHeatingFamilyProvider Provider => _provider!;

    /// <summary>Создаёт чистый метрический проект Revit, уровень и подгружает встроенные семейства отвода и калача.</summary>
    [Before(Test)]
    [HookExecutor<RevitThreadExecutor>]
    public void SeedDocument()
    {
        _document = Application.NewProjectDocument(UnitSystem.Metric);
        if (!ModelSeed.HasPipeTypes(Doc))
            Skip.Test("В шаблоне нет PipeType/PipingSystemType.");

        _transactions = new RevitTransactionService(new StubRevitContext(Doc));
        _provider = new RevitFloorHeatingFamilyProvider(_transactions);
        _builder = new RevitFloorHeatingLayoutBuilder(_transactions, _provider);
        _transactions.RunInTransaction(Doc, "Ensure level", doc =>
        {
            using var levels = new FilteredElementCollector(doc).OfClass(typeof(Level));
            var level = levels.FirstElement() as Level ?? ModelSeed.CreateLevel(doc, 0.0);
            _levelId = level.Id.GetValue();
        });

        FloorHeatingEmbeddedFamilies.EnsureAllLoaded(Doc, Provider);
        AssignEmbeddedElbowToFirstPipeType();
    }

    /// <summary>Закрывает тестовый документ Revit без сохранения после завершения каждого теста.</summary>
    [After(Test)]
    [HookExecutor<RevitThreadExecutor>]
    public void CloseDocument() => _document?.Close(false);

    /// <summary>
    /// Проверяет, что при наличии <c>DualElbow3d</c> в переходе билдер использует именно параметры профиля ядра
    /// (включая радиус гиба <c>BendRadiusMm = 48 мм</c> и <c>80 мм</c>), создаёт 3 трубы + 2 отвода,
    /// 0 S-уток и 0 <see cref="FlexPipe"/>.
    /// </summary>
    [Test]
    public async Task VerticalDualElbow_WithExplicitDualElbow3d_UsesCoreRadiusAndCreatesZeroFlexPipes()
    {
        var cases = new (string Label, double RadiusMm)[]
        {
            ("R80_Manual5d", 80.0),
            ("R48_Jig3d", 48.0)
        };

        for (var i = 0; i < cases.Length; i++)
        {
            var (label, bendRMm) = cases[i];
            const double deltaZMm = 100.0;
            const double angleDeg = 45.0;
            var tanHalf = System.Math.Tan((angleDeg * System.Math.PI / 180.0) * 0.5);
            var tangentRunMm = bendRMm * tanHalf;
            var apexToApex3dMm = deltaZMm / System.Math.Sin(angleDeg * System.Math.PI / 180.0);
            var straightPipeMm = apexToApex3dMm - 2.0 * tangentRunMm;
            var dxApexesMm = deltaZMm / System.Math.Tan(angleDeg * System.Math.PI / 180.0);
            var horizontalRunMm = dxApexesMm + 2.0 * tangentRunMm;
            var firstApexMm = tangentRunMm;
            var secondApexMm = tangentRunMm + dxApexesMm;

            var originXY = new FhPoint(i * 3000.0, 2000.0);
            var fwd = new FhPoint(1.0, 0.0);
            var pInStart = new FhPoint(originXY.X - 500.0, originXY.Y);
            var pOutStart = new FhPoint(originXY.X + horizontalRunMm, originXY.Y);
            var pOutEnd = new FhPoint(pOutStart.X + 500.0, originXY.Y);

            var c0 = new FhCircuitLayout(0, "Z", [new FhLineSegment(pInStart, originXY, FhBranchRole.TransitSupply)], pInStart, originXY, 500.0, 0.0, 0.0);
            var c1 = new FhCircuitLayout(0, "Z", [new FhLineSegment(pOutStart, pOutEnd, FhBranchRole.LoopSupply)], pOutStart, pOutEnd, 500.0, 0.0, 0.0);
            var slot = new FhSBendSlot(
                0, 0, 0,
                new FhPoint(0.0, -deltaZMm), new FhPoint(horizontalRunMm, 0.0),
                new FhPoint(horizontalRunMm * 0.5, -deltaZMm * 0.5),
                fwd, 0.0, horizontalRunMm, deltaZMm, 100, 1, bendRMm, angleDeg, apexToApex3dMm + 20.0, true);
            var dual3d = new FhVerticalDualElbowProfile(
                deltaZMm, bendRMm, angleDeg, straightPipeMm, horizontalRunMm, firstApexMm, secondApexMm, apexToApex3dMm);

            var rigid = new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true };
            var plan = new FhRevitFloorPlan(
                Circuits:
                [
                    new FhRevitFloorCircuit(
                        "Z", i, 0, 1, 16.0,
                        [new FhRevitFloorRun(-deltaZMm, c0), new FhRevitFloorRun(0.0, c1)],
                        [new FhRevitFloorTransition(0, originXY, fwd, slot, dual3d)])
                    { CollectorId = "C1" }
                ],
                Horizontal: rigid,
                Vertical: rigid);

            // Специально оставляем в опциях дефолтный радиус 80 мм, чтобы кейс R48 доказал приоритет DualElbow3d.
            var res = Builder.BuildFloorPlan(Doc, plan, new FhBuildOptions
            {
                PipeDiameterMm = 16.0,
                DualElbowTargetRadiusMm = 80.0,
                ElevationOffsetMm = 50.0,
                UTurnFamilyName = FloorHeatingEmbeddedFamilies.UTurnFamilyName,
                CreateElbows = true,
                RequireFullyRigidBuild = true,
                SpecialBendMode = FhSpecialBendMode.UTurnFamily,
                GenerationTag = "SC.FH.V32.DE3D." + label
            });

            var diag = label + " issues=[" + string.Join("; ", res.Circuits[0].Issues.Select(x => x.Kind + ":" + x.Message)) + "]";
            var fittings = FindCreatedFittings(Doc, res.Circuits[0].CreatedElementIds);
            var flexCount = CountFlexPipes(Doc);

            using (Assert.Multiple())
            {
                await Assert.That(res.Success).IsTrue().Because(diag);
                await Assert.That(res.TotalPipesCreated).IsEqualTo(3).Because(diag);
                await Assert.That(res.TotalElbowsCreated).IsEqualTo(2).Because(diag);
                await Assert.That(fittings.Count).IsEqualTo(2).Because(diag);
                await Assert.That(flexCount).IsEqualTo(0).Because(diag);
                foreach (var fi in fittings)
                {
                    await Assert.That(CountConnectedPipingEnds(fi)).IsEqualTo(2).Because(diag);
                    var zParam = fi.LookupParameter("Z");
                    await Assert.That(zParam).IsNotNull().Because(diag + " (у встроенного отвода отсутствует параметр Z)");
                    await Assert.That(zParam!.StorageType).IsEqualTo(StorageType.Double).Because(diag);
                    var actualRMm = FloorHeatingRevitPlanBuilder.FeetToMm(zParam.AsDouble());
                    await Assert.That(System.Math.Abs(actualRMm - bendRMm)).IsLessThan(4.5)
                        .Because(diag + " expectedR=" + bendRMm + " actualR=" + actualRMm.ToString("F1", CultureInfo.InvariantCulture));
                }
            }
        }
    }

    /// <summary>
    /// Проверяет автоопределение наружных стен (<see cref="WallFunction.Exterior"/>) против внутренних перегородок
    /// (<see cref="WallFunction.Interior"/>) при извлечении помещения в <see cref="RevitFloorHeatingGeometryExtractor.ExtractFloorRoom"/>.
    /// </summary>
    [Test]
    public async Task ExtractFloorRoom_ExteriorVsInteriorWalls_MarksOnlyExteriorBoundaryEdges()
    {
        long? baseWallTypeId = null;
        using (var col = new FilteredElementCollector(Doc).OfClass(typeof(WallType)))
        {
            foreach (Element e in col)
            {
                if (e is WallType wt && wt.Kind == WallKind.Basic)
                {
                    baseWallTypeId = wt.Id.GetValue();
                    break;
                }
            }
        }

        if (!baseWallTypeId.HasValue)
            Skip.Test("В шаблоне нет базового WallType (WallKind.Basic).");

        long roomElemId = 0;
        Tx.RunInTransaction(Doc, "Seed room with exterior and interior walls", doc =>
        {
            var baseWallType = (WallType)doc.GetElement(ElementIdCompat.Create(baseWallTypeId!.Value));
            var baseLevel = (Level)doc.GetElement(ElementIdCompat.Create(_levelId));
            var extType = (WallType)baseWallType.Duplicate("SC_Test_ExteriorWall");
            var intType = (WallType)baseWallType.Duplicate("SC_Test_InteriorWall");

            var extFunc = extType.get_Parameter(BuiltInParameter.FUNCTION_PARAM);
            var intFunc = intType.get_Parameter(BuiltInParameter.FUNCTION_PARAM);
            if (extFunc is null || extFunc.IsReadOnly || intFunc is null || intFunc.IsReadOnly)
                Skip.Test("Параметр FUNCTION_PARAM у WallType недоступен для записи.");

            extFunc!.Set((int)WallFunction.Exterior);
            intFunc!.Set((int)WallFunction.Interior);

            const double heightFt = 10.0;
            // Южная (y=0) и восточная (x=4000) стены — наружные; северная (y=3000) и западная (x=0) — внутренние.
            CreateTypedWall(doc, baseLevel.Id, extType.Id, 0, 0, 4000, 0, heightFt);
            CreateTypedWall(doc, baseLevel.Id, extType.Id, 4000, 0, 4000, 3000, heightFt);
            CreateTypedWall(doc, baseLevel.Id, intType.Id, 4000, 3000, 0, 3000, heightFt);
            CreateTypedWall(doc, baseLevel.Id, intType.Id, 0, 3000, 0, 0, heightFt);
            doc.Regenerate();

            var room = doc.Create.NewRoom(
                baseLevel,
                new UV(FloorHeatingRevitPlanBuilder.MmToFeet(2000.0), FloorHeatingRevitPlanBuilder.MmToFeet(1500.0)));
            room.Name = "Corner_FM04";
            doc.Regenerate();
            roomElemId = room.Id.GetValue();
        });

        var extractedRoom = (Room)Doc.GetElement(ElementIdCompat.Create(roomElemId));
        var fhRoom = RevitFloorHeatingGeometryExtractor.ExtractFloorRoom(
            extractedRoom,
            new FhLayoutParams { PitchMm = 200.0 },
            isHeated: true,
            collectorId: "C1",
            boundaryLocation: SpatialElementBoundaryLocation.Finish);

        await Assert.That(fhRoom.Boundary.Points.Count).IsEqualTo(4);
        await Assert.That(fhRoom.BoundaryEdges).IsNotNull();
        await Assert.That(fhRoom.BoundaryEdges!.Count).IsEqualTo(4);

        var pts = fhRoom.Boundary.Points;
        var minX = pts.Min(p => p.X);
        var maxX = pts.Max(p => p.X);
        var minY = pts.Min(p => p.Y);
        var maxY = pts.Max(p => p.Y);

        var extCount = 0;
        using (Assert.Multiple())
        {
            for (var i = 0; i < pts.Count; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                var midX = 0.5 * (a.X + b.X);
                var midY = 0.5 * (a.Y + b.Y);
                var isSouthOrEast = System.Math.Abs(midY - minY) < 50.0 || System.Math.Abs(midX - maxX) < 50.0;
                var actualExt = fhRoom.BoundaryEdges[i].IsExteriorWall;
                if (actualExt) extCount++;

                await Assert.That(actualExt).IsEqualTo(isSouthOrEast)
                    .Because("Edge #" + i + " mid=(" + midX.ToString("F0", CultureInfo.InvariantCulture) + "," +
                             midY.ToString("F0", CultureInfo.InvariantCulture) + "), boundsX=[" +
                             minX.ToString("F0", CultureInfo.InvariantCulture) + ".." + maxX.ToString("F0", CultureInfo.InvariantCulture) +
                             "], boundsY=[" + minY.ToString("F0", CultureInfo.InvariantCulture) + ".." +
                             maxY.ToString("F0", CultureInfo.InvariantCulture) + "]");
            }
            await Assert.That(extCount).IsEqualTo(2);
        }
    }

    /// <summary>
    /// Проверяет целевой профиль v3.2 (<see cref="FhSBendProfile.DualElbow"/>) на реальной квартире:
    /// ядро отдаёт <c>DualElbow3d</c> в вертикальных переходах, а билдер собирает всю систему с 0 S-уток, 0 FlexPipe и 0 ошибок.
    /// </summary>
    [Test]
    public async Task RealApartment_DualElbowV32Profile_ProvidesDualElbow3dAndBuildsCleanly()
    {
        var baseGraph = FloorHeatingJsonSerializer.DeserializeFloorGraph(LoadFixture(RealHouseFixtureName));
        var graph = baseGraph with
        {
            Mode = FhFloorRoutingMode.DualLayerSubSlab,
            SBendProfile = FhSBendProfile.DualElbow,
            Rooms = baseGraph.Rooms
                .Select(r => r with { Params = r.Params with { SBendProfile = FhSBendProfile.DualElbow } })
                .ToList()
        };

        var ok = NativeFloorHeatingBridge.TryPrepareRevitFloor(graph, out var floorPlan, out _, out var err);
        await Assert.That(ok).IsTrue().Because("TryPrepareRevitFloor failed: " + (err ?? "null"));
        await Assert.That(floorPlan).IsNotNull();

        var totalTransitions = floorPlan!.Circuits.Sum(c => c.Transitions.Count);
        var withDualElbow3d = floorPlan.Circuits.SelectMany(c => c.Transitions).Count(t => t.DualElbow3d is not null);
        await Assert.That(totalTransitions).IsGreaterThan(0);
        await Assert.That(withDualElbow3d).IsEqualTo(totalTransitions);

        var res = Builder.BuildFloorPlan(Doc, floorPlan, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            ElevationOffsetMm = 50.0,
            UTurnFamilyName = FloorHeatingEmbeddedFamilies.UTurnFamilyName,
            CreateElbows = true,
            RequireFullyRigidBuild = false,
            SpecialBendMode = FhSpecialBendMode.UTurnFamily,
            GenerationTag = "SC.FH.V32.REAL"
        });

        var hardIssues = res.Circuits
            .SelectMany(c => c.Issues)
            .Where(i => i.Kind is FhBuildIssueKind.PipeCreationFailed
                or FhBuildIssueKind.ElbowCreationFailed
                or FhBuildIssueKind.ConnectorNotAligned
                or FhBuildIssueKind.FittingPlacementFailed)
            .ToList();
        var diag = "pipes=" + res.TotalPipesCreated + " elbows=" + res.TotalElbowsCreated +
                   " uturns=" + res.TotalUTurnsCreated +
                   " hard=[" + string.Join("; ", hardIssues.Take(10).Select(x => x.Kind + ":" + x.Message)) + "]";

        using (Assert.Multiple())
        {
            await Assert.That(res.Success).IsTrue().Because(diag);
            await Assert.That(res.TotalPipesCreated).IsGreaterThan(50).Because(diag);
            await Assert.That(res.TotalElbowsCreated).IsGreaterThan(100).Because(diag);
            await Assert.That(hardIssues.Count).IsEqualTo(0).Because(diag);
            await Assert.That(CountFlexPipes(Doc)).IsEqualTo(0).Because(diag);
        }
    }

    /// <summary>Назначает встроенное семейство отвода в правила трассировки первого доступного <see cref="PipeType"/>.</summary>
    private void AssignEmbeddedElbowToFirstPipeType()
    {
        PipeType? pt = null;
        using (var col = new FilteredElementCollector(Doc).OfClass(typeof(PipeType)))
            pt = col.FirstElement() as PipeType;
        var elbowSymId = Provider.FindFittingSymbolId(Doc, FloorHeatingEmbeddedFamilies.ElbowFamilyName);
        if (pt is not null && elbowSymId is not null)
            Provider.TryAssignElbowRoutingRule(Doc, pt.Id, elbowSymId, "SmartCon V32 Test");
    }

    /// <summary>Создаёт стену указанного типа между двумя точками плана в миллиметрах.</summary>
    private static void CreateTypedWall(
        Document doc,
        ElementId levelId,
        ElementId wallTypeId,
        double x1Mm,
        double y1Mm,
        double x2Mm,
        double y2Mm,
        double heightFt)
    {
        var p1 = new XYZ(FloorHeatingRevitPlanBuilder.MmToFeet(x1Mm), FloorHeatingRevitPlanBuilder.MmToFeet(y1Mm), 0.0);
        var p2 = new XYZ(FloorHeatingRevitPlanBuilder.MmToFeet(x2Mm), FloorHeatingRevitPlanBuilder.MmToFeet(y2Mm), 0.0);
        Wall.Create(doc, Line.CreateBound(p1, p2), wallTypeId, levelId, heightFt, 0.0, flip: false, structural: false);
    }

    /// <summary>Извлекает из документа все экземпляры фитингов (<see cref="FamilyInstance"/>) по списку созданных ID.</summary>
    private static List<FamilyInstance> FindCreatedFittings(Document doc, IReadOnlyList<long> ids)
    {
        var list = new List<FamilyInstance>();
        for (var i = 0; i < ids.Count; i++)
        {
            if (doc.GetElement(ElementIdCompat.Create(ids[i])) is FamilyInstance fi)
                list.Add(fi);
        }
        return list;
    }

    /// <summary>Возвращает общее количество элементов <see cref="FlexPipe"/> в документе (должно быть строго 0).</summary>
    private static int CountFlexPipes(Document doc)
    {
        using var col = new FilteredElementCollector(doc).OfClass(typeof(FlexPipe));
        return col.GetElementCount();
    }

    /// <summary>Подсчитывает количество соединённых трубопроводных коннекторов на фитинге.</summary>
    private static int CountConnectedPipingEnds(FamilyInstance fitting)
    {
        var count = 0;
        var cm = fitting.MEPModel?.ConnectorManager;
        if (cm is null) return 0;
        foreach (Connector c in cm.Connectors)
        {
            if (c.ConnectorType == ConnectorType.Curve || c.Domain != Domain.DomainPiping) continue;
            if (c.IsConnected) count++;
        }
        return count;
    }

    /// <summary>Загружает JSON-фикстуру этажа из выходного каталога <c>FloorHeating/Fixtures</c>.</summary>
    private static string LoadFixture(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "FloorHeating", "Fixtures", fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("Фикстура не найдена: " + path, path);
        return File.ReadAllText(path);
    }
}
