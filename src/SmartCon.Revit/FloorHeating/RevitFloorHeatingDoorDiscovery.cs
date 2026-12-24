using System.Globalization;
using System.Reflection;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using RevitTransform = Autodesk.Revit.DB.Transform;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Универсальный четырёхуровневый детектор проходов (<see cref="FhDoorPortal"/>) между выбранными
/// помещениями (<see cref="Room"/>) или пространствами (<see cref="Space"/>), устойчивый к ошибкам
/// семейств дверей и работающий как в основном документе, так и в связанных файлах (<see cref="RevitLinkInstance"/>).
/// <para>
/// Не полагается на <c>FromRoom</c>/<c>ToRoom</c>, <c>CalculationPoint</c>, флаги Flip и <c>FacingOrientation</c>
/// (см. Jeremy Tammik, The Building Coder <c>1907_reflect_transform</c>, <c>unreliable-room-properties</c>,
/// <c>1298_door_window_area</c>, <c>1389_wall_opening_profiles</c>):
/// <list type="number">
///   <item>Ось и нормаль проёма берутся из физической кривой стены-хоста (<see cref="Wall"/>).</item>
///   <item>Центр и чистая ширина выреза берутся через <c>ExporterIFCUtils.GetInstanceCutoutFromWall</c> (через рефлексию без зависимости от <c>RevitAPIIFC.dll</c>), затем из параметров или проекции геометрии.</item>
///   <item>Смежная пара комнат определяется 2D-проверкой «точка в полигоне» по обе стороны стены (не зависит от фаз и ссылок) с запасной проверкой Revit API.</item>
///   <item>Дополнительно распознаются пустые проёмы (<see cref="Opening"/>, вставки <c>Wall.FindInserts</c>) и линии разделителей помещений (<c>OST_RoomSeparationLines</c> / <c>OST_MEPSpaceSeparationLines</c>).</item>
/// </list>
/// </para>
/// </summary>
internal static partial class RevitFloorHeatingDoorDiscovery
{
    private const double MinPortalWidthMm = 300.0;
    private const double DefaultDoorWidthMm = 800.0;
    private const double ProbeExtraOffsetMm = 250.0;
    private const double ProbeFallbackOffsetMm = 110.0;
    private const double LevelToleranceMm = 2200.0;
    private const double SeparatorPerpToleranceMm = 10.0;
    private const double DuplicateCenterToleranceMm = 60.0;

    private static readonly string[] CustomWidthParamNames =
    {
        "ADSK_Размер_Ширина",
        "ADSK_Ширина проема",
        "Ширина проема",
        "Ширина проёма",
        "Ширина",
        "Width",
        "Rough Width",
        "Clear Width"
    };

    private static bool _ifcMethodResolved;
    private static MethodInfo? _getCutoutMethod;

