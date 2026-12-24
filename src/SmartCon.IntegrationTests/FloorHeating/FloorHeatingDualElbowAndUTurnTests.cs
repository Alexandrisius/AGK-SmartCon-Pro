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
/// Интеграционные тесты в реальном Revit API для полного отказа от семейства S-утки
/// в пользу сборки <c>Pipe → Elbow(R≈80 мм) → Pipe(≥20 мм) → Elbow(R≈80 мм) → Pipe</c>
/// (как на горизонтальных участках, так и на 3D-вертикальных подъёмах),
/// а также проверка параметрического калача на нетиповых ширинах <c>B = 125 / 175 / 225 мм</c>
/// и полный прогон реальной квартиры <c>user_apt_CollectorInCorridor.json</c>.
/// </summary>
public sealed class FloorHeatingDualElbowAndUTurnTests : RevitApiTest
{
    private const string RealHouseFixtureName = "user_apt_CollectorInCorridor.json";

    private Document? _document;
    private RevitTransactionService? _transactions;
    private RevitFloorHeatingLayoutBuilder? _builder;
    private RevitFloorHeatingFamilyProvider? _provider;

    private Document Doc => _document!;
    private RevitTransactionService Tx => _transactions!;
    private RevitFloorHeatingLayoutBuilder Builder => _builder!;
    private RevitFloorHeatingFamilyProvider Provider => _provider!;

