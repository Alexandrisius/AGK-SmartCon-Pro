using System.Globalization;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Nice3point.TUnit.Revit;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.IntegrationTests.Support;
using SmartCon.Revit.FloorHeating;
using SmartCon.Revit.Transactions;

namespace SmartCon.IntegrationTests.FloorHeating;

/// <summary>
/// Интеграционные тесты встроенных ADSK-семейств тёплого пола
/// (<c>ADSK_Пресс-фитинг ПЭ_Поворот без фиксатора.rfa</c> и <c>ADSK_Пресс-фитинг ПЭ_Калач.rfa</c>)
/// коннектор-к-коннектору внутри реального Revit API.
/// </summary>
public sealed class FloorHeatingAdskFittingTests : RevitApiTest
{
    private const string RfaDir = @"C:\Users\klim9\Yandex.Disk\02_Work\#Resources\Revit\04_Семейства\99_ADSK\Соединительные детали трубопроводов\Полиэтилен (пресс-фитинги)";
    private const string UTurnFamilyName = "ADSK_Пресс-фитинг ПЭ_Калач";

    private Document? _document;
    private RevitTransactionService? _transactions;
    private RevitFloorHeatingLayoutBuilder? _builder;

    private Document Doc => _document!;
    private RevitTransactionService Tx => _transactions!;
    private RevitFloorHeatingLayoutBuilder Builder => _builder!;

    [Before(Test)]
    public void SeedDocument()
    {
        _document = Application.NewProjectDocument(UnitSystem.Metric);
        if (!ModelSeed.HasPipeTypes(Doc))
            Skip.Test("В шаблоне нет PipeType/PipingSystemType.");

        _transactions = new RevitTransactionService(new StubRevitContext(Doc));
        _builder = new RevitFloorHeatingLayoutBuilder(_transactions);
        _transactions.RunInTransaction(Doc, "Ensure level", doc =>
        {
            using var levels = new FilteredElementCollector(doc).OfClass(typeof(Level));
            if (levels.GetElementCount() == 0)
                ModelSeed.CreateLevel(doc, 0.0);
        });
    }

    [After(Test)]
    public void CloseDocument() => _document?.Close(false);

    [Test]
    public async Task AdskElbow_Consecutive34DegShortBridge61mm_CreatesBothElbows()
    {
        var provider = new RevitFloorHeatingFamilyProvider(Tx);
        FloorHeatingEmbeddedFamilies.EnsureAllLoaded(Doc, provider);

        PipeType? pt = null;
        using (var col = new FilteredElementCollector(Doc).OfClass(typeof(PipeType)))
            pt = col.FirstElement() as PipeType;
        var elbowSymId = provider.FindFittingSymbolId(Doc, FloorHeatingEmbeddedFamilies.ElbowFamilyName);
        if (pt is not null && elbowSymId is not null)
            provider.TryAssignElbowRoutingRule(Doc, pt.Id, elbowSymId, "Test 34deg");

        var ang = 34.1 * System.Math.PI / 180.0;
        var r = 80.0;
        var tang = r * System.Math.Tan(ang * 0.5);
        var p0 = new FhPoint(0.0, 9000.0);
        var p1 = new FhPoint(500.0, 9000.0);
        var p2 = new FhPoint(p1.X + 61.0 * System.Math.Cos(ang), p1.Y + 61.0 * System.Math.Sin(ang));
        var p3 = new FhPoint(p2.X + 500.0, p2.Y);
        var arc1Center = new FhPoint(p1.X - tang, p1.Y + r);
        var arc1Start = new FhPoint(arc1Center.X, p1.Y);
        var arc1End = new FhPoint(arc1Center.X + r * System.Math.Sin(ang), arc1Center.Y - r * System.Math.Cos(ang));
        var arc2Center = new FhPoint(p2.X + tang, p2.Y - r);
        var arc2Start = new FhPoint(arc2Center.X - r * System.Math.Sin(ang), arc2Center.Y + r * System.Math.Cos(ang));
        var arc2End = new FhPoint(arc2Center.X, p2.Y);

        var prims = new FhPathPrimitive[]
        {
            new FhLineSegment(p0, arc1Start, FhBranchRole.LoopReturn),
            new FhCircularArc(arc1Center, r, -System.Math.PI * 0.5, ang, FhBranchRole.LoopReturn),
            new FhLineSegment(arc1End, arc2Start, FhBranchRole.LoopReturn),
            new FhCircularArc(arc2Center, r, System.Math.PI * 0.5 + ang, -ang, FhBranchRole.LoopReturn),
            new FhLineSegment(arc2End, p3, FhBranchRole.LoopReturn)
        };
        var circuit = new FhCircuitLayout(0, "Z", prims, p0, p3, 1100.0, 0.0, 0.0);
        var rigid = new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true };
        var plan = new FhRevitFloorPlan(
            Circuits: [new FhRevitFloorCircuit("Z", 0, 0, 1, 16.0, [new FhRevitFloorRun(0.0, circuit)], Array.Empty<FhRevitFloorTransition>()) { CollectorId = "C1" }],
            Horizontal: rigid,
            Vertical: rigid);