    /// <summary>Выполняет полный поиск всех дверей, проёмов и открытых разделителей между выбранными помещениями/пространствами.</summary>
    public static IReadOnlyList<FhDoorPortal> Discover(
        Document hostDoc,
        IReadOnlyList<SpatialElement> spatialElements,
        IReadOnlyDictionary<long, string> roomIdByElemId,
        IReadOnlyList<FhFloorRoom>? extractedRooms,
        bool includeWallThickness)
    {
        if (hostDoc is null) throw new ArgumentNullException(nameof(hostDoc));
        if (spatialElements.Count == 0) return Array.Empty<FhDoorPortal>();

        // 1. Строим быстрый 2D-индекс полигонов и высотных отметок выбранных комнат.
        var roomIndex = BuildRoomIndex(spatialElements, roomIdByElemId, extractedRooms);
        var (floorMinZFt, floorMaxZFt) = ComputeFloorZRange(spatialElements);

        // 2. Собираем все источники документов: основной документ + загруженные RevitLinkInstance с GetTotalTransform().
        var sources = CollectDocumentSources(hostDoc);

        var portals = new List<FhDoorPortal>();
        var visitedElements = new HashSet<string>(StringComparer.Ordinal);
        var visitedBoundaryWalls = new List<(DocSource Source, Wall Wall)>();
        var visitedWallKeys = new HashSet<string>(StringComparer.Ordinal);
        var separatorEdges = new List<SeparatorEdge>();

        var stats = new DiscoveryStats();

        // 3. Обходим границы всех комнат (и в hostDoc, и в linkDoc через LinkElementId):
        //    собираем ограничивающие стены (для Wall.FindInserts) и разделители помещений.
        var boundaryOpts = new SpatialElementBoundaryOptions
        {
            SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish
        };
        var sourcesByLinkId = new Dictionary<long, DocSource>();
        for (var i = 0; i < sources.Count; i++)
        {
            if (sources[i].LinkInstanceId is long lid)
                sourcesByLinkId[lid] = sources[i];
        }

        for (var i = 0; i < spatialElements.Count; i++)
        {
            var sp = spatialElements[i];
            if (!roomIdByElemId.TryGetValue(sp.Id.GetValue(), out var roomId)) continue;
            var loops = sp.GetBoundarySegments(boundaryOpts);
            if (loops is null) continue;

            for (var l = 0; l < loops.Count; l++)
            {
                var segs = loops[l];
                for (var s = 0; s < segs.Count; s++)
                {
                    var seg = segs[s];
                    var (src, elem) = ResolveBoundaryElement(hostDoc, sourcesByLinkId, seg);
                    if (elem is Wall w && src is not null)
                    {
                        var wk = src.Key + ":" + w.Id.GetValue().ToString(CultureInfo.InvariantCulture);
                        if (visitedWallKeys.Add(wk))
                            visitedBoundaryWalls.Add((src, w));
                        continue;
                    }

                    if (IsSeparatorElement(elem))
                    {
                        var curve = seg.GetCurve();
                        if (curve is Line)
                        {
                            var p0 = curve.GetEndPoint(0);
                            var p1 = curve.GetEndPoint(1);
                            separatorEdges.Add(new SeparatorEdge(
                                roomId,
                                ToMmPoint(p0),
                                ToMmPoint(p1)));
                        }
                    }
                }
            }
        }

        // 4. Уровень A: Wall.FindInserts для каждой ограничивающей стены (ловит двери, окна-порталы,
        //    семейства проёмов OST_GenericModel и прямоугольные Opening, вырезающие стену).
        for (var i = 0; i < visitedBoundaryWalls.Count; i++)
        {
            var (src, wall) = visitedBoundaryWalls[i];
            IList<ElementId> insertIds;
            try
            {
                insertIds = wall.FindInserts(
                    addRectOpenings: true,
                    includeShadows: false,
                    includeEmbeddedWalls: true,
                    includeSharedEmbeddedInserts: true);
            }
            catch (Exception ex)
            {
                SmartConLogger.Debug("FloorHeating FindInserts skip wall " + wall.Id.GetValue() + ": " + ex.Message);
                continue;
            }

            for (var k = 0; k < insertIds.Count; k++)
            {
                var elem = src.Doc.GetElement(insertIds[k]);
                if (elem is null) continue;
                var ek = src.Key + ":" + elem.Id.GetValue().ToString(CultureInfo.InvariantCulture);
                if (!visitedElements.Add(ek)) continue;

                if (elem is Opening opening)
                {
                    if (TryBuildOpeningPortal(opening, wall, src, roomIndex, floorMinZFt, floorMaxZFt, includeWallThickness, out var opPortal))
                    {
                        AddPortalIfUnique(portals, opPortal!);
                        stats.Openings++;
                    }
                }
                else if (elem is FamilyInstance fi && IsPortalCandidateCategory(fi))
                {
                    if (TryBuildFamilyPortal(hostDoc, fi, wall, src, roomIndex, floorMinZFt, floorMaxZFt, includeWallThickness, stats, out var fiPortal))
                    {
                        AddPortalIfUnique(portals, fiPortal!);
                        if (src.IsLink) stats.LinkDoors++;
                        else stats.HostDoors++;
                    }
                }
            }
        }

        // 5. Уровень B: прямой обход всех OST_Doors в hostDoc и во всех RevitLinkInstance
        //    (страхует случаи, когда FindInserts пропустил дверь в витраже или в связанной модели).
        for (var si = 0; si < sources.Count; si++)
        {
            var src = sources[si];
            using var doorCollector = new FilteredElementCollector(src.Doc)
                .OfCategory(BuiltInCategory.OST_Doors)
                .WhereElementIsNotElementType();

            foreach (var elem in doorCollector)
            {
                if (elem is not FamilyInstance door) continue;
                var ek = src.Key + ":" + door.Id.GetValue().ToString(CultureInfo.InvariantCulture);
                if (!visitedElements.Add(ek)) continue;

                var hostWall = door.Host as Wall;
                if (TryBuildFamilyPortal(hostDoc, door, hostWall, src, roomIndex, floorMinZFt, floorMaxZFt, includeWallThickness, stats, out var portal))
                {
                    AddPortalIfUnique(portals, portal!);
                    if (src.IsLink) stats.LinkDoors++;
                    else stats.HostDoors++;
                }
            }
        }

        // 6. Уровень C: открытые проходы по линиям разделителей помещений (OST_RoomSeparationLines / OST_MEPSpaceSeparationLines).
        var sepPortals = BuildSeparatorPortals(separatorEdges, portals);
        for (var i = 0; i < sepPortals.Count; i++)
        {
            AddPortalIfUnique(portals, sepPortals[i]);
            stats.Separators++;
        }

        SmartConLogger.Info(
            "FloorHeating doors discovered: rooms=" + spatialElements.Count +
            ", links=" + sources.Count(s => s.IsLink) +
            ", portals=" + portals.Count +
            " (hostDoors=" + stats.HostDoors +
            ", linkDoors=" + stats.LinkDoors +
            ", openings=" + stats.Openings +
            ", separators=" + stats.Separators +
            "), walls=" + visitedBoundaryWalls.Count +
            ", sepEdges=" + separatorEdges.Count +
            ", cutoutHits=" + stats.CutoutHits +
            ", skippedZ=" + stats.SkippedByLevel +
            ", skippedNoPair=" + stats.SkippedNoPair +
            ", skippedNoGeo=" + stats.SkippedNoGeometry);

        return portals;
    }

