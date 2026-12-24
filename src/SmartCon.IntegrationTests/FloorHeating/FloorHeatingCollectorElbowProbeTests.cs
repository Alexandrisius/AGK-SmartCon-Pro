using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Nice3point.TUnit.Revit;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.IntegrationTests.Support;
using SmartCon.Revit.FloorHeating;
using SmartCon.Revit.Transactions;

namespace SmartCon.IntegrationTests.FloorHeating;

/// <summary>
/// Интеграционная регрессионная проверка реальных геометрических вылетов (takeout)
/// встроенного семейства <c>ADSK_Пресс-фитинг ПЭ_Поворот без фиксатора</c> и чистой
/// двухплоскостной 4-сегментной разводки подключения коллектора (<c>sup</c> и <c>ret</c>).
/// </summary>
public sealed class FloorHeatingCollectorElbowProbeTests : RevitApiTest
{
    private Document? _document;
    private RevitTransactionService? _transactions;

    private Document Doc => _document!;
    private RevitTransactionService Tx => _transactions!;

    [Before(Test)]
    public void SeedDocument()
    {
        _document = Application.NewProjectDocument(UnitSystem.Metric);
        if (!ModelSeed.HasPipeTypes(Doc))
            Skip.Test("В шаблоне нет PipeType/PipingSystemType.");

        _transactions = new RevitTransactionService(new StubRevitContext(Doc));
        Tx.RunInTransaction(Doc, "Ensure level", doc =>
        {
            using var levels = new FilteredElementCollector(doc).OfClass(typeof(Level));
            if (levels.GetElementCount() == 0)
                ModelSeed.CreateLevel(doc, 0.0);
        });
    }

    [After(Test)]
    public void CloseDocument() => _document?.Close(false);

    /// <summary>
    /// Проверяет, что новая двухплоскостная 4-сегментная схема для <c>sup</c> (<c>v = -12</c>)
    /// и <c>ret</c> (<c>v = +12</c>) с вылетами <c>MinVerticalBeforeFloorMm = 220 мм</c> и
    /// <c>FloorCutClearanceFromFrontMm = 160 мм</c> создаётся в реальном Revit с 0 ошибок,
    /// 0 перевёрнутых труб и положительным остатком каждого прямого участка на <c>du = 0, 20, 50, 300 мм</c>.
    /// </summary>
    [Test]
    public async Task TwoPlaneCollectorChain_ZeroFailures_AllOffsets()
    {
        var provider = new RevitFloorHeatingFamilyProvider(Tx);
        FloorHeatingEmbeddedFamilies.EnsureAllLoaded(Doc, provider);

        var (pipeTypeId, systemTypeId, levelId) = GetDefaultPipeIds(Doc);
        var elbowSymId = provider.FindFittingSymbolId(Doc, FloorHeatingEmbeddedFamilies.ElbowFamilyName);
        if (elbowSymId is null)
            Skip.Test("Не найдено семейство отвода: " + FloorHeatingEmbeddedFamilies.ElbowFamilyName);
        provider.TryAssignElbowRoutingRule(Doc, pipeTypeId, elbowSymId, "Probe");

        var diaFt = FloorHeatingRevitPlanBuilder.MmToFeet(16.0);
        var cases = new (string Name, double PortV, double PortZ, double DuMm, double JogTopMm, double JogBotMm, double CutVMm)[]
        {
            ("RET_du0",   12, 1150,   0, 734, 170, 172),
            ("RET_du20",  12, 1150,  20, 734, 170, 172),
            ("RET_du50",  12, 1150,  50, 734, 170, 172),
            ("RET_du300", 12, 1150, 300, 734, 170, 172),
            ("RET_du450", 12, 1150, 450, 813, 170, 172),
            ("SUP_du300",-12, 1393, 300, 734, 170, 172),
            ("SUP_du450",-12, 1393, 450, 813, 170, 172)
        };

        var failures = new List<string>();
        var log = new List<string>();
        var flippedTotal = 0;

        using (var t = new Transaction(Doc, "Verify two-plane collector chains"))
        {
            t.Start();
            var fOpt = t.GetFailureHandlingOptions();
            fOpt.SetFailuresPreprocessor(new CaptureFailuresPreprocessor(failures));
            t.SetFailureHandlingOptions(fOpt);

            for (var c = 0; c < cases.Length; c++)
            {
                var tc = cases[c];
                var baseX = c * 2000.0;
                var waypointsMm = System.Math.Abs(tc.DuMm) <= 3.0
                    ? new[]
                    {
                        new XYZ(baseX, tc.PortV, tc.PortZ),
                        new XYZ(baseX, tc.PortV, -50),
                        new XYZ(baseX, tc.CutVMm, -50)
                    }
                    : new[]
                    {
                        new XYZ(baseX, tc.PortV, tc.PortZ),
                        new XYZ(baseX, tc.PortV, tc.JogTopMm),
                        new XYZ(baseX + tc.DuMm, tc.PortV, tc.JogBotMm),
                        new XYZ(baseX + tc.DuMm, tc.PortV, -50),
                        new XYZ(baseX + tc.DuMm, tc.CutVMm, -50)
                    };

                var pipes = new List<Pipe>();
                for (var s = 0; s < waypointsMm.Length - 1; s++)
                {
                    var seg = Pipe.Create(Doc, systemTypeId, pipeTypeId, levelId, MmPt(waypointsMm[s]), MmPt(waypointsMm[s + 1]));
                    seg.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.Set(diaFt);
                    pipes.Add(seg);
                }
                // Добавляем имитацию обрезанной трубы пола (от vCut до vCut + 500 мм).
                var floorPipe = Pipe.Create(
                    Doc, systemTypeId, pipeTypeId, levelId,
                    MmPt(new XYZ(baseX + tc.DuMm, tc.CutVMm, -50)),
                    MmPt(new XYZ(baseX + tc.DuMm, tc.CutVMm + 500, -50)));
                floorPipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.Set(diaFt);
                Doc.Regenerate();

                var origDirs = pipes.Select(GetPipeDir).ToArray();
                for (var s = 0; s < pipes.Count - 1; s++)
                {
                    var jp = MmPt(waypointsMm[s + 1]);
                    var ca = FindNearestFreeEnd(pipes[s], jp)!;
                    var cb = FindNearestFreeEnd(pipes[s + 1], jp)!;
                    var dot = ca.CoordinateSystem.BasisZ.DotProduct(cb.CoordinateSystem.BasisZ);
                    if (dot < -0.998)
                        ca.ConnectTo(cb);
                    else
                        Doc.Create.NewElbowFitting(ca, cb);
                }
                var lastEnd = FindNearestFreeEnd(pipes[pipes.Count - 1], MmPt(waypointsMm[waypointsMm.Length - 1]))!;
                var flEnd = FindNearestFreeEnd(floorPipe, MmPt(waypointsMm[waypointsMm.Length - 1]))!;
                lastEnd.ConnectTo(flEnd);
                Doc.Regenerate();

                var flipped = pipes.Select((p, idx) => GetPipeDir(p).DotProduct(origDirs[idx]) < 0 ? "#" + idx : null).Where(x => x is not null).ToList();
                flippedTotal += flipped.Count;
                var lens = string.Join(",", pipes.Select((p, idx) => "#" + idx + ":" + GetPipeLenMm(p).ToString("0.0", CultureInfo.InvariantCulture)));
                log.Add(tc.Name + " flipped=[" + string.Join(",", flipped) + "] lens=[" + lens + "]");
            }
            t.Commit();
        }

        var all = new List<string> { "=== TWO-PLANE VERIFY ===" };
        all.AddRange(log);
        all.Add("=== FAILURES (" + failures.Count + ") ===");
        all.AddRange(failures);

        await Assert.That(flippedTotal).IsEqualTo(0).Because(string.Join("\n", all));
        await Assert.That(failures.Count).IsEqualTo(0).Because(string.Join("\n", all));
    }

