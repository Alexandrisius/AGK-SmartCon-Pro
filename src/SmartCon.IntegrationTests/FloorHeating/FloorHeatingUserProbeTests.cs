using System.Globalization;
using System.IO;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Structure;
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
/// Диагностический зонд реальных пользовательских файлов: 3 семейств ADSK (<c>.rfa</c>)
/// и тестовой модели <c>Напольное отопление_SmartCon_2023</c> (<c>.rvt</c>).
/// Все результаты пишутся в <c>smartcon.log</c> с префиксом <c>USER_PROBE</c> и в <c>scratch/</c>.
/// Оригинальный файл на Yandex.Disk НЕ изменяется (открывается копия из <c>%TEMP%</c>).
/// </summary>
public sealed class FloorHeatingUserProbeTests : RevitApiTest
{
    private const string RfaDir = @"C:\Users\klim9\Yandex.Disk\02_Work\#Resources\Revit\04_Семейства\99_ADSK\Соединительные детали трубопроводов\Полиэтилен (пресс-фитинги)";
    private const string ModelPath = @"C:\Users\klim9\Yandex.Disk\02_Work\#Projects\02_dotNet\01-Рабочая\00-Файлы\SmartCon\Напольное отопление_SmartCon_2023 (копия с компьютера KLIMOVICHALEX).rvt";
    private const string ScratchDir = @"C:\Users\klim9\.gemini\antigravity\brain\777f889e-0196-4f7c-a2fc-530a88bd873d\scratch";

    private static readonly string[] RfaFiles =
    [
        "ADSK_Пресс-фитинг ПЭ_Поворот без фиксатора.rfa",
        "ADSK_Пресс-фитинг ПЭ_S-утка.rfa",
        "ADSK_Пресс-фитинг ПЭ_Калач.rfa"
    ];

    [Test]
    public async Task InspectUserRfaFamilies()
    {
        var doc = Application.NewProjectDocument(UnitSystem.Metric);
        try
        {
            var tx = new RevitTransactionService(new StubRevitContext(doc));
            var sb = new StringBuilder();
            sb.AppendLine("=== USER_PROBE: 3 ADSK RFA FAMILIES ===");

            foreach (var fileName in RfaFiles)
            {
                var fullPath = Path.Combine(RfaDir, fileName);
                if (!File.Exists(fullPath))
                {
                    sb.AppendLine("MISSING: " + fullPath);
                    continue;
                }

                Family? loaded = null;
                tx.RunInTransaction(doc, "Load " + fileName, d =>
                {
                    d.LoadFamily(fullPath, out loaded);
                });

                if (loaded is null)
                {
                    sb.AppendLine("LOAD_FAILED: " + fileName);
                    continue;
                }

                InspectLoadedFamily(doc, tx, loaded, fileName, sb);
            }

            Directory.CreateDirectory(ScratchDir);
            var outPath = Path.Combine(ScratchDir, "user_rfa_probe.txt");
            File.WriteAllText(outPath, sb.ToString(), Encoding.UTF8);
            SmartConLogger.Info("USER_PROBE_RFA saved: " + outPath);
            await Assert.That(File.Exists(outPath)).IsTrue();
        }
        finally
        {
            doc.Close(false);
        }
    }

