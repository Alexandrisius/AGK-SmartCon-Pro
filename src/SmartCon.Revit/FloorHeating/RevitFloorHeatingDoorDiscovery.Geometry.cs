using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using RevitTransform = Autodesk.Revit.DB.Transform;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Часть <see cref="RevitFloorHeatingDoorDiscovery"/>: ось стены, 2D-зонд по полигонам комнат,
/// объединение разделителей помещений, поиск в <see cref="RevitLinkInstance"/> и дедупликация.
/// </summary>
internal static partial class RevitFloorHeatingDoorDiscovery
{
    private static bool TryGetWallAxisAtPoint(Wall wall, RevitTransform linkTransform, XYZ hostPt, out XYZ axisHost, out XYZ normalHost)
    {
        axisHost = XYZ.BasisX;
        normalHost = XYZ.BasisY;
        if (wall.Location is not LocationCurve lc || lc.Curve is null) return false;

        XYZ tangentLocal;
        if (lc.Curve is Line ln)
        {
            tangentLocal = (ln.GetEndPoint(1) - ln.GetEndPoint(0)).Normalize();
        }
        else
        {
            var invPt = linkTransform.Inverse.OfPoint(hostPt);
            var proj = lc.Curve.Project(invPt);
            var deriv = proj is not null ? lc.Curve.ComputeDerivatives(proj.Parameter, normalized: false).BasisX : lc.Curve.ComputeDerivatives(0.5, normalized: true).BasisX;
            tangentLocal = deriv.Normalize();
        }

        var tHost = linkTransform.OfVector(tangentLocal);
        var len = System.Math.Sqrt(tHost.X * tHost.X + tHost.Y * tHost.Y);
        if (len <= 1e-6) return false;

        axisHost = new XYZ(tHost.X / len, tHost.Y / len, 0.0);
        normalHost = new XYZ(-axisHost.Y, axisHost.X, 0.0);
        return true;
    }

    private static (string? RoomA, string? RoomB) ResolveAdjacentRooms(
        Document hostDoc,
        FamilyInstance fi,
        DocSource src,
        XYZ centerHostFt,
        XYZ normalHost,
        double wallThicknessMm,
        List<RoomPoly2D> roomIndex)
    {
        // Уровень 1 (Zero-Trust): геометрический 2D-зонд по нашим уже извлечённым полигонам помещений/пространств.
        var (a, b) = ResolveAdjacentRoomsByProbe(centerHostFt, normalHost, wallThicknessMm, roomIndex);
        if (a is not null && b is not null) return (a, b);

        // Уровень 2 (запасной): пробуем Room/Space в hostDoc напрямую через Revit API по всем фазам (если дверь местная).
        if (!src.IsLink)
        {
            var isRoomMode = roomIndex.Count > 0 && roomIndex[0].Kind == FhSpatialKind.Room;
            var offsetFt = FloorHeatingRevitPlanBuilder.MmToFeet(System.Math.Max(350.0, wallThicknessMm * 0.5 + ProbeExtraOffsetMm));
            var p1 = new XYZ(centerHostFt.X + normalHost.X * offsetFt, centerHostFt.Y + normalHost.Y * offsetFt, centerHostFt.Z + 1.0);
            var p2 = new XYZ(centerHostFt.X - normalHost.X * offsetFt, centerHostFt.Y - normalHost.Y * offsetFt, centerHostFt.Z + 1.0);
            var byId = roomIndex.ToDictionary(r => r.ElemId, r => r.RoomId);

            if (isRoomMode)
            {
                var r1 = FindRoomAnyPhase(hostDoc, p1);
                var r2 = FindRoomAnyPhase(hostDoc, p2);
                if (r1 is not null && r2 is not null &&
                    byId.TryGetValue(r1.Id.GetValue(), out var id1) &&
                    byId.TryGetValue(r2.Id.GetValue(), out var id2))
                {
                    return (id1, id2);
                }

                // Крайний резерв — свойства FromRoom/ToRoom (только для Room).
                var fr = fi.FromRoom;
                var tr = fi.ToRoom;
                if (fr is not null && tr is not null &&
                    byId.TryGetValue(fr.Id.GetValue(), out var fId) &&
                    byId.TryGetValue(tr.Id.GetValue(), out var tId))
                {
                    return (fId, tId);
                }
            }
            else
            {
                var s1 = FindSpaceAnyPhase(hostDoc, p1);
                var s2 = FindSpaceAnyPhase(hostDoc, p2);
                if (s1 is not null && s2 is not null &&
                    byId.TryGetValue(s1.Id.GetValue(), out var sid1) &&
                    byId.TryGetValue(s2.Id.GetValue(), out var sid2))
                {
                    return (sid1, sid2);
                }
            }
        }

        return (null, null);
    }