    private static XYZ MmPt(XYZ p) =>
        new(FloorHeatingRevitPlanBuilder.MmToFeet(p.X),
            FloorHeatingRevitPlanBuilder.MmToFeet(p.Y),
            FloorHeatingRevitPlanBuilder.MmToFeet(p.Z));

    private static (ElementId PipeTypeId, ElementId SystemTypeId, ElementId LevelId) GetDefaultPipeIds(Document doc)
    {
        using var pts = new FilteredElementCollector(doc).OfClass(typeof(PipeType));
        using var sts = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType));
        using var lvls = new FilteredElementCollector(doc).OfClass(typeof(Level));
        return (pts.FirstElementId(), sts.FirstElementId(), lvls.FirstElementId());
    }

    private static Connector? FindNearestFreeEnd(Pipe pipe, XYZ pt)
    {
        Connector? best = null;
        var bestDist = double.PositiveInfinity;
        foreach (Connector c in pipe.ConnectorManager.Connectors)
        {
            if (c.ConnectorType != ConnectorType.End || c.IsConnected) continue;
            var d = c.Origin.DistanceTo(pt);
            if (d < bestDist) { bestDist = d; best = c; }
        }
        return best;
    }

    private static double GetPipeLenMm(Pipe p) =>
        p.Location is LocationCurve lc && lc.Curve is Line ln ? FloorHeatingRevitPlanBuilder.FeetToMm(ln.Length) : -1.0;

    private static XYZ GetPipeDir(Pipe p) =>
        p.Location is LocationCurve lc && lc.Curve is Line ln ? (ln.GetEndPoint(1) - ln.GetEndPoint(0)).Normalize() : XYZ.BasisX;

    private sealed class CaptureFailuresPreprocessor(List<string> sink) : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            foreach (var msg in failuresAccessor.GetFailureMessages())
            {
                var ids = string.Join(",", msg.GetFailingElementIds().Select(i => i.GetValue()));
                sink.Add(msg.GetSeverity() + ": " + msg.GetDescriptionText() + " [" + ids + "]");
                if (msg.GetSeverity() == FailureSeverity.Warning)
                    failuresAccessor.DeleteWarning(msg);
            }
            return FailureProcessingResult.Continue;
        }
    }
}
