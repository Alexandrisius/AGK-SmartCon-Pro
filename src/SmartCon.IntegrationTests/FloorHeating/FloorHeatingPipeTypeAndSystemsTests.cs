using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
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
/// Интеграционные тесты выделенного типа трубы <c>SmartCon_ТП_PEX</c> (собственный <c>PipeScheduleType</c> +
/// <c>PipeSegment</c> на Ø16×2.2 / Ø17×2.0 / Ø20×2.8 + встроенный отвод в <c>RoutingPreferenceManager</c>)
/// и разделения контура на системы подачи и обратки через маркер <c>AGK_Тёплый пол</c>.
/// </summary>
public sealed class FloorHeatingPipeTypeAndSystemsTests : RevitApiTest
{
    private Document? _document;
    private RevitTransactionService? _transactions;
    private RevitFloorHeatingLayoutBuilder? _builder;

    private Document Doc => _document!;
    private RevitTransactionService Tx => _transactions!;
    private RevitFloorHeatingLayoutBuilder Builder => _builder!;

    [Before(Test)]
    [HookExecutor<RevitThreadExecutor>]
    public void SeedDocument()
    {
        _document = Application.NewProjectDocument(UnitSystem.Metric);
        if (!ModelSeed.HasPipeTypes(Doc))
            Skip.Test("В шаблоне проекта по умолчанию нет PipeType/PipingSystemType.");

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
    [HookExecutor<RevitThreadExecutor>]
    public void CloseDocument() => _document?.Close(false);

    /// <summary>
    /// На чистом/АР-документе (без <c>ADSK_Полиэтилен сшитый</c>) проверяет автоматическое создание
    /// <c>SmartCon_ТП_PEX</c> + <c>PipeSegment</c> (Ø16/17/20) + назначение отвода без модификации чужих
    /// <c>PipeType</c>, построение контура с 0 <c>ElbowCreationFailed</c>, вставку маркера <c>AGK_Тёплый пол</c>
    /// с разделением систем Подача/Обратка и ненулевое <c>ADSK_Количество</c>.
    /// </summary>
    [Test]
    public async Task EmptyDoc_AutoCreatesSmartConPipeTypeAndSplitsSupplyReturn_ZeroElbowFailures()
    {
        var provider = new RevitFloorHeatingFamilyProvider(Tx);

        // Запоминаем состояние исходного PipeType шаблона, чтобы доказать, что пользовательские правила не тронуты.
        PipeType? originalPipeType = null;
        using (var col = new FilteredElementCollector(Doc).OfClass(typeof(PipeType)))
            originalPipeType = col.FirstElement() as PipeType;
        await Assert.That(originalPipeType).IsNotNull();
        var originalPipeTypeName = originalPipeType!.Name;
        var originalElbowRuleCount = originalPipeType.RoutingPreferenceManager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows);

        // Загружаем встроенные семейства (отвод, калач, маркер) с пустым preferredPipeTypeName (режим «Авто»).
        var loaded = FloorHeatingEmbeddedFamilies.EnsureAllLoaded(Doc, provider, preferredPipeTypeName: null);
        await Assert.That(loaded.ElbowFamilyId).IsNotNull();
        await Assert.That(loaded.UTurnFamilyId).IsNotNull();
        await Assert.That(loaded.MarkerFamilyId).IsNotNull();

        // Строим реалистичный контур с поворотами 90° и центральным U-калачом 200 мм (достаточной длины для маркера).
        var plan = BuildSampleCircuitPlan();
        const string tag = "SC.FH.TEST.PipeTypeSplit";
        var res = Builder.BuildFloorPlan(Doc, plan, new FhBuildOptions
        {
            PipeDiameterMm = 16.0,
            PipeTypeName = string.Empty,
            PipingSystemTypeName = string.Empty,
            ReturnPipingSystemTypeName = string.Empty,
            UTurnFamilyName = FloorHeatingEmbeddedFamilies.UTurnFamilyName,
            CreateElbows = true,
            RequireFullyRigidBuild = true,
            SpecialBendMode = FhSpecialBendMode.UTurnFamily,
            GenerationTag = tag
        });

        var elbowFails = res.Circuits.SelectMany(c => c.Issues)
            .Where(i => i.Kind == FhBuildIssueKind.ElbowCreationFailed)
            .ToList();
        var cr = res.Circuits[0];

        // Вставляем маркер AGK_Тёплый пол строго в предразделённое окно «подача / обратка».
        var markerData = new[]
        {
            new FhLoopMarkerData(
                cr.CollectorId, cr.ZoneId, cr.CircuitIndex, cr.CreatedElementIds,
                PipeOuterDiameterMm: 16.0, PitchMm: 200.0, TotalLengthM: 12.0,
                FlowRateLpm: 1.5, PressureDropKpa: 8.5, MaxFloorTempC: 28.0, AvgFloorTempC: 26.0,
                SupplyPipeId: cr.MarkerSupplyPipeId, ReturnPipeId: cr.MarkerReturnPipeId)
        };
        var markersPlaced = FloorHeatingLoopMarkerPlacer.PlaceAll(Doc, Tx, provider, markerData, tag);

        // Проверяем созданный PipeType, PipeSegment (Ø16/17/20), отвод и идемпотентность повторного вызова.
        var smartConTypeId1 = FloorHeatingPipeTypeManager.EnsureSmartConPipeType(Doc, Tx, provider);
        var smartConTypeId2 = FloorHeatingPipeTypeManager.EnsureSmartConPipeType(Doc, Tx, provider);
        var inspection = FloorHeatingPipeTypeManager.InspectDocumentPiping(Doc);
        var managedInfo = inspection.PipeTypes.FirstOrDefault(p => p.IsSmartConManaged);
        var foreignInfo = inspection.PipeTypes.FirstOrDefault(p => string.Equals(p.Name, originalPipeTypeName, StringComparison.OrdinalIgnoreCase));

        // Перечитываем исходный PipeType шаблона — его правила трассировки обязаны остаться нетронутыми.
        var originalAfter = new FilteredElementCollector(Doc)
            .OfClass(typeof(PipeType))
            .Cast<PipeType>()
            .First(pt => string.Equals(pt.Name, originalPipeTypeName, StringComparison.OrdinalIgnoreCase));
        var originalElbowRuleCountAfter = originalAfter.RoutingPreferenceManager.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows);