    private static (string? RoomA, string? RoomB) ResolveAdjacentRoomsByProbe(
        XYZ centerHostFt,
        XYZ normalHost,
        double wallThicknessMm,
        List<RoomPoly2D> roomIndex)
    {
        var cxMm = FloorHeatingRevitPlanBuilder.FeetToMm(centerHostFt.X);
        var cyMm = FloorHeatingRevitPlanBuilder.FeetToMm(centerHostFt.Y);
        var offsets = new[]
        {
            wallThicknessMm * 0.5 + ProbeExtraOffsetMm,
            wallThicknessMm * 0.5 + ProbeFallbackOffsetMm,
            wallThicknessMm * 0.5 + 450.0
        };

        for (var i = 0; i < offsets.Length; i++)
        {
            var d = offsets[i];
            var r1 = FindRoomInIndex(cxMm + normalHost.X * d, cyMm + normalHost.Y * d, roomIndex);
            var r2 = FindRoomInIndex(cxMm - normalHost.X * d, cyMm - normalHost.Y * d, roomIndex);
            if (r1 is not null && r2 is not null && !string.Equals(r1, r2, StringComparison.Ordinal))
                return (r1, r2);
        }

        return (null, null);
    }

    private static List<FhDoorPortal> BuildSeparatorPortals(
        List<SeparatorEdge> edges,
        List<FhDoorPortal> existingPortals)
    {
        var result = new List<FhDoorPortal>();
        var idx = 0;
        for (var i = 0; i < edges.Count; i++)
        {
            var a = edges[i];
            for (var j = i + 1; j < edges.Count; j++)
            {
                var b = edges[j];
                if (string.Equals(a.RoomId, b.RoomId, StringComparison.Ordinal)) continue;

                var aDx = a.P1.X - a.P0.X;
                var aDy = a.P1.Y - a.P0.Y;
                var aLen = System.Math.Sqrt(aDx * aDx + aDy * aDy);
                if (aLen < MinPortalWidthMm) continue;
                var ax = aDx / aLen;
                var ay = aDy / aLen;

                var bDx = b.P1.X - b.P0.X;
                var bDy = b.P1.Y - b.P0.Y;
                var bLen = System.Math.Sqrt(bDx * bDx + bDy * bDy);
                if (bLen < MinPortalWidthMm) continue;

                var dot = System.Math.Abs((aDx * bDx + aDy * bDy) / (aLen * bLen));
                if (dot < 0.998) continue;

                // Расстояние между параллельными линиями разделителей.
                var perp = System.Math.Abs((b.P0.X - a.P0.X) * (-ay) + (b.P0.Y - a.P0.Y) * ax);
                if (perp > SeparatorPerpToleranceMm) continue;

                var t0 = (b.P0.X - a.P0.X) * ax + (b.P0.Y - a.P0.Y) * ay;
                var t1 = (b.P1.X - a.P0.X) * ax + (b.P1.Y - a.P0.Y) * ay;
                var ovLo = System.Math.Max(0.0, System.Math.Min(t0, t1));
                var ovHi = System.Math.Min(aLen, System.Math.Max(t0, t1));
                var ovLen = ovHi - ovLo;
                if (ovLen < MinPortalWidthMm) continue;

                var mid = (ovLo + ovHi) * 0.5;
                var center = new FhPoint(
                    System.Math.Round(a.P0.X + ax * mid, 2),
                    System.Math.Round(a.P0.Y + ay * mid, 2));

                // Если на этой же паре комнат уже есть портал рядом, не дублируем.
                if (HasNearbyPortalForPair(existingPortals, a.RoomId, b.RoomId, center) ||
                    HasNearbyPortalForPair(result, a.RoomId, b.RoomId, center))
                    continue;

                idx++;
                result.Add(new FhDoorPortal(
                    "DS_" + idx.ToString(CultureInfo.InvariantCulture),
                    a.RoomId,
                    b.RoomId,
                    center,
                    NormalizeAxis(ax, ay),
                    -System.Math.Round(ovLen * 0.5, 2),
                    System.Math.Round(ovLen * 0.5, 2))
                {
                    WallThicknessMm = 0.0
                });
            }
        }
        return result;
    }