    private static bool TryBuildFamilyPortal(
        Document hostDoc,
        FamilyInstance fi,
        Wall? hostWall,
        DocSource src,
        List<RoomPoly2D> roomIndex,
        double floorMinZFt,
        double floorMaxZFt,
        bool includeWallThickness,
        DiscoveryStats stats,
        out FhDoorPortal? portal)
    {
        portal = null;
        var isExplicitDoor = fi.Category?.Id.GetValue() == (long)BuiltInCategory.OST_Doors;
        var wallThicknessMm = includeWallThickness && hostWall is not null
            ? System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(hostWall.Width), 2)
            : 0.0;

        // 1. Сначала определяем физическую точку, ось вдоль стены и ширину в координатах хост-документа.
        if (!TryExtractOpeningGeometry(fi, hostWall, src, stats, out var centerHostFt, out var axisHost, out var normalHost, out var widthMm))
        {
            stats.SkippedNoGeometry++;
            return false;
        }

        // 2. Проверяем попадание по высоте этажа (чтобы не цеплять двери с других уровней).
        var zTolFt = FloorHeatingRevitPlanBuilder.MmToFeet(LevelToleranceMm);
        if (centerHostFt.Z < floorMinZFt - zTolFt || centerHostFt.Z > floorMaxZFt + zTolFt)
        {
            stats.SkippedByLevel++;
            return false;
        }

        // Для не-дверных семейств (Windows / GenericModel) отсекаем высоко расположенные окна (подоконник > 450 мм от пола).
        if (!isExplicitDoor && !IsNearFloorLevel(fi, src, floorMinZFt))
            return false;