        // Проверяем, что в контуре реально присутствуют И SupplyHydronic, И ReturnHydronic трубы.
        var supplyPipeCount = 0;
        var returnPipeCount = 0;
        var allTaggedIds = FloorHeatingElementMarker.FindElementIdsByTag(Doc, tag);
        var markerConnectedEnds = 0;
        for (var i = 0; i < allTaggedIds.Count; i++)
        {
            var el = Doc.GetElement(allTaggedIds[i]);
            if (el is Pipe p)
            {
                var stId = p.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId();
                if (stId is not null && Doc.GetElement(stId) is PipingSystemType pst)
                {
                    if (pst.SystemClassification == MEPSystemClassification.SupplyHydronic) supplyPipeCount++;
                    else if (pst.SystemClassification == MEPSystemClassification.ReturnHydronic) returnPipeCount++;
                }
            }
            else if (el is FamilyInstance fi &&
                     string.Equals(fi.Symbol?.FamilyName, FloorHeatingEmbeddedFamilies.MarkerFamilyName, StringComparison.OrdinalIgnoreCase))
            {
                var cm = fi.MEPModel?.ConnectorManager;
                if (cm is not null)
                {
                    foreach (Connector c in cm.Connectors)
                    {
                        if (c.Domain == Domain.DomainPiping && c.ConnectorType == ConnectorType.End && c.IsConnected)
                            markerConnectedEnds++;
                    }
                }
            }
        }

        var spec = FloorHeatingRevitQuantityReader.ReadSummary(Doc, tag);

        SmartConLogger.Info(
            "PIPE_TYPE_TEST: pipes=" + res.TotalPipesCreated +
            " elbows=" + res.TotalElbowsCreated +
            " elbowFails=" + elbowFails.Count +
            " uturns=" + res.TotalUTurnsCreated +
            " markers=" + markersPlaced +
            " markerConn=" + markerConnectedEnds +
            " supPipes=" + supplyPipeCount +
            " retPipes=" + returnPipeCount +
            " elbowsAdskM=" + spec.ElbowsAdskM.ToString("F2", CultureInfo.InvariantCulture) +
            " uturnsAdskM=" + spec.UTurnsAdskM.ToString("F2", CultureInfo.InvariantCulture) +
            " missingQty=" + spec.MissingAdskQuantityCount);