        var res = Builder.BuildFloorPlan(Doc, plan, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            CreateElbows = true,
            RequireFullyRigidBuild = true,
            SpecialBendMode = FhSpecialBendMode.UTurnFamily,
            GenerationTag = "SC.FH.ADSK.Elbow34"
        });

        var elbowFails = res.Circuits[0].Issues.Where(i => i.Kind == FhBuildIssueKind.ElbowCreationFailed).ToList();
        var planDbg = FloorHeatingRevitPlanBuilder.BuildCircuitPlan(circuit, new FhBuildOptions { PipeDiameterMm = 16.0, CreateElbows = true, SpecialBendMode = FhSpecialBendMode.UTurnFamily });
        var dbg = "segs=" + string.Join("|", planDbg.Segments.Select(s => "#" + s.SequenceIndex + ":L=" + s.LengthMm.ToString("F1", CultureInfo.InvariantCulture) + ":(" + s.StartMm.X.ToString("F1", CultureInfo.InvariantCulture) + "," + s.StartMm.Y.ToString("F1", CultureInfo.InvariantCulture) + ")->(" + s.EndMm.X.ToString("F1", CultureInfo.InvariantCulture) + "," + s.EndMm.Y.ToString("F1", CultureInfo.InvariantCulture) + ")")) +
                  " hints=" + string.Join("|", planDbg.ElbowHints.Select(h => "(" + h.FirstSegmentIndex + "->" + h.SecondSegmentIndex + ",R=" + h.TargetRadiusMm + ",ang=" + h.TurnAngleDeg.ToString("F1", CultureInfo.InvariantCulture) + ")")) +
                  " issues=" + string.Join("; ", elbowFails.Select(e => e.Message));
        await Assert.That(res.TotalElbowsCreated).IsEqualTo(2).Because(dbg);
        await Assert.That(elbowFails.Count).IsEqualTo(0);
    }

    [Test]
    public async Task EmbeddedFamilies_LoadFromAssemblyResources_WithoutExternalPaths()
    {
        var provider = new RevitFloorHeatingFamilyProvider(Tx);
        var summary = FloorHeatingEmbeddedFamilies.EnsureAllLoaded(Doc, provider);

        await Assert.That(summary.ElbowFamilyId).IsNotNull();
        await Assert.That(summary.UTurnFamilyId).IsNotNull();
        await Assert.That(summary.MarkerFamilyId).IsNotNull();

        // Повторный вызов идемпотентен и возвращает те же уже загруженные семейства.
        var second = FloorHeatingEmbeddedFamilies.EnsureAllLoaded(Doc, provider);
        await Assert.That(second.ElbowFamilyId!.GetValue()).IsEqualTo(summary.ElbowFamilyId!.GetValue());
        await Assert.That(second.UTurnFamilyId!.GetValue()).IsEqualTo(summary.UTurnFamilyId!.GetValue());
        await Assert.That(second.MarkerFamilyId!.GetValue()).IsEqualTo(summary.MarkerFamilyId!.GetValue());
    }

    [Test]
    public async Task AdskUTurn_AllFourDirectionsAndBothWindings_ConnectsBothPorts()
    {
        var rfaPath = Path.Combine(RfaDir, UTurnFamilyName + ".rfa");
        if (!File.Exists(rfaPath))
            Skip.Test("Файл семейства не найден: " + rfaPath);

        LoadFamily(rfaPath);

        var anglesDeg = new[] { 0.0, 90.0, 180.0, -90.0 };
        var pitchMm = 200.0;
        var casesChecked = 0;

        foreach (var deg in anglesDeg)
        {
            foreach (var flipped in new[] { false, true })
            {
                var rad = deg * System.Math.PI / 180.0;
                var fwd = new FhPoint(System.Math.Cos(rad), System.Math.Sin(rad));
                var left = new FhPoint(-fwd.Y, fwd.X);
                var sign = flipped ? 1.0 : -1.0; // flipped: PortOut слева (+left), normal: PortOut справа (-left)
                var center = new FhPoint(casesChecked * 2000.0, 0.0);
                var portIn = new FhPoint(center.X - sign * left.X * pitchMm * 0.5, center.Y - sign * left.Y * pitchMm * 0.5);
                var portOut = new FhPoint(center.X + sign * left.X * pitchMm * 0.5, center.Y + sign * left.Y * pitchMm * 0.5);
                var inStart = new FhPoint(portIn.X - fwd.X * 600.0, portIn.Y - fwd.Y * 600.0);
                var outEnd = new FhPoint(portOut.X - fwd.X * 600.0, portOut.Y - fwd.Y * 600.0);

                var prims = new FhPathPrimitive[]
                {
                    new FhLineSegment(inStart, portIn, FhBranchRole.CenterTurn),
                    new FhCircularArc(center, pitchMm * 0.5, 0.0, flipped ? System.Math.PI : -System.Math.PI, FhBranchRole.CenterTurn, true),
                    new FhLineSegment(portOut, outEnd, FhBranchRole.LoopReturn)
                };
                var slot = new FhUTurnSlot(
                    SlotIndex: 0,
                    Kind: FhUTurnSlotKind.Twin90Bridge,
                    StartPrimitiveIndex: 1,
                    EndPrimitiveIndex: 1,
                    PortIn: portIn,
                    PortOut: portOut,
                    InsertPoint: center,
                    ForwardDir: fwd,
                    RotationRad: rad,
                    SpanMm: pitchMm,
                    NominalPitchMm: 200,
                    DepthMm: pitchMm * 0.5,
                    BendRadiusMm: pitchMm * 0.5,
                    AnalyticalLengthMm: System.Math.PI * pitchMm * 0.5,
                    IsCoplanarPorts: true,
                    IsCenterTurn: true);
                var circuit = new FhCircuitLayout(0, "Z", prims, inStart, outEnd, 1500.0, 0.0, 0.0)
                {
                    UTurnSlots = [slot]
                };
                var rigidReport = new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true };
                var plan = new FhRevitFloorPlan(
                    Circuits: [new FhRevitFloorCircuit("Z", 0, 0, 1, 16.0, [new FhRevitFloorRun(0.0, circuit)], Array.Empty<FhRevitFloorTransition>()) { CollectorId = "C1" }],
                    Horizontal: rigidReport,
                    Vertical: null);

                var res = Builder.BuildFloorPlan(Doc, plan, new FhBuildOptions
                {
                    PipeDiameterMm = 16.0,
                    UTurnFamilyName = UTurnFamilyName,
                    CreateElbows = false,
                    RequireFullyRigidBuild = true,
                    SpecialBendMode = FhSpecialBendMode.UTurnFamily,
                    GenerationTag = "SC.FH.ADSK.U." + casesChecked.ToString(CultureInfo.InvariantCulture)
                });

                var fitting = FindSingleFitting(Doc, res);
                var connectedCount = CountConnectedPipingEnds(fitting);
                await Assert.That(res.TotalUTurnsCreated).IsEqualTo(1);
                await Assert.That(connectedCount).IsEqualTo(2);
                casesChecked++;
            }
        }

        await Assert.That(casesChecked).IsEqualTo(8);
    }

    private void LoadFamily(string path)
    {
        Family? loaded = null;
        Tx.RunInTransaction(Doc, "Load ADSK family", d => { d.LoadFamily(path, out loaded); });
        if (loaded is null) throw new InvalidOperationException("Не удалось загрузить семейство: " + path);
    }

    private static FamilyInstance FindSingleFitting(Document doc, FhLayoutBuildResult res)
    {
        var ids = res.Circuits[0].CreatedElementIds;
        var diag = new List<string>();
        foreach (var id in ids)
        {
            var elem = doc.GetElement(ElementIdCompat.Create(id));
            if (elem is FamilyInstance fi)
                return fi;
            diag.Add(id + ":" + (elem?.GetType().Name ?? "NULL"));
        }
        using var allFi = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_PipeFitting).WhereElementIsNotElementType();
        var fiList = string.Join(",", allFi.Select(e => e.Id.GetValue() + ":" + e.Name));
        throw new InvalidOperationException(
            "В результате сборки не найден FamilyInstance. pipes=" + res.TotalPipesCreated +
            " uturns=" + res.TotalUTurnsCreated +
            " issues=[" + string.Join("; ", res.Circuits[0].Issues.Select(i => i.Kind + ":" + i.Message)) + "]" +
            " created=[" + string.Join(",", diag) + "] docFittings=[" + fiList + "]");
    }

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
}