    private static double ReadBestDoorWidthMm(FamilyInstance fi)
    {
        var candidates = new[]
        {
            fi.Symbol?.get_Parameter(BuiltInParameter.DOOR_WIDTH),
            fi.get_Parameter(BuiltInParameter.DOOR_WIDTH),
            fi.Symbol?.get_Parameter(BuiltInParameter.FAMILY_ROUGH_WIDTH_PARAM),
            fi.get_Parameter(BuiltInParameter.FAMILY_ROUGH_WIDTH_PARAM),
            fi.Symbol?.get_Parameter(BuiltInParameter.FURNITURE_WIDTH),
            fi.Symbol?.get_Parameter(BuiltInParameter.WINDOW_WIDTH)
        };
        for (var i = 0; i < candidates.Length; i++)
        {
            var val = candidates[i]?.AsDouble() ?? 0.0;
            if (val > FloorHeatingRevitPlanBuilder.MmToFeet(MinPortalWidthMm))
                return FloorHeatingRevitPlanBuilder.FeetToMm(val);
        }

        for (var i = 0; i < CustomWidthParamNames.Length; i++)
        {
            var name = CustomWidthParamNames[i];
            var p = fi.LookupParameter(name) ?? fi.Symbol?.LookupParameter(name);
            if (p is not null && p.StorageType == StorageType.Double)
            {
                var val = p.AsDouble();
                if (val > FloorHeatingRevitPlanBuilder.MmToFeet(MinPortalWidthMm))
                    return FloorHeatingRevitPlanBuilder.FeetToMm(val);
            }
        }
        return 0.0;
    }

    private static List<DocSource> CollectDocumentSources(Document hostDoc)
    {
        var list = new List<DocSource>
        {
            new("HOST", hostDoc, RevitTransform.Identity, LinkInstanceId: null)
        };
        using var linkCol = new FilteredElementCollector(hostDoc).OfClass(typeof(RevitLinkInstance));
        foreach (var e in linkCol)
        {
            if (e is not RevitLinkInstance link) continue;
            var linkDoc = link.GetLinkDocument();
            if (linkDoc is null) continue;
            list.Add(new DocSource(
                "LINK_" + link.Id.GetValue().ToString(CultureInfo.InvariantCulture),
                linkDoc,
                link.GetTotalTransform(),
                link.Id.GetValue()));
        }
        return list;
    }

    private static (DocSource? Source, Element? Element) ResolveBoundaryElement(
        Document hostDoc,
        Dictionary<long, DocSource> sourcesByLinkId,
        BoundarySegment seg)
    {
        var linkInstId = seg.ElementId?.GetValue() ?? -1;
        var linkedElemId = seg.LinkElementId?.GetValue() ?? -1;
        if (linkedElemId > 0 && sourcesByLinkId.TryGetValue(linkInstId, out var linkSrc))
        {
            return (linkSrc, linkSrc.Doc.GetElement(seg.LinkElementId));
        }
        if (seg.ElementId is not null && seg.ElementId != ElementId.InvalidElementId)
        {
            return (new DocSource("HOST", hostDoc, RevitTransform.Identity, null), hostDoc.GetElement(seg.ElementId));
        }
        return (null, null);
    }