        if (widthMm < MinPortalWidthMm)
            widthMm = DefaultDoorWidthMm;

        // 3. Определяем смежную пару помещений/пространств (сначала 2D-полигоны, затем Revit API как запасной вариант).
        var (idA, idB) = ResolveAdjacentRooms(hostDoc, fi, src, centerHostFt, normalHost, wallThicknessMm, roomIndex);
        if (idA is null || idB is null || string.Equals(idA, idB, StringComparison.Ordinal))
        {
            stats.SkippedNoPair++;
            return false;
        }

        var originMm = new FhPoint(
            System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(centerHostFt.X), 2),
            System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(centerHostFt.Y), 2));
        var normAxis = NormalizeAxis(axisHost.X, axisHost.Y);
        var portalId = (src.IsLink ? "DL_" + src.LinkInstanceId!.Value.ToString(CultureInfo.InvariantCulture) + "_" : "D_") +
                       fi.Id.GetValue().ToString(CultureInfo.InvariantCulture);

        portal = new FhDoorPortal(
            portalId,
            idA,
            idB,
            originMm,
            normAxis,
            -System.Math.Round(widthMm * 0.5, 2),
            System.Math.Round(widthMm * 0.5, 2))
        {
            WallThicknessMm = wallThicknessMm
        };
        return true;
    }

    private static bool TryBuildOpeningPortal(
        Opening opening,
        Wall hostWall,
        DocSource src,
        List<RoomPoly2D> roomIndex,
        double floorMinZFt,
        double floorMaxZFt,
        bool includeWallThickness,
        out FhDoorPortal? portal)
    {
        portal = null;
        if (!opening.IsRectBoundary || opening.BoundaryRect is null || opening.BoundaryRect.Count < 2)
            return false;

        var p0 = src.Transform.OfPoint(opening.BoundaryRect[0]);
        var p1 = src.Transform.OfPoint(opening.BoundaryRect[1]);
        var centerHostFt = new XYZ((p0.X + p1.X) * 0.5, (p0.Y + p1.Y) * 0.5, System.Math.Min(p0.Z, p1.Z));
        var zTolFt = FloorHeatingRevitPlanBuilder.MmToFeet(LevelToleranceMm);
        if (centerHostFt.Z < floorMinZFt - zTolFt || centerHostFt.Z > floorMaxZFt + zTolFt)
            return false;

        // Игнорируем проёмы с высоким подоконником (> 450 мм от пола).
        if (System.Math.Min(p0.Z, p1.Z) > floorMinZFt + FloorHeatingRevitPlanBuilder.MmToFeet(450.0))
            return false;

        if (!TryGetWallAxisAtPoint(hostWall, src.Transform, centerHostFt, out var axisHost, out var normalHost))
            return false;

        var dx = p1.X - p0.X;
        var dy = p1.Y - p0.Y;
        var widthFt = System.Math.Abs(dx * axisHost.X + dy * axisHost.Y);
        var widthMm = FloorHeatingRevitPlanBuilder.FeetToMm(widthFt);
        if (widthMm < MinPortalWidthMm) return false;

        var wallThicknessMm = includeWallThickness
            ? System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(hostWall.Width), 2)
            : 0.0;
        var (idA, idB) = ResolveAdjacentRoomsByProbe(centerHostFt, normalHost, wallThicknessMm, roomIndex);
        if (idA is null || idB is null || string.Equals(idA, idB, StringComparison.Ordinal))
            return false;

        var originMm = new FhPoint(
            System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(centerHostFt.X), 2),
            System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(centerHostFt.Y), 2));
        portal = new FhDoorPortal(
            "DO_" + opening.Id.GetValue().ToString(CultureInfo.InvariantCulture),
            idA,
            idB,
            originMm,
            NormalizeAxis(axisHost.X, axisHost.Y),
            -System.Math.Round(widthMm * 0.5, 2),
            System.Math.Round(widthMm * 0.5, 2))
        {
            WallThicknessMm = wallThicknessMm
        };
        return true;
    }

    private static bool TryExtractOpeningGeometry(
        FamilyInstance fi,
        Wall? hostWall,
        DocSource src,
        DiscoveryStats stats,
        out XYZ centerHostFt,
        out XYZ axisHost,
        out XYZ normalHost,
        out double widthMm)
    {
        centerHostFt = XYZ.Zero;
        axisHost = XYZ.BasisX;
        normalHost = XYZ.BasisY;
        widthMm = 0.0;

        var t = src.Transform;
        var hasLoc = fi.Location is LocationPoint;
        var locHostPt = hasLoc ? t.OfPoint(((LocationPoint)fi.Location).Point) : (XYZ?)null;

        // Шаг 1: Приоритетно берём ось и нормаль из физической кривой стены-хоста — не зависит от Flip/Mirror!
        var gotWallAxis = hostWall is not null && locHostPt is not null &&
                          TryGetWallAxisAtPoint(hostWall, t, locHostPt, out axisHost, out normalHost);

        // Шаг 2: Золотой стандарт (Revit IFC / Jeremy Tammik tbc/a/1298) — реальный контур выреза в стене!
        if (hostWall is not null && TryGetWallCutoutBounds(src.Doc, hostWall, fi, t, gotWallAxis ? axisHost : null, out var cutCenter, out var cutAxis, out var cutNormal, out var cutWidthMm))
        {
            centerHostFt = cutCenter;
            axisHost = cutAxis;
            normalHost = cutNormal;
            widthMm = cutWidthMm;
            stats.CutoutHits++;
            return true;
        }

        // Шаг 3: Запасной вариант — LocationPoint (или центр BoundingBox) + ось стены (или HandOrientation).
        if (locHostPt is not null)
        {
            centerHostFt = locHostPt;
        }
        else
        {
            var bb = fi.get_BoundingBox(null);
            if (bb is null) return false;
            centerHostFt = t.OfPoint((bb.Min + bb.Max) * 0.5);
            if (hostWall is not null)
                gotWallAxis = TryGetWallAxisAtPoint(hostWall, t, centerHostFt, out axisHost, out normalHost);
        }

        // Если есть стена-хост, всегда выравниваем точку по её осевой линии (страхует от кривого origin в семействе).
        if (hostWall?.Location is LocationCurve centerLc && centerLc.Curve is not null)
        {
            var proj = centerLc.Curve.Project(t.Inverse.OfPoint(centerHostFt));
            if (proj?.XYZPoint is not null)
            {
                var onAxis = t.OfPoint(proj.XYZPoint);
                centerHostFt = new XYZ(onAxis.X, onAxis.Y, centerHostFt.Z);
            }
        }

        if (!gotWallAxis)
        {
            var hand = t.OfVector(fi.HandOrientation);
            var hLen = System.Math.Sqrt(hand.X * hand.X + hand.Y * hand.Y);
            if (hLen <= 1e-6)
            {
                var facing = t.OfVector(fi.FacingOrientation);
                var fLen = System.Math.Sqrt(facing.X * facing.X + facing.Y * facing.Y);
                if (fLen <= 1e-6) return false;
                normalHost = new XYZ(facing.X / fLen, facing.Y / fLen, 0.0);
                axisHost = new XYZ(-normalHost.Y, normalHost.X, 0.0);
            }
            else
            {
                axisHost = new XYZ(hand.X / hLen, hand.Y / hLen, 0.0);
                normalHost = new XYZ(-axisHost.Y, axisHost.X, 0.0);
            }
        }

        widthMm = ReadBestDoorWidthMm(fi);
        if (widthMm < MinPortalWidthMm)
        {
            // Последний резерв по ширине — проекция габарита BoundingBox на ось стены.
            var bb = fi.get_BoundingBox(null);
            if (bb is not null)
            {
                var bMin = t.OfPoint(bb.Min);
                var bMax = t.OfPoint(bb.Max);
                var wFt = System.Math.Abs((bMax.X - bMin.X) * axisHost.X + (bMax.Y - bMin.Y) * axisHost.Y);
                widthMm = FloorHeatingRevitPlanBuilder.FeetToMm(wFt);
            }
        }

        return true;
    }

    private static bool TryGetWallCutoutBounds(
        Document sourceDoc,
        Wall hostWall,
        FamilyInstance fi,
        RevitTransform linkTransform,
        XYZ? wallAxisHintHost,
        out XYZ centerHostFt,
        out XYZ axisHost,
        out XYZ normalHost,
        out double widthMm)
    {
        centerHostFt = XYZ.Zero;
        axisHost = wallAxisHintHost ?? XYZ.BasisX;
        normalHost = new XYZ(-axisHost.Y, axisHost.X, 0.0);
        widthMm = 0.0;

        try
        {
            var method = ResolveGetInstanceCutoutMethod();
            if (method is null) return false;

            var args = new object?[] { sourceDoc, hostWall, fi, null };
            var loop = method.Invoke(null, args) as CurveLoop;
            if (loop is null) return false;

            var pts = new List<XYZ>(8);
            foreach (var c in loop)
            {
                pts.Add(linkTransform.OfPoint(c.GetEndPoint(0)));
            }
            if (pts.Count < 3) return false;

            var avgX = 0.0;
            var avgY = 0.0;
            var minZ = double.PositiveInfinity;
            for (var i = 0; i < pts.Count; i++)
            {
                avgX += pts[i].X;
                avgY += pts[i].Y;
                if (pts[i].Z < minZ) minZ = pts[i].Z;
            }
            var cx = avgX / pts.Count;
            var cy = avgY / pts.Count;

            if (wallAxisHintHost is null && !TryGetWallAxisAtPoint(hostWall, linkTransform, new XYZ(cx, cy, minZ), out axisHost, out normalHost))
                return false;
            normalHost = new XYZ(-axisHost.Y, axisHost.X, 0.0);

            var minU = double.PositiveInfinity;
            var maxU = double.NegativeInfinity;
            for (var i = 0; i < pts.Count; i++)
            {
                var u = (pts[i].X - cx) * axisHost.X + (pts[i].Y - cy) * axisHost.Y;
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
            }
            var wFt = maxU - minU;
            if (wFt <= FloorHeatingRevitPlanBuilder.MmToFeet(MinPortalWidthMm)) return false;

            var midU = (minU + maxU) * 0.5;
            var rawCenter = new XYZ(cx + axisHost.X * midU, cy + axisHost.Y * midU, minZ);
            // Проецируем центр выреза на среднюю линию стены-хоста, т.к. ядро при WallThicknessMm > 0
            // откладывает по ±WallThicknessMm/2 от Origin до чистовых граней обеих комнат.
            if (hostWall.Location is LocationCurve wallLc && wallLc.Curve is not null)
            {
                var projLocal = wallLc.Curve.Project(linkTransform.Inverse.OfPoint(rawCenter));
                if (projLocal?.XYZPoint is not null)
                {
                    var midHost = linkTransform.OfPoint(projLocal.XYZPoint);
                    rawCenter = new XYZ(midHost.X, midHost.Y, minZ);
                }
            }
            centerHostFt = rawCenter;
            widthMm = FloorHeatingRevitPlanBuilder.FeetToMm(wFt);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static MethodInfo? ResolveGetInstanceCutoutMethod()
    {
        if (_ifcMethodResolved) return _getCutoutMethod;
        _ifcMethodResolved = true;
        try
        {
            var type = Type.GetType("Autodesk.Revit.DB.IFC.ExporterIFCUtils, RevitAPIIFC");
            if (type is null) return null;
            _getCutoutMethod = type.GetMethod(
                "GetInstanceCutoutFromWall",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: new[] { typeof(Document), typeof(Wall), typeof(FamilyInstance), typeof(CurveLoop).MakeByRefType() },
                modifiers: null);
        }
        catch
        {
            _getCutoutMethod = null;
        }
        return _getCutoutMethod;
    }

}