    [Before(Test)]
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
            if (levels.GetElementCount() == 0)
                ModelSeed.CreateLevel(doc, 0.0);
        });

        FloorHeatingEmbeddedFamilies.EnsureAllLoaded(Doc, Provider);
        AssignEmbeddedElbowToFirstPipeType();
    }

    [After(Test)]
    public void CloseDocument() => _document?.Close(false);

    /// <summary>
    /// Проверяет 3D-вертикальные переходы через 2 штатных отвода + наклонную трубу по всем 4 направлениям
    /// на подъём и спуск (8 кейсов, H = 100 мм, L = 148.32 мм из SmoothMinRadius): 0 S-уток, 2 отвода,
    /// 3 трубы, все коннекторы соединены, реальный осевой радиус Z ≈ 79 мм.
    /// </summary>
    [Test]
    public async Task VerticalDualElbow_AllFourDirections_RiseAndDrop_ConnectsBothElbowsWithoutSBend()
    {
        var anglesDeg = new[] { 0.0, 90.0, 180.0, -90.0 };
        var lMm = System.Math.Sqrt(4.0 * 80.0 * 100.0 - 100.0 * 100.0); // 148.324 мм
        var idx = 0;

        foreach (var deg in anglesDeg)
        {
            foreach (var isRise in new[] { true, false })
            {
                var rad = deg * System.Math.PI / 180.0;
                var fwd = new FhPoint(System.Math.Cos(rad), System.Math.Sin(rad));
                var originXY = new FhPoint(idx * 2500.0, 2000.0);
                var run0Z = isRise ? -100.0 : 0.0;
                var run1Z = isRise ? 0.0 : -100.0;
                var pInStart = new FhPoint(originXY.X - fwd.X * 600.0, originXY.Y - fwd.Y * 600.0);
                var pOutStart = new FhPoint(originXY.X + fwd.X * lMm, originXY.Y + fwd.Y * lMm);
                var pOutEnd = new FhPoint(pOutStart.X + fwd.X * 600.0, pOutStart.Y + fwd.Y * 600.0);

                var c0 = new FhCircuitLayout(0, "Z", [new FhLineSegment(pInStart, originXY, FhBranchRole.TransitSupply)], pInStart, originXY, 600.0, 0.0, 0.0);
                var c1 = new FhCircuitLayout(0, "Z", [new FhLineSegment(pOutStart, pOutEnd, FhBranchRole.LoopSupply)], pOutStart, pOutEnd, 600.0, 0.0, 0.0);
                var slot = new FhSBendSlot(
                    SlotIndex: 0, StartPrimitiveIndex: 0, EndPrimitiveIndex: 0,
                    PortIn: new FhPoint(0.0, run0Z), PortOut: new FhPoint(lMm, run1Z),
                    InsertPoint: new FhPoint(lMm * 0.5, -50.0), ForwardDir: new FhPoint(1.0, 0.0),
                    RotationRad: 0.0, AxialLengthMm: lMm, LateralOffsetMm: 100.0, NominalOffsetMm: 100,
                    OffsetSign: isRise ? 1 : -1, BendRadiusMm: 80.0, ArcSweepDeg: 68.0, AnalyticalLengthMm: 190.0, HasStraightPipes: true);
                var rigid = new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true };
                var plan = new FhRevitFloorPlan(
                    Circuits:
                    [
                        new FhRevitFloorCircuit(
                            "Z", idx, 0, 1, 16.0,
                            [new FhRevitFloorRun(run0Z, c0), new FhRevitFloorRun(run1Z, c1)],
                            [new FhRevitFloorTransition(0, originXY, fwd, slot)])
                        { CollectorId = "C1" }
                    ],
                    Horizontal: rigid,
                    Vertical: rigid);

                var res = Builder.BuildFloorPlan(Doc, plan, new FhBuildOptions
                {
                    PipeDiameterMm = 16.0,
                    ElevationOffsetMm = 50.0,
                    UTurnFamilyName = FloorHeatingEmbeddedFamilies.UTurnFamilyName,
                    CreateElbows = true,
                    RequireFullyRigidBuild = true,
                    SpecialBendMode = FhSpecialBendMode.UTurnFamily,
                    GenerationTag = "SC.FH.VDE." + idx.ToString(CultureInfo.InvariantCulture)
                });

                var issuesStr = string.Join("; ", res.Circuits[0].Issues.Select(i => i.Kind + ":" + i.Message));
                var fittings = FindCreatedFittings(Doc, res.Circuits[0].CreatedElementIds);
                var diag = "deg=" + deg + " isRise=" + isRise + " issues=[" + issuesStr + "]";

                using (Assert.Multiple())
                {
                    await Assert.That(res.TotalPipesCreated).IsEqualTo(3).Because(diag);
                    await Assert.That(res.TotalElbowsCreated).IsEqualTo(2).Because(diag);
                    await Assert.That(fittings.Count).IsEqualTo(2).Because(diag);
                    foreach (var fi in fittings)
                    {
                        await Assert.That(CountConnectedPipingEnds(fi)).IsEqualTo(2).Because(diag);
                        var zParam = fi.LookupParameter("Z");
                        if (zParam is not null && zParam.StorageType == StorageType.Double)
                        {
                            var zMm = FloorHeatingRevitPlanBuilder.FeetToMm(zParam.AsDouble());
                            await Assert.That(zMm).IsGreaterThan(75.0).Because(diag + " Z=" + zMm.ToString("F1", CultureInfo.InvariantCulture));
                            await Assert.That(zMm).IsLessThan(83.0).Because(diag + " Z=" + zMm.ToString("F1", CultureInfo.InvariantCulture));
                        }
                    }
                }
                idx++;
            }
        }
    }

    /// <summary>
    /// Проверяет горизонтальные S-слоты SmoothMinRadius (B=50/116.2, B=100/148.3, B=150/159.7, B=50/600, B=300/600):
    /// 0 S-уток, ровно 2 подключённых отвода на каждый слот, 0 ошибок создания отводов.
    /// </summary>
    [Test]
    public async Task HorizontalDualElbow_RealSmoothSlots_CreatesZeroSBendsAndConnectsAllElbows()
    {
        var cases = new (double B, double L, int Sign)[]
        {
            (50.0, 116.19, 1),
            (100.0, 148.32, -1),
            (150.0, 159.69, 1),
            (50.0, 600.0, -1),
            (300.0, 600.0, 1)
        };

        for (var i = 0; i < cases.Length; i++)
        {
            var (b, l, sign) = cases[i];
            var baseY = i * 1500.0;
            var pIn = new FhPoint(500.0, baseY);
            var pOut = new FhPoint(500.0 + l, baseY + sign * b);
            var inStart = new FhPoint(0.0, baseY);
            var outEnd = new FhPoint(500.0 + l + 500.0, baseY + sign * b);

            var prims = new FhPathPrimitive[]
            {
                new FhLineSegment(inStart, pIn, FhBranchRole.LoopSupply),
                new FhLineSegment(pIn, pOut, FhBranchRole.LoopSupply),
                new FhLineSegment(pOut, outEnd, FhBranchRole.LoopSupply)
            };
            var slot = new FhSBendSlot(
                SlotIndex: 0, StartPrimitiveIndex: 1, EndPrimitiveIndex: 1,
                PortIn: pIn, PortOut: pOut, InsertPoint: new FhPoint(500.0 + l * 0.5, baseY + sign * b * 0.5),
                ForwardDir: new FhPoint(1.0, 0.0), RotationRad: 0.0,
                AxialLengthMm: l, LateralOffsetMm: b, NominalOffsetMm: (int)b, OffsetSign: sign,
                BendRadiusMm: 80.0, ArcSweepDeg: 60.0, AnalyticalLengthMm: l + 20.0, HasStraightPipes: true);
            var circuit = new FhCircuitLayout(i, "Z", prims, inStart, outEnd, 1500.0, 0.0, 0.0) { SBendSlots = [slot] };
            var rigid = new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true };
            var plan = new FhRevitFloorPlan(
                Circuits: [new FhRevitFloorCircuit("Z", i, 0, 1, 16.0, [new FhRevitFloorRun(0.0, circuit)], Array.Empty<FhRevitFloorTransition>()) { CollectorId = "C1" }],
                Horizontal: rigid,
                Vertical: null);

            var res = Builder.BuildFloorPlan(Doc, plan, new FhBuildOptions
            {
                PipeDiameterMm = 16.0,
                UTurnFamilyName = FloorHeatingEmbeddedFamilies.UTurnFamilyName,
                CreateElbows = true,
                RequireFullyRigidBuild = true,
                SpecialBendMode = FhSpecialBendMode.UTurnFamily,
                GenerationTag = "SC.FH.HDE." + i.ToString(CultureInfo.InvariantCulture)
            });

            var diag = "B=" + b + " L=" + l + " sign=" + sign + " issues=[" +
                       string.Join("; ", res.Circuits[0].Issues.Select(x => x.Kind + ":" + x.Message)) + "]";
            var fittings = FindCreatedFittings(Doc, res.Circuits[0].CreatedElementIds);

            using (Assert.Multiple())
            {
                await Assert.That(res.TotalPipesCreated).IsEqualTo(3).Because(diag);
                await Assert.That(res.TotalElbowsCreated).IsEqualTo(2).Because(diag);
                await Assert.That(fittings.Count).IsEqualTo(2).Because(diag);
                foreach (var fi in fittings)
                    await Assert.That(CountConnectedPipingEnds(fi)).IsEqualTo(2).Because(diag);
            }
        }
    }

    /// <summary>
    /// Проверяет п. 1.2 мастер-плана: встроенное семейство <c>ADSK_Пресс-фитинг ПЭ_Калач.rfa</c>
    /// на нетиповых ширинах <c>B = 125 / 175 / 225 мм</c> (в т.ч. при <c>NominalPitchMm = 0</c>)
    /// без скрытых формульных зажимов и с точной стыковкой обоих коннекторов.
    /// </summary>
    [Test]
    public async Task EmbeddedUTurn_NonStandardWidths_125_175_225mm_ConnectsBothPortsAndMatchesSpan()
    {
        var widths = new (double SpanMm, int NominalPitchMm)[]
        {
            (125.0, 0),
            (175.0, 175),
            (225.0, 0)
        };

        for (var i = 0; i < widths.Length; i++)
        {
            var (spanMm, nominalPitch) = widths[i];
            var center = new FhPoint(i * 2000.0, 10000.0);
            var portIn = new FhPoint(center.X, center.Y - spanMm * 0.5);
            var portOut = new FhPoint(center.X, center.Y + spanMm * 0.5);
            var inStart = new FhPoint(portIn.X - 600.0, portIn.Y);
            var outEnd = new FhPoint(portOut.X - 600.0, portOut.Y);

            var prims = new FhPathPrimitive[]
            {
                new FhLineSegment(inStart, portIn, FhBranchRole.CenterTurn),
                new FhCircularArc(center, spanMm * 0.5, -System.Math.PI * 0.5, System.Math.PI, FhBranchRole.CenterTurn, true),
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
                ForwardDir: new FhPoint(1.0, 0.0),
                RotationRad: 0.0,
                SpanMm: spanMm,
                NominalPitchMm: nominalPitch,
                DepthMm: spanMm * 0.5,
                BendRadiusMm: spanMm * 0.5,
                AnalyticalLengthMm: System.Math.PI * spanMm * 0.5,
                IsCoplanarPorts: true,
                IsCenterTurn: true);
            var circuit = new FhCircuitLayout(i, "Z", prims, inStart, outEnd, 1500.0, 0.0, 0.0) { UTurnSlots = [slot] };
            var rigid = new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true };
            var plan = new FhRevitFloorPlan(
                Circuits: [new FhRevitFloorCircuit("Z", i, 0, 1, 16.0, [new FhRevitFloorRun(0.0, circuit)], Array.Empty<FhRevitFloorTransition>()) { CollectorId = "C1" }],
                Horizontal: rigid,
                Vertical: null);

            var res = Builder.BuildFloorPlan(Doc, plan, new FhBuildOptions
            {
                PipeDiameterMm = 16.0,
                UTurnFamilyName = FloorHeatingEmbeddedFamilies.UTurnFamilyName,
                CreateElbows = false,
                RequireFullyRigidBuild = true,
                SpecialBendMode = FhSpecialBendMode.UTurnFamily,
                GenerationTag = "SC.FH.UT." + i.ToString(CultureInfo.InvariantCulture)
            });

            var fittings = FindCreatedFittings(Doc, res.Circuits[0].CreatedElementIds);
            var diag = "B=" + spanMm + " nom=" + nominalPitch + " issues=[" +
                       string.Join("; ", res.Circuits[0].Issues.Select(x => x.Kind + ":" + x.Message)) + "]";

            using (Assert.Multiple())
            {
                await Assert.That(res.TotalUTurnsCreated).IsEqualTo(1).Because(diag);
                await Assert.That(fittings.Count).IsEqualTo(1).Because(diag);
                var fi = fittings[0];
                await Assert.That(CountConnectedPipingEnds(fi)).IsEqualTo(2).Because(diag);
                var portSpanMm = MeasureConnectorSpanMm(fi);
                await Assert.That(System.Math.Abs(portSpanMm - spanMm)).IsLessThan(1.5).Because(diag + " actualSpan=" + portSpanMm.ToString("F2", CultureInfo.InvariantCulture));
            }
        }
    }

    /// <summary>
    /// Сквозной тест реальной квартиры <c>user_apt_CollectorInCorridor.json</c> в обоих режимах
    /// (<c>DualLayerSubSlab</c> и <c>SingleLayerCutout</c>) через нативное Rust-ядро (<c>SmoothMinRadius</c>)
    /// и <see cref="RevitFloorHeatingLayoutBuilder"/>: проверяет 0 S-уток и 0 критических ошибок стыковки.
    /// </summary>
    [Test]
    public async Task RealApartment_BothModes_SmoothDualElbow_BuildsWithZeroSBendsAndZeroErrors()
    {
        var baseGraph = FloorHeatingJsonSerializer.DeserializeFloorGraph(LoadFixture(RealHouseFixtureName));
        var modes = new[] { FhFloorRoutingMode.DualLayerSubSlab, FhFloorRoutingMode.SingleLayerCutout };

        for (var m = 0; m < modes.Length; m++)
        {
            var mode = modes[m];
            var graph = baseGraph with
            {
                Mode = mode,
                SBendProfile = FhSBendProfile.SmoothMinRadius,
                Rooms = baseGraph.Rooms
                    .Select(r => r with { Params = r.Params with { SBendProfile = FhSBendProfile.SmoothMinRadius } })
                    .ToList()
            };

            var ok = NativeFloorHeatingBridge.TryPrepareRevitFloor(graph, out var floorPlan, out _, out var err);
            await Assert.That(ok).IsTrue().Because("Mode=" + mode + " err=" + (err ?? "null"));
            await Assert.That(floorPlan).IsNotNull();

            var tag = "SC.FH.REAL." + mode;
            var res = Builder.BuildFloorPlan(Doc, floorPlan!, new FhBuildOptions
            {
                PipeDiameterMm = 16.0,
                ElevationOffsetMm = 50.0,
                OriginOffsetXMm = m * 25000.0,
                UTurnFamilyName = FloorHeatingEmbeddedFamilies.UTurnFamilyName,
                CreateElbows = true,
                RequireFullyRigidBuild = false,
                SpecialBendMode = FhSpecialBendMode.UTurnFamily,
                GenerationTag = tag
            });

            var hardIssues = res.Circuits
                .SelectMany(c => c.Issues)
                .Where(i => i.Kind is FhBuildIssueKind.PipeCreationFailed
                    or FhBuildIssueKind.ElbowCreationFailed
                    or FhBuildIssueKind.ConnectorNotAligned
                    or FhBuildIssueKind.FittingPlacementFailed)
                .ToList();
            var issuesDiag = "Mode=" + mode + " pipes=" + res.TotalPipesCreated +
                             " elbows=" + res.TotalElbowsCreated +
                             " uturns=" + res.TotalUTurnsCreated +
                             " hardIssues=[" + string.Join("; ", hardIssues.Take(10).Select(i => i.Kind + ":" + i.Message)) + "]";

            using (Assert.Multiple())
            {
                await Assert.That(res.Success).IsTrue().Because(issuesDiag);
                await Assert.That(res.TotalPipesCreated).IsGreaterThan(50).Because(issuesDiag);
                await Assert.That(res.TotalElbowsCreated).IsGreaterThan(100).Because(issuesDiag);
                await Assert.That(hardIssues.Count).IsEqualTo(0).Because(issuesDiag);
            }
        }
    }

    /// <summary>
    /// Стресс-тест граничных случаев 3D-переходов DualElbow перед полным удалением S-утки:
    /// короткие ножки (10 мм и 5 мм), малые перепады (ΔZ = 40 мм и 50 мм), труба Ø20 мм (R = 100 мм)
    /// и режим Jig3d (R = 48 мм, ΔZ = 50 мм).
    /// </summary>
    [Test]
    public async Task VerticalDualElbow_StressCases_ShortLead_LowHeight_Dn20_Jig3d_ConnectsWithoutSBend()
    {
        var cases = new (string Label, double DiaMm, double TargetRMm, double HMm, double LMm, double LeadMm)[]
        {
            ("ShortLead10", 16.0, 80.0, 100.0, System.Math.Sqrt(4.0 * 80.0 * 100.0 - 100.0 * 100.0), 10.0),
            ("ShortLead5", 16.0, 80.0, 100.0, System.Math.Sqrt(4.0 * 80.0 * 100.0 - 100.0 * 100.0), 5.0),
            ("LowH40", 16.0, 80.0, 40.0, System.Math.Sqrt(4.0 * 80.0 * 40.0 - 40.0 * 40.0), 400.0),
            ("LowH50", 16.0, 80.0, 50.0, System.Math.Sqrt(4.0 * 80.0 * 50.0 - 50.0 * 50.0), 400.0),
            ("Dn20_H100", 20.0, 100.0, 100.0, System.Math.Sqrt(4.0 * 100.0 * 100.0 - 100.0 * 100.0), 400.0),
            ("Jig3d_H50", 16.0, 48.0, 50.0, System.Math.Sqrt(4.0 * 48.0 * 50.0 - 50.0 * 50.0), 400.0)
        };

        for (var i = 0; i < cases.Length; i++)
        {
            var (label, dia, targetR, h, l, lead) = cases[i];
            var originXY = new FhPoint(i * 2500.0, 14000.0);
            var fwd = new FhPoint(1.0, 0.0);
            var pInStart = new FhPoint(originXY.X - lead, originXY.Y);
            var pOutStart = new FhPoint(originXY.X + l, originXY.Y);
            var pOutEnd = new FhPoint(pOutStart.X + lead, originXY.Y);

            var c0 = new FhCircuitLayout(0, "Z", [new FhLineSegment(pInStart, originXY, FhBranchRole.TransitSupply)], pInStart, originXY, lead, 0.0, 0.0);
            var c1 = new FhCircuitLayout(0, "Z", [new FhLineSegment(pOutStart, pOutEnd, FhBranchRole.LoopSupply)], pOutStart, pOutEnd, lead, 0.0, 0.0);
            var slot = new FhSBendSlot(
                SlotIndex: 0, StartPrimitiveIndex: 0, EndPrimitiveIndex: 0,
                PortIn: new FhPoint(0.0, -h), PortOut: new FhPoint(l, 0.0),
                InsertPoint: new FhPoint(l * 0.5, -h * 0.5), ForwardDir: fwd,
                RotationRad: 0.0, AxialLengthMm: l, LateralOffsetMm: h, NominalOffsetMm: (int)h,
                OffsetSign: 1, BendRadiusMm: targetR, ArcSweepDeg: 60.0, AnalyticalLengthMm: l + 20.0, HasStraightPipes: true);
            var rigid = new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true };
            var plan = new FhRevitFloorPlan(
                Circuits:
                [
                    new FhRevitFloorCircuit(
                        "Z", i, 0, 1, dia,
                        [new FhRevitFloorRun(-h, c0), new FhRevitFloorRun(0.0, c1)],
                        [new FhRevitFloorTransition(0, originXY, fwd, slot)])
                    { CollectorId = "C1" }
                ],
                Horizontal: rigid,
                Vertical: rigid);

            var res = Builder.BuildFloorPlan(Doc, plan, new FhBuildOptions
            {
                PipeDiameterMm = dia,
                DualElbowTargetRadiusMm = targetR,
                ElevationOffsetMm = 50.0,
                UTurnFamilyName = FloorHeatingEmbeddedFamilies.UTurnFamilyName,
                CreateElbows = true,
                RequireFullyRigidBuild = true,
                SpecialBendMode = FhSpecialBendMode.UTurnFamily,
                GenerationTag = "SC.FH.STRESS." + label
            });

            var diag = label + " (D=" + dia + ", R=" + targetR + ", H=" + h + ", L=" + l.ToString("F1", CultureInfo.InvariantCulture) + ", lead=" + lead + ") issues=[" +
                       string.Join("; ", res.Circuits[0].Issues.Select(x => x.Kind + ":" + x.Message)) + "]";
            var fittings = FindCreatedFittings(Doc, res.Circuits[0].CreatedElementIds);

            using (Assert.Multiple())
            {
                await Assert.That(res.TotalPipesCreated).IsEqualTo(3).Because(diag);
                await Assert.That(res.TotalElbowsCreated).IsEqualTo(2).Because(diag);
                await Assert.That(fittings.Count).IsEqualTo(2).Because(diag);
                foreach (var fi in fittings)
                    await Assert.That(CountConnectedPipingEnds(fi)).IsEqualTo(2).Because(diag);
            }
        }
    }

    private void AssignEmbeddedElbowToFirstPipeType()
    {
        PipeType? pt = null;
        using (var col = new FilteredElementCollector(Doc).OfClass(typeof(PipeType)))
            pt = col.FirstElement() as PipeType;
        var elbowSymId = Provider.FindFittingSymbolId(Doc, FloorHeatingEmbeddedFamilies.ElbowFamilyName);
        if (pt is not null && elbowSymId is not null)
            Provider.TryAssignElbowRoutingRule(Doc, pt.Id, elbowSymId, "SmartCon DualElbow Test");
    }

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

    private static double MeasureConnectorSpanMm(FamilyInstance fitting)
    {
        var cm = fitting.MEPModel?.ConnectorManager;
        if (cm is null) return 0.0;
        var pts = new List<XYZ>(2);
        foreach (Connector c in cm.Connectors)
        {
            if (c.ConnectorType == ConnectorType.Curve || c.Domain != Domain.DomainPiping) continue;
            pts.Add(c.Origin);
        }
        return pts.Count >= 2 ? FloorHeatingRevitPlanBuilder.FeetToMm(pts[0].DistanceTo(pts[1])) : 0.0;
    }

    private static string LoadFixture(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "FloorHeating", "Fixtures", fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("Фикстура не найдена: " + path, path);
        return File.ReadAllText(path);
    }
}