    private static bool IsSeparatorElement(Element? elem)
    {
        if (elem?.Category is null) return false;
        var catId = elem.Category.Id.GetValue();
        return catId == (long)BuiltInCategory.OST_RoomSeparationLines ||
               catId == (long)BuiltInCategory.OST_MEPSpaceSeparationLines;
    }

    private static bool IsPortalCandidateCategory(FamilyInstance fi)
    {
        var catId = fi.Category?.Id.GetValue() ?? 0;
        return catId == (long)BuiltInCategory.OST_Doors ||
               catId == (long)BuiltInCategory.OST_Windows ||
               catId == (long)BuiltInCategory.OST_GenericModel;
    }

    private static bool IsNearFloorLevel(FamilyInstance fi, DocSource src, double floorMinZFt)
    {
        var bb = fi.get_BoundingBox(null);
        if (bb is null) return false;
        var minZ = src.Transform.OfPoint(bb.Min).Z;
        return minZ <= floorMinZFt + FloorHeatingRevitPlanBuilder.MmToFeet(450.0);
    }

    private static Room? FindRoomAnyPhase(Document doc, XYZ pt)
    {
        for (var i = doc.Phases.Size - 1; i >= 0; i--)
        {
            var r = doc.GetRoomAtPoint(pt, doc.Phases.get_Item(i));
            if (r is not null) return r;
        }
        return doc.GetRoomAtPoint(pt);
    }

    private static Space? FindSpaceAnyPhase(Document doc, XYZ pt)
    {
        for (var i = doc.Phases.Size - 1; i >= 0; i--)
        {
            var s = doc.GetSpaceAtPoint(pt, doc.Phases.get_Item(i));
            if (s is not null) return s;
        }
        return doc.GetSpaceAtPoint(pt);
    }

    private static List<RoomPoly2D> BuildRoomIndex(
        IReadOnlyList<SpatialElement> spatialElements,
        IReadOnlyDictionary<long, string> roomIdByElemId,
        IReadOnlyList<FhFloorRoom>? extractedRooms)
    {
        var byRoomId = new Dictionary<string, FhFloorRoom>(StringComparer.Ordinal);
        if (extractedRooms is not null)
        {
            for (var i = 0; i < extractedRooms.Count; i++)
                byRoomId[extractedRooms[i].RoomId] = extractedRooms[i];
        }

        var result = new List<RoomPoly2D>(spatialElements.Count);
        var defaultParams = new FhLayoutParams();
        for (var i = 0; i < spatialElements.Count; i++)
        {
            var sp = spatialElements[i];
            var eid = sp.Id.GetValue();
            if (!roomIdByElemId.TryGetValue(eid, out var roomId)) continue;
            if (!byRoomId.TryGetValue(roomId, out var fr))
            {
                try { fr = RevitFloorHeatingGeometryExtractor.ExtractFloorRoom(sp, defaultParams); }
                catch { continue; }
            }
            var (minX, minY, maxX, maxY) = ComputeBounds(fr.Boundary.Points);
            result.Add(new RoomPoly2D(
                eid,
                roomId,
                sp is Space ? FhSpatialKind.Space : FhSpatialKind.Room,
                fr.Boundary.Points,
                fr.Holes.Select(h => h.Contour.Points).ToList(),
                minX, minY, maxX, maxY));
        }
        return result;
    }

    private static (double MinZFt, double MaxZFt) ComputeFloorZRange(IReadOnlyList<SpatialElement> spatials)
    {
        var minZ = double.PositiveInfinity;
        var maxZ = double.NegativeInfinity;
        for (var i = 0; i < spatials.Count; i++)
        {
            var sp = spatials[i];
            var z = sp.Level?.Elevation ?? (sp.Location is LocationPoint lp ? lp.Point.Z : 0.0);
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }
        if (double.IsInfinity(minZ)) return (-100.0, 100.0);
        return (minZ, maxZ);
    }