        using (Assert.Multiple())
        {
            await Assert.That(smartConTypeId1).IsNotNull();
            await Assert.That(smartConTypeId2).IsNotNull();
            await Assert.That(smartConTypeId2!.GetValue()).IsEqualTo(smartConTypeId1!.GetValue());

            await Assert.That(managedInfo).IsNotNull();
            await Assert.That(managedInfo!.HasCompatibleElbow).IsTrue();
            await Assert.That(managedInfo.AvailableDiametersMm).Contains(16);
            await Assert.That(managedInfo.AvailableDiametersMm).Contains(17);
            await Assert.That(managedInfo.AvailableDiametersMm).Contains(20);
            await Assert.That(managedInfo.Warning).IsNull();

            await Assert.That(foreignInfo).IsNotNull();
            await Assert.That(foreignInfo!.IsSmartConManaged).IsFalse();
            await Assert.That(originalElbowRuleCountAfter).IsEqualTo(originalElbowRuleCount);

            await Assert.That(res.Success).IsTrue();
            await Assert.That(elbowFails.Count).IsEqualTo(0).Because(string.Join("; ", elbowFails.Select(e => e.Message)));
            await Assert.That(res.TotalElbowsCreated).IsGreaterThanOrEqualTo(4);
            await Assert.That(res.TotalUTurnsCreated).IsEqualTo(1);
            await Assert.That(cr.MarkerSupplyPipeId).IsNotNull();
            await Assert.That(cr.MarkerReturnPipeId).IsNotNull();

            await Assert.That(markersPlaced).IsEqualTo(1);
            await Assert.That(markerConnectedEnds).IsEqualTo(2);
            await Assert.That(supplyPipeCount).IsGreaterThanOrEqualTo(2);
            await Assert.That(returnPipeCount).IsGreaterThanOrEqualTo(2);

            await Assert.That(spec.MissingAdskQuantityCount).IsEqualTo(0);
            await Assert.That(spec.ElbowsAdskM).IsGreaterThan(0.0);
            await Assert.That(spec.UTurnsAdskM).IsGreaterThan(0.0);
        }
    }

    /// <summary>Создаёт тестовый контур с 4 поворотами 90° (радиус 80 мм) и 1 центральным U-калачом 200 мм.</summary>
    private static FhRevitFloorPlan BuildSampleCircuitPlan()
    {
        const double r = 80.0;
        // Подача: (0,0) -> (2000,0) -> поворот +90° -> (2000,1500) -> поворот +90° -> (800,1500) -> U-калач 200 мм вниз -> (800,1300) -> поворот -90° -> (1800,1300) -> поворот -90° -> (1800,200) -> (0,200).
        var prims = new FhPathPrimitive[]
        {
            // Подача
            new FhLineSegment(new FhPoint(0, 0), new FhPoint(2000 - r, 0), FhBranchRole.LoopSupply),
            new FhCircularArc(new FhPoint(2000 - r, r), r, -System.Math.PI * 0.5, System.Math.PI * 0.5, FhBranchRole.LoopSupply),
            new FhLineSegment(new FhPoint(2000, r), new FhPoint(2000, 1500 - r), FhBranchRole.LoopSupply),
            new FhCircularArc(new FhPoint(2000 - r, 1500 - r), r, 0.0, System.Math.PI * 0.5, FhBranchRole.LoopSupply),
            new FhLineSegment(new FhPoint(2000 - r, 1500), new FhPoint(800, 1500), FhBranchRole.LoopSupply),
            // Центральный разворот U-калач 200 мм влево (-X): вход (800, 1500), выход (800, 1300), центр (800, 1400)
            new FhCircularArc(new FhPoint(800, 1400), 100.0, System.Math.PI * 0.5, System.Math.PI, FhBranchRole.CenterTurn, IsOmegaOrS: true),
            // Обратка
            new FhLineSegment(new FhPoint(800, 1300), new FhPoint(1800 - r, 1300), FhBranchRole.LoopReturn),
            new FhCircularArc(new FhPoint(1800 - r, 1300 - r), r, System.Math.PI * 0.5, -System.Math.PI * 0.5, FhBranchRole.LoopReturn),
            new FhLineSegment(new FhPoint(1800, 1300 - r), new FhPoint(1800, 200 + r), FhBranchRole.LoopReturn),
            new FhCircularArc(new FhPoint(1800 - r, 200 + r), r, 0.0, -System.Math.PI * 0.5, FhBranchRole.LoopReturn),
            new FhLineSegment(new FhPoint(1800 - r, 200), new FhPoint(0, 200), FhBranchRole.LoopReturn)
        };

        var uSlot = new FhUTurnSlot(
            SlotIndex: 0,
            Kind: FhUTurnSlotKind.PlainU180,
            StartPrimitiveIndex: 5,
            EndPrimitiveIndex: 5,
            PortIn: new FhPoint(800, 1500),
            PortOut: new FhPoint(800, 1300),
            InsertPoint: new FhPoint(800, 1400),
            ForwardDir: new FhPoint(-1.0, 0.0),
            RotationRad: System.Math.PI,
            SpanMm: 200.0,
            NominalPitchMm: 200,
            DepthMm: 100.0,
            BendRadiusMm: 100.0,
            AnalyticalLengthMm: System.Math.PI * 100.0,
            IsCoplanarPorts: true,
            IsCenterTurn: true);

        var circuit = new FhCircuitLayout(
            CircuitIndex: 0,
            ZoneId: "R_Test",
            Primitives: prims,
            SupplyPort: new FhPoint(0, 0),
            ReturnPort: new FhPoint(0, 200),
            ActiveLengthMm: 10000.0,
            InternalTransitLengthMm: 0.0,
            ExternalTransitLengthMm: 0.0)
        {
            UTurnSlots = [uSlot]
        };

        var rigid = new FhRevitAssemblyReport { IsConnectorAndCurveValid = true, IsFullyRigidRevitBuild = true };
        return new FhRevitFloorPlan(
            Circuits:
            [
                new FhRevitFloorCircuit(
                    "R_Test", 0, 0, 1, 16.0,
                    [new FhRevitFloorRun(0.0, circuit)],
                    Array.Empty<FhRevitFloorTransition>()) { CollectorId = "C1" }
            ],
            Horizontal: rigid,
            Vertical: rigid);
    }
}