    [Test]
    public async Task InspectUserRvtModel()
    {
        if (!File.Exists(ModelPath))
            Skip.Test("Пользовательский файл модели не найден: " + ModelPath);

        var tempDir = Path.Combine(Path.GetTempPath(), "SmartConFhProbe_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(tempDir);
        var copyPath = Path.Combine(tempDir, "user_model_copy.rvt");
        File.Copy(ModelPath, copyPath, overwrite: true);

        Document? doc = null;
        try
        {
            doc = Application.OpenDocumentFile(copyPath);
            var sb = new StringBuilder();
            sb.AppendLine("=== USER_PROBE: USER RVT MODEL ===");
            sb.AppendLine("Source: " + ModelPath);
            sb.AppendLine("Title: " + doc.Title);

            DumpDocumentTypes(doc, sb);
            DumpSpatialElementsAndDoors(doc, sb);
            DumpExistingMep(doc, sb);
            RouteAndDumpUserApartment(doc, sb);

            Directory.CreateDirectory(ScratchDir);
            var outPath = Path.Combine(ScratchDir, "user_rvt_probe.txt");
            File.WriteAllText(outPath, sb.ToString(), Encoding.UTF8);
            SmartConLogger.Info("USER_PROBE_RVT saved: " + outPath);
            await Assert.That(File.Exists(outPath)).IsTrue();
        }
        finally
        {
            doc?.Close(false);
            try { Directory.Delete(tempDir, recursive: true); } catch { /* ignore temp cleanup */ }
        }
    }

    private static void InspectLoadedFamily(
        Document doc,
        RevitTransactionService tx,
        Family family,
        string fileName,
        StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("--- FAMILY: " + fileName + " ---");
        sb.AppendLine("Name=" + family.Name + " Category=" + (family.FamilyCategory?.Name ?? "null") + " PlacementType=" + family.FamilyPlacementType);

        // Проверяем ключевые свойства семейства (Work Plane-Based / Always Vertical / Part Type).
        var alwaysVert = family.get_Parameter(BuiltInParameter.FAMILY_ALWAYS_VERTICAL)?.AsInteger();
        var workPlane = family.get_Parameter(BuiltInParameter.FAMILY_WORK_PLANE_BASED)?.AsInteger();
        var partType = family.get_Parameter(BuiltInParameter.FAMILY_CONTENT_PART_TYPE)?.AsValueString();
        sb.AppendLine("AlwaysVertical=" + alwaysVert + " WorkPlaneBased=" + workPlane + " PartType=" + partType);

        var symbolIds = family.GetFamilySymbolIds();
        sb.AppendLine("Symbols (" + symbolIds.Count + "):");
        FamilySymbol? firstSymbol = null;
        foreach (var sid in symbolIds)
        {
            if (doc.GetElement(sid) is not FamilySymbol sym) continue;
            firstSymbol ??= sym;
            sb.AppendLine("  - " + sym.Name);
        }

        if (firstSymbol is null) return;

        Level? level = null;
        using (var lvls = new FilteredElementCollector(doc).OfClass(typeof(Level)))
            level = lvls.FirstElement() as Level;
        if (level is null) return;

        tx.RunInTransaction(doc, "Probe instance " + family.Name, d =>
        {
            if (!firstSymbol.IsActive) firstSymbol.Activate();

            FamilyInstance inst;
            if (family.FamilyPlacementType == FamilyPlacementType.WorkPlaneBased)
            {
                using var viewCol = new FilteredElementCollector(d).OfClass(typeof(ViewPlan));
                var hostView = viewCol.Cast<ViewPlan>().First(v => !v.IsTemplate);
                var rp = d.Create.NewReferencePlane(XYZ.BasisX, XYZ.Zero, XYZ.BasisY, hostView);
                inst = d.Create.NewFamilyInstance(rp.GetReference(), XYZ.Zero, XYZ.BasisX, firstSymbol);
            }
            else
            {
                inst = d.Create.NewFamilyInstance(XYZ.Zero, firstSymbol, level, StructuralType.NonStructural);
            }

            d.Regenerate();
            var tr = inst.GetTransform();
            sb.AppendLine("Instance Transform: Origin=" + FmtPtMm(tr.Origin) +
                          " BasisX=" + FmtVec(tr.BasisX) +
                          " BasisY=" + FmtVec(tr.BasisY) +
                          " BasisZ=" + FmtVec(tr.BasisZ));

            sb.AppendLine("Key Instance Params:");
            foreach (Parameter p in inst.Parameters)
            {
                var n = p.Definition?.Name ?? string.Empty;
                if (IsInterestingParam(n))
                {
                    sb.AppendLine("  [I] " + n + " | type=" + p.StorageType + " | ro=" + p.IsReadOnly + " | val=" + (p.AsValueString() ?? p.AsString() ?? p.AsDouble().ToString("F4", CultureInfo.InvariantCulture)));
                }
            }

            sb.AppendLine("Connectors:");
            var cm = inst.MEPModel?.ConnectorManager;
            if (cm is null)
            {
                sb.AppendLine("  (ConnectorManager is NULL)");
            }
            else
            {
                foreach (Connector c in cm.Connectors)
                {
                    var rel = c.Origin - tr.Origin;
                    var dir = c.CoordinateSystem.BasisZ;
                    var diaMm = c.Shape == ConnectorProfileType.Round ? FloorHeatingRevitPlanBuilder.FeetToMm(c.Radius * 2.0) : 0.0;
                    sb.AppendLine("  - id=" + c.Id +
                                  " type=" + c.ConnectorType +
                                  " domain=" + c.Domain +
                                  " diaMm=" + diaMm.ToString("F2", CultureInfo.InvariantCulture) +
                                  " relOriginMm=" + FmtPtMm(rel) +
                                  " dirZ=" + FmtVec(dir));
                }
            }

            // Для S-утки проверяем реальную возможность поставить «на ребро»!
            if (fileName.IndexOf("S-утка", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                sb.AppendLine("Vertical Orientation Tests:");
                try
                {
                    ElementTransformUtils.RotateElement(d, inst.Id, Line.CreateBound(XYZ.Zero, XYZ.BasisX), System.Math.PI * 0.5);
                    d.Regenerate();
                    var trRot = inst.GetTransform();
                    sb.AppendLine("  RotateElement(+90° around X): BasisY=" + FmtVec(trRot.BasisY) + " BasisZ=" + FmtVec(trRot.BasisZ));
                    if (System.Math.Abs(trRot.BasisY.Z) < 0.9)
                    {
                        var mirrorPlane = Plane.CreateByNormalAndOrigin((trRot.BasisZ + trRot.BasisY).Normalize(), trRot.Origin);
                        ElementTransformUtils.MirrorElements(d, new[] { inst.Id }, mirrorPlane, mirrorCopies: false);
                        d.Regenerate();
                        var trMir = inst.GetTransform();
                        sb.AppendLine("  MirrorElements(mid Y+Z): BasisY=" + FmtVec(trMir.BasisY) + " BasisZ=" + FmtVec(trMir.BasisZ));
                        foreach (Connector c in inst.MEPModel!.ConnectorManager.Connectors)
                        {
                            sb.AppendLine("    mirConn relOriginMm=" + FmtPtMm(c.Origin - trMir.Origin) + " dirZ=" + FmtVec(c.CoordinateSystem.BasisZ));
                        }
                    }
                }
                catch (Exception ex)
                {
                    sb.AppendLine("  Vertical test FAIL -> " + ex.Message);
                }
            }

            // Для калача проверяем запись параметра B = 200 мм.
            if (fileName.IndexOf("Калач", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var bp = inst.LookupParameter("B");
                if (bp is not null && !bp.IsReadOnly)
                {
                    bp.Set(FloorHeatingRevitPlanBuilder.MmToFeet(200.0));
                    d.Regenerate();
                    var cm2 = inst.MEPModel?.ConnectorManager;
                    sb.AppendLine("After setting B=200mm:");
                    if (cm2 is not null)
                    {
                        foreach (Connector c in cm2.Connectors)
                            sb.AppendLine("  - relOriginMm=" + FmtPtMm(c.Origin - inst.GetTransform().Origin) + " dirZ=" + FmtVec(c.CoordinateSystem.BasisZ));
                    }
                    sb.AppendLine("  ADSK_Количество=" + (inst.LookupParameter("ADSK_Количество")?.AsValueString() ?? "null"));
                }
            }

            // Для S-утки проверяем запись B = 113.5 мм.
            if (fileName.IndexOf("S-утка", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var bp = inst.LookupParameter("B");
                if (bp is not null && !bp.IsReadOnly)
                {
                    bp.Set(FloorHeatingRevitPlanBuilder.MmToFeet(113.5));
                    d.Regenerate();
                    var lp = inst.LookupParameter("L");
                    sb.AppendLine("After setting B=113.5mm: L=" + (lp?.AsValueString() ?? "null") + " ADSK_Количество=" + (inst.LookupParameter("ADSK_Количество")?.AsValueString() ?? "null"));
                    var cm2 = inst.MEPModel?.ConnectorManager;
                    if (cm2 is not null)
                    {
                        foreach (Connector c in cm2.Connectors)
                            sb.AppendLine("  - relOriginMm=" + FmtPtMm(c.Origin - inst.GetTransform().Origin) + " dirZ=" + FmtVec(c.CoordinateSystem.BasisZ));
                    }
                }
            }

            d.Delete(inst.Id);
        });
    }

    private static void DumpDocumentTypes(Document doc, StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("--- LEVELS ---");
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(Level)))
            foreach (Level l in col)
                sb.AppendLine("  Level: '" + l.Name + "' id=" + l.Id.GetValue() + " elevMm=" + FloorHeatingRevitPlanBuilder.FeetToMm(l.Elevation).ToString("F1", CultureInfo.InvariantCulture));

        sb.AppendLine("--- PIPE TYPES ---");
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(PipeType)))
            foreach (PipeType pt in col)
            {
                var rpm = pt.RoutingPreferenceManager;
                var elbowCount = rpm.GetNumberOfRules(RoutingPreferenceRuleGroupType.Elbows);
                var elbowNames = new List<string>();
                for (var i = 0; i < elbowCount; i++)
                {
                    var rule = rpm.GetRule(RoutingPreferenceRuleGroupType.Elbows, i);
                    var elem = doc.GetElement(rule.MEPPartId);
                    elbowNames.Add(elem is FamilySymbol fs ? (fs.FamilyName + ":" + fs.Name) : (elem?.Name ?? "null"));
                }
                sb.AppendLine("  PipeType: '" + pt.Name + "' elbows=[" + string.Join(", ", elbowNames) + "]");
            }

        sb.AppendLine("--- PIPING SYSTEM TYPES ---");
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)))
            foreach (PipingSystemType st in col)
                sb.AppendLine("  SystemType: '" + st.Name + "' class=" + st.SystemClassification);
    }

    private static void DumpSpatialElementsAndDoors(Document doc, StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("--- ROOMS ---");
        var roomIdMap = new Dictionary<long, string>();
        using (var col = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType())
        {
            foreach (var e in col)
            {
                if (e is not Room r) continue;
                var areaM2 = r.Area * 0.09290304;
                var id = r.Id.GetValue();
                sb.AppendLine("  Room id=" + id + " num='" + r.Number + "' name='" + r.Name + "' areaM2=" + areaM2.ToString("F2", CultureInfo.InvariantCulture) + " level='" + (r.Level?.Name ?? "null") + "'");
                if (r.Area <= 1e-4) continue;
                try
                {
                    var fr = RevitFloorHeatingGeometryExtractor.ExtractFloorRoom(r, new FhLayoutParams { PitchMm = 150 });
                    roomIdMap[id] = fr.RoomId;
                    sb.AppendLine("    Boundary (" + fr.Boundary.Points.Count + " pts): " + string.Join(" ", fr.Boundary.Points.Select(p => "(" + p.X.ToString("0.#", CultureInfo.InvariantCulture) + "," + p.Y.ToString("0.#", CultureInfo.InvariantCulture) + ")")));
                    if (fr.Holes.Count > 0)
                        sb.AppendLine("    Holes: " + fr.Holes.Count);
                }
                catch (Exception ex)
                {
                    sb.AppendLine("    EXTRACT_ERR: " + ex.Message);
                }
            }
        }

        sb.AppendLine("--- SPACES ---");
        using (var col = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_MEPSpaces).WhereElementIsNotElementType())
        {
            var count = 0;
            foreach (var e in col)
            {
                if (e is not Space s) continue;
                count++;
                sb.AppendLine("  Space id=" + s.Id.GetValue() + " num='" + s.Number + "' name='" + s.Name + "' areaM2=" + (s.Area * 0.09290304).ToString("F2", CultureInfo.InvariantCulture));
            }
            if (count == 0) sb.AppendLine("  (none)");
        }

        sb.AppendLine("--- DOORS ---");
        var lastPhase = doc.Phases.Size > 0 ? doc.Phases.get_Item(doc.Phases.Size - 1) : null;
        using (var col = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType())
        {
            foreach (var e in col)
            {
                if (e is not FamilyInstance d || d.Location is not LocationPoint lp) continue;
                var from = lastPhase is not null ? d.get_FromRoom(lastPhase) : d.FromRoom;
                var to = lastPhase is not null ? d.get_ToRoom(lastPhase) : d.ToRoom;
                var wFt = d.Symbol?.get_Parameter(BuiltInParameter.DOOR_WIDTH)?.AsDouble() ?? d.get_Parameter(BuiltInParameter.DOOR_WIDTH)?.AsDouble() ?? 0.0;
                sb.AppendLine("  Door id=" + d.Id.GetValue() +
                              " posMm=" + FmtPtMm(lp.Point) +
                              " wMm=" + FloorHeatingRevitPlanBuilder.FeetToMm(wFt).ToString("F0", CultureInfo.InvariantCulture) +
                              " hand=" + FmtVec(d.HandOrientation) +
                              " facing=" + FmtVec(d.FacingOrientation) +
                              " from='" + (from?.Name ?? "null") + "'(" + (from?.Id.GetValue() ?? -1) + ")" +
                              " to='" + (to?.Name ?? "null") + "'(" + (to?.Id.GetValue() ?? -1) + ")");
            }
        }

        var autoDoors = RevitFloorHeatingGeometryExtractor.DiscoverDoorPortals(doc, roomIdMap);
        sb.AppendLine("--- AUTO-DISCOVERED DOOR PORTALS (" + autoDoors.Count + ") ---");
        foreach (var p in autoDoors)
            sb.AppendLine("  Portal " + p.Id + ": " + p.RoomA + " <-> " + p.RoomB +
                          " origin=(" + p.Origin.X.ToString("F1", CultureInfo.InvariantCulture) + "," + p.Origin.Y.ToString("F1", CultureInfo.InvariantCulture) + ")" +
                          " axis=(" + p.Axis.X.ToString("F3", CultureInfo.InvariantCulture) + "," + p.Axis.Y.ToString("F3", CultureInfo.InvariantCulture) + ")" +
                          " span=[" + p.SpanStartMm.ToString("F0", CultureInfo.InvariantCulture) + "," + p.SpanEndMm.ToString("F0", CultureInfo.InvariantCulture) + "]");
    }

    private static void DumpExistingMep(Document doc, StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("--- EXISTING PIPES ---");
        using (var col = new FilteredElementCollector(doc).OfClass(typeof(Pipe)))
        {
            var count = 0;
            foreach (Pipe p in col)
            {
                count++;
                var lc = p.Location as LocationCurve;
                var a = lc is not null ? FmtPtMm(lc.Curve.GetEndPoint(0)) : "?";
                var b = lc is not null ? FmtPtMm(lc.Curve.GetEndPoint(1)) : "?";
                var dMm = FloorHeatingRevitPlanBuilder.FeetToMm(p.Diameter);
                sb.AppendLine("  Pipe id=" + p.Id.GetValue() + " type='" + p.PipeType?.Name + "' diaMm=" + dMm.ToString("F1", CultureInfo.InvariantCulture) + " " + a + " -> " + b);
            }
            if (count == 0) sb.AppendLine("  (none)");
        }

        sb.AppendLine("--- EXISTING EQUIP/FIXTURES (OST_MechanicalEquipment, OST_PipeAccessory, OST_PlumbingFixtures) ---");
        foreach (var cat in new[] { BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_PipeAccessory, BuiltInCategory.OST_PlumbingFixtures })
        {
            using var col = new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsNotElementType();
            foreach (var e in col)
            {
                var pt = (e.Location as LocationPoint)?.Point;
                sb.AppendLine("  [" + cat + "] id=" + e.Id.GetValue() + " name='" + e.Name + "' posMm=" + (pt is not null ? FmtPtMm(pt) : "?"));
            }
        }
    }

    private static void RouteAndDumpUserApartment(Document doc, StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("=== ROUTE USER APARTMENT THROUGH AGK.FloorHeating.Core ===");

        var rooms = new List<SpatialElement>();
        SpatialElement? boiler = null;
        SpatialElement? corridor = null;
        using (var col = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType())
        {
            foreach (var e in col)
            {
                if (e is not Room r || r.Area <= 1e-4) continue;
                rooms.Add(r);
                if (r.Name.IndexOf("Котельная", StringComparison.OrdinalIgnoreCase) >= 0) boiler = r;
                if (r.Name.IndexOf("Коридор", StringComparison.OrdinalIgnoreCase) >= 0) corridor = r;
            }
        }

        if (boiler is null || corridor is null || rooms.Count < 3)
        {
            sb.AppendLine("SKIP: не найдены Котельная / Коридор.");
            return;
        }

        // Коллектор ставим на южную/нижнюю стену Коридора (или Котельной), пробуем оба сценария!
        var baseParams = new FhLayoutParams
        {
            PitchMm = 200,
            BendMode = FhBendMode.Manual5d,
            MaxLoopLengthMm = 120_000,
            AllowInternalParallelism = false
        };

        // Сначала очищаем коллинеарные точки в извлечённых контурах, чтобы проверить чистую геометрию дома.
        var roomDtos = new List<FhFloorRoom>(rooms.Count);
        var roomIdByElemId = new Dictionary<long, string>(rooms.Count);
        foreach (var sp in rooms)
        {
            // Коридор (проходной) и Котельная (коллекторный узел) не греются собственным контуром.
            var isHeated = sp.Id.GetValue() != corridor.Id.GetValue() && sp.Id.GetValue() != boiler.Id.GetValue();
            var dto = RevitFloorHeatingGeometryExtractor.ExtractFloorRoom(sp, baseParams, isHeated);
            dto = dto with { Boundary = SimplifyCollinear(dto.Boundary) };
            roomDtos.Add(dto);
            roomIdByElemId[sp.Id.GetValue()] = dto.RoomId;
        }

        var doors = RevitFloorHeatingGeometryExtractor.DiscoverDoorPortals(doc, roomIdByElemId);
        // Используем реальные ширины дверей из модели (1300 мм из DOOR_WIDTH).
        var normDoors = doors.ToArray();
        var boilerDto = roomDtos.First(r => r.RoomId == RevitFloorHeatingGeometryExtractor.BuildStableRoomId(boiler));
        var corridorDto = roomDtos.First(r => r.RoomId == RevitFloorHeatingGeometryExtractor.BuildStableRoomId(corridor));

        // Берём точные координаты стен из уже извлечённых границ (1130.89, -6265.82 и т.д.).
        var boilerMinY = boilerDto.Boundary.Points.Min(p => p.Y);
        var boilerMidX = System.Math.Round(0.5 * (boilerDto.Boundary.Points.Min(p => p.X) + boilerDto.Boundary.Points.Max(p => p.X)), 2);
        var collectorBoiler = new FhFloorCollector(boilerDto.RoomId, new FhPoint(boilerMidX, boilerMinY), SpanMm: 1400.0, PortPitchMm: 50.0);
        var corrMaxX = corridorDto.Boundary.Points.Max(p => p.X);
        var collectorCorridor = new FhFloorCollector(corridorDto.RoomId, new FhPoint(corrMaxX, 8000.0), SpanMm: 1400.0, PortPitchMm: 50.0);

        var adapter = new FloorHeatingCoreAdapter();
        Directory.CreateDirectory(ScratchDir);

        foreach (var (label, hostCollector) in new[] { ("CollectorInBoiler", collectorBoiler), ("CollectorInCorridor", collectorCorridor) })
        {
            var graph = new FhFloorGraph(
                Collector: hostCollector,
                Rooms: roomDtos,
                Doors: normDoors,
                Mode: FhFloorRoutingMode.DualLayerSubSlab,
                GridOrigin: new FhPoint(0, 0),
                ElevationShiftMm: 100.0)
            {
                Collectors = [hostCollector]
            };

            var dumpPath = FloorHeatingJsonSerializer.SaveFloorDump(ScratchDir, "user_apt_" + label, graph);
            sb.AppendLine("Dump saved: " + dumpPath);

            try
            {
                var output = adapter.RouteFloor(graph, prepareRevitPlan: true);
                sb.AppendLine("[" + label + "] Success=" + output.Layout.Success +
                              " timeMs=" + output.CalcTimeMs.ToString("F0", CultureInfo.InvariantCulture) +
                              " transits=" + output.Layout.Transits.Count +
                              " unserved=[" + string.Join(", ", output.Layout.UnservedRoomIds) + "]" +
                              " rigid=" + (output.RevitPlan?.IsFullyRigidRevitBuild.ToString() ?? "null"));
                foreach (var diag in output.Layout.Diagnostics)
                    sb.AppendLine("  DIAG [" + diag.Severity + "] " + diag.Code + ": " + diag.Message);
                foreach (var rm in output.Layout.Rooms)
                    sb.AppendLine("  Room " + rm.RoomId + ": circuits=" + rm.Circuits.Count + " totalM=" + (rm.Circuits.Sum(c => c.TotalLengthMm) / 1000.0).ToString("F2", CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                sb.AppendLine("[" + label + "] EXCEPTION: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    private static FhContour SimplifyCollinear(FhContour contour)
    {
        var pts = contour.Points.ToList();
        var changed = true;
        while (changed && pts.Count > 3)
        {
            changed = false;
            for (var i = 0; i < pts.Count; i++)
            {
                var prev = pts[(i + pts.Count - 1) % pts.Count];
                var curr = pts[i];
                var next = pts[(i + 1) % pts.Count];
                var v1x = curr.X - prev.X; var v1y = curr.Y - prev.Y;
                var v2x = next.X - curr.X; var v2y = next.Y - curr.Y;
                var l1 = System.Math.Sqrt(v1x * v1x + v1y * v1y);
                var l2 = System.Math.Sqrt(v2x * v2x + v2y * v2y);
                if (l1 < 1e-6 || l2 < 1e-6) continue;
                var cross = System.Math.Abs(v1x * v2y - v1y * v2x) / (l1 * l2);
                var dot = (v1x * v2x + v1y * v2y) / (l1 * l2);
                if (cross < 1e-4 && dot > 0.9999)
                {
                    pts.RemoveAt(i);
                    changed = true;
                    break;
                }
            }
        }
        return new FhContour(pts);
    }

    private static bool IsInterestingParam(string name) =>
        name is "B" or "L" or "R" or "D" or "Z" or "B/2" or "B/4" or "Угол" or "Угол табличный" or
            "Коэффициент гиба" or "Радиус гиба" or "Добавить направляющую" or "Фиксатор" or
            "ADSK_Количество" or "ADSK_Наименование" or "LT";

    private static string FmtPtMm(XYZ p) =>
        "(" + FloorHeatingRevitPlanBuilder.FeetToMm(p.X).ToString("F1", CultureInfo.InvariantCulture) +
        ", " + FloorHeatingRevitPlanBuilder.FeetToMm(p.Y).ToString("F1", CultureInfo.InvariantCulture) +
        ", " + FloorHeatingRevitPlanBuilder.FeetToMm(p.Z).ToString("F1", CultureInfo.InvariantCulture) + ")";

    private static string FmtVec(XYZ v) =>
        "(" + v.X.ToString("F3", CultureInfo.InvariantCulture) +
        ", " + v.Y.ToString("F3", CultureInfo.InvariantCulture) +
        ", " + v.Z.ToString("F3", CultureInfo.InvariantCulture) + ")";
}