    private static string? FindRoomInIndex(double x, double y, List<RoomPoly2D> roomIndex)
    {
        for (var i = 0; i < roomIndex.Count; i++)
        {
            var r = roomIndex[i];
            if (x < r.MinX || x > r.MaxX || y < r.MinY || y > r.MaxY) continue;
            if (!PointInPolygon(x, y, r.Outer)) continue;
            var insideHole = false;
            for (var h = 0; h < r.Holes.Count; h++)
            {
                if (PointInPolygon(x, y, r.Holes[h]))
                {
                    insideHole = true;
                    break;
                }
            }
            if (!insideHole) return r.RoomId;
        }
        return null;
    }

    private static bool PointInPolygon(double x, double y, IReadOnlyList<FhPoint> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var yi = poly[i].Y;
            var yj = poly[j].Y;
            if ((yi > y) != (yj > y))
            {
                var xi = poly[i].X;
                var xj = poly[j].X;
                if (x < (xj - xi) * (y - yi) / (yj - yi) + xi)
                    inside = !inside;
            }
        }
        return inside;
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) ComputeBounds(IReadOnlyList<FhPoint> pts)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        return (minX, minY, maxX, maxY);
    }

    private static void AddPortalIfUnique(List<FhDoorPortal> target, FhDoorPortal candidate)
    {
        if (HasNearbyPortalForPair(target, candidate.RoomA, candidate.RoomB, candidate.Origin))
            return;
        target.Add(candidate);
    }

    private static bool HasNearbyPortalForPair(List<FhDoorPortal> target, string roomA, string roomB, FhPoint origin)
    {
        for (var i = 0; i < target.Count; i++)
        {
            var p = target[i];
            var samePair = (string.Equals(p.RoomA, roomA, StringComparison.Ordinal) && string.Equals(p.RoomB, roomB, StringComparison.Ordinal)) ||
                           (string.Equals(p.RoomA, roomB, StringComparison.Ordinal) && string.Equals(p.RoomB, roomA, StringComparison.Ordinal));
            if (samePair && p.Origin.DistanceTo(origin) <= DuplicateCenterToleranceMm)
                return true;
        }
        return false;
    }

    private static FhPoint ToMmPoint(XYZ p) => new(
        System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(p.X), 2),
        System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(p.Y), 2));

    private static FhPoint NormalizeAxis(double ax, double ay)
    {
        if (System.Math.Abs(ay) < 1e-4)
            return new FhPoint(ax >= 0.0 ? 1.0 : -1.0, 0.0);
        if (System.Math.Abs(ax) < 1e-4)
            return new FhPoint(0.0, ay >= 0.0 ? 1.0 : -1.0);
        var len = System.Math.Sqrt(ax * ax + ay * ay);
        return len > 1e-6 ? new FhPoint(ax / len, ay / len) : new FhPoint(1.0, 0.0);
    }

    private sealed record DocSource(string Key, Document Doc, RevitTransform Transform, long? LinkInstanceId)
    {
        public bool IsLink => LinkInstanceId.HasValue;
    }

    private sealed record RoomPoly2D(
        long ElemId,
        string RoomId,
        FhSpatialKind Kind,
        IReadOnlyList<FhPoint> Outer,
        IReadOnlyList<IReadOnlyList<FhPoint>> Holes,
        double MinX,
        double MinY,
        double MaxX,
        double MaxY);

    private sealed record SeparatorEdge(string RoomId, FhPoint P0, FhPoint P1);

    private sealed class DiscoveryStats
    {
        public int HostDoors;
        public int LinkDoors;
        public int Openings;
        public int Separators;
        public int CutoutHits;
        public int SkippedByLevel;
        public int SkippedNoPair;
        public int SkippedNoGeometry;
    }
}