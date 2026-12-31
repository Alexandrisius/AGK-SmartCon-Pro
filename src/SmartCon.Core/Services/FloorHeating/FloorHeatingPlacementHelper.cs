using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Чистые геометрические вспомогательные функции для этажной раскладки тёплого пола:
/// привязка коллектора к стене под произвольным углом (<c>SE(2)</c> / <c>FM-08</c>)
/// и геометрический fallback определения наружных стен (<c>FM-04</c>).
/// </summary>
public static class FloorHeatingPlacementHelper
{
    /// <summary>
    /// Доводит стеновой коллектор до ближайшего ребра комнаты (включая наклонные стены 30°/45° и повёрнутые здания <c>SE(2)</c>),
    /// зажимает его центр от углов на <c>spanMm / 2</c> и по возможности выводит из дверных проёмов на том же ребре.
    /// Если коллектор расположен глубоко внутри помещения (&gt; 50 мм от всех стен), оставляет координаты без изменений.
    /// </summary>
    public static (FhPoint Center, FhPoint? ForwardDir) NormalizeCollectorPlacement(
        FhCollectorSettings col,
        string roomId,
        IReadOnlyList<FhPoint> boundary,
        IReadOnlyList<FhDoorPortal> doors)
    {
        if (col is null) throw new ArgumentNullException(nameof(col));
        if (boundary is null || boundary.Count < 3)
            return (col.CenterPoint, col.ForwardDir);

        var p = col.CenterPoint;
        var span = System.Math.Max(100.0, col.SpanMm);
        var half = span * 0.5;
        var area = ComputeSignedArea2(boundary);
        var ccwSign = area >= 0.0 ? 1.0 : -1.0;

        var bestDist = double.PositiveInfinity;
        var bestProj = p;
        FhPoint? bestFwd = col.ForwardDir;
        var foundEdge = false;

        for (var i = 0; i < boundary.Count; i++)
        {
            var a = boundary[i];
            var b = boundary[(i + 1) % boundary.Count];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var len = System.Math.Sqrt(dx * dx + dy * dy);
            if (len < 1.0) continue;

            var tRaw = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / (len * len);
            var tClamped = System.Math.Max(0.0, System.Math.Min(1.0, tRaw));
            var qx = a.X + tClamped * dx;
            var qy = a.Y + tClamped * dy;
            var dist = System.Math.Sqrt((p.X - qx) * (p.X - qx) + (p.Y - qy) * (p.Y - qy));

            if (dist >= bestDist) continue;
            bestDist = dist;
            foundEdge = true;

            // Для ортогональных рёбер сохраняем точные 0/±1, для наклонных — точный единичный вектор ребра (SE(2)).
            var isHoriz = System.Math.Abs(dy) <= 1e-4;
            var isVert = System.Math.Abs(dx) <= 1e-4;
            var rx = isHoriz ? (dx >= 0.0 ? 1.0 : -1.0) : (isVert ? 0.0 : dx / len);
            var ry = isVert ? (dy >= 0.0 ? 1.0 : -1.0) : (isHoriz ? 0.0 : dy / len);
            var fx = -ry * ccwSign;
            var fy = rx * ccwSign;
            bestFwd = new FhPoint(fx, fy);

            var s = tClamped * len;
            var sLo = len >= span ? half : len * 0.5;
            var sHi = len >= span ? len - half : len * 0.5;
            var sBest = System.Math.Max(sLo, System.Math.Min(sHi, s));

            if (len >= span && doors is { Count: > 0 })
            {
                var blocked = new List<(double Lo, double Hi)>();
                for (var d = 0; d < doors.Count; d++)
                {
                    var door = doors[d];
                    if (!string.Equals(door.RoomA, roomId, StringComparison.Ordinal) &&
                        !string.Equals(door.RoomB, roomId, StringComparison.Ordinal))
                        continue;

                    var dMid = new FhPoint(
                        door.Origin.X + door.Axis.X * ((door.SpanStartMm + door.SpanEndMm) * 0.5),
                        door.Origin.Y + door.Axis.Y * ((door.SpanStartMm + door.SpanEndMm) * 0.5));
                    var perpDist = System.Math.Abs((dMid.X - a.X) * fx + (dMid.Y - a.Y) * fy);
                    var align = System.Math.Abs(door.Axis.X * rx + door.Axis.Y * ry);
                    if (align < 0.99 || perpDist > door.WallThicknessMm + 2.0) continue;

                    var sDoor = (dMid.X - a.X) * rx + (dMid.Y - a.Y) * ry;
                    var dHalf = System.Math.Abs(door.SpanEndMm - door.SpanStartMm) * 0.5;
                    var lo = sDoor - dHalf;
                    var hi = sDoor + dHalf;
                    if (hi <= 0.0 || lo >= len) continue;
                    blocked.Add((System.Math.Max(0.0, lo), System.Math.Min(len, hi)));
                }

                if (blocked.Count > 0)
                {
                    var hits = blocked.Any(iv => sBest + half > iv.Lo + 0.5 && sBest - half < iv.Hi - 0.5);
                    if (hits)
                    {
                        blocked.Sort((x, y) => x.Lo.CompareTo(y.Lo));
                        var free = new List<(double Lo, double Hi)>();
                        var cursor = 0.0;
                        foreach (var iv in blocked)
                        {
                            if (iv.Lo - cursor >= span - 0.01) free.Add((cursor, iv.Lo));
                            cursor = System.Math.Max(cursor, iv.Hi);
                        }
                        if (len - cursor >= span - 0.01) free.Add((cursor, len));

                        var bestFree = double.NaN;
                        var bestDelta = double.PositiveInfinity;
                        foreach (var iv in free)
                        {
                            var cand = System.Math.Max(iv.Lo + half, System.Math.Min(iv.Hi - half, s));
                            var delta = System.Math.Abs(cand - s);
                            if (delta < bestDelta)
                            {
                                bestDelta = delta;
                                bestFree = cand;
                            }
                        }
                        if (!double.IsNaN(bestFree)) sBest = bestFree;
                    }
                }
            }

            // Для горизонтальных/вертикальных стен фиксируем перпендикулярную координату без дрейфа.
            var px = isVert ? a.X : a.X + sBest * rx;
            var py = isHoriz ? a.Y : a.Y + sBest * ry;
            bestProj = new FhPoint(px, py);
        }

        if (!foundEdge || bestDist > 50.0)
            return (col.CenterPoint, col.ForwardDir);

        return (bestProj, bestFwd);
    }

    /// <summary>
    /// Геометрический fallback определения наружных граней комнат для моделей Revit,
    /// в которых у стен не заполнено свойство <c>WallFunction.Exterior</c> / <c>Curtain</c> и нет окон.
    /// Ребро считается наружным, если с внешней стороны в диапазоне перегородки (120–420 мм) нет других
    /// выбранных помещений и на ребре не лежит внутренняя дверь между помещениями.
    /// </summary>
    public static Dictionary<string, IReadOnlyList<int>> DetectGeometricExteriorEdges(
        IReadOnlyList<(string RoomId, IReadOnlyList<FhPoint> Boundary)> rooms,
        IReadOnlyList<FhDoorPortal>? doors)
    {
        var result = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
        if (rooms is null || rooms.Count == 0)
            return result;

        var probeOffsetsMm = new[] { 120.0, 280.0, 420.0 };
        var probeFracs = new[] { 0.25, 0.50, 0.75 };

        for (var rIdx = 0; rIdx < rooms.Count; rIdx++)
        {
            var (roomId, pts) = rooms[rIdx];
            if (pts is null || pts.Count < 3)
            {
                result[roomId] = Array.Empty<int>();
                continue;
            }

            var ccwSign = ComputeSignedArea2(pts) >= 0.0 ? 1.0 : -1.0;
            var extIndices = new List<int>();

            for (var ei = 0; ei < pts.Count; ei++)
            {
                var a = pts[ei];
                var b = pts[(ei + 1) % pts.Count];
                var dx = b.X - a.X;
                var dy = b.Y - a.Y;
                var len = System.Math.Sqrt(dx * dx + dy * dy);
                if (len < 300.0) continue;

                var rx = dx / len;
                var ry = dy / len;
                // Внешняя нормаль противоположна внутренней (-ry*ccwSign, rx*ccwSign).
                var outNx = ry * ccwSign;
                var outNy = -rx * ccwSign;

                if (HasInternalDoorOnEdge(roomId, a, rx, ry, len, outNx, outNy, doors))
                    continue;

                var hitsOtherRoom = false;
                for (var fi = 0; fi < probeFracs.Length && !hitsOtherRoom; fi++)
                {
                    var bx = a.X + dx * probeFracs[fi];
                    var by = a.Y + dy * probeFracs[fi];
                    for (var oi = 0; oi < probeOffsetsMm.Length && !hitsOtherRoom; oi++)
                    {
                        var px = bx + outNx * probeOffsetsMm[oi];
                        var py = by + outNy * probeOffsetsMm[oi];
                        for (var other = 0; other < rooms.Count; other++)
                        {
                            if (other == rIdx) continue;
                            var otherPts = rooms[other].Boundary;
                            if (otherPts is { Count: >= 3 } && PointInPolygon(px, py, otherPts))
                            {
                                hitsOtherRoom = true;
                                break;
                            }
                        }
                    }
                }

                if (!hitsOtherRoom)
                    extIndices.Add(ei);
            }

            result[roomId] = extIndices;
        }

        return result;
    }

    /// <summary>Вычисляет удвоенную знаковую площадь полигона (положительная для обхода против часовой стрелки).</summary>
    private static double ComputeSignedArea2(IReadOnlyList<FhPoint> pts)
    {
        var area = 0.0;
        for (var i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            area += a.X * b.Y - b.X * a.Y;
        }
        return area;
    }

    /// <summary>Проверяет, находится ли на данном ребре внутренний дверной проём к другому выбранному помещению.</summary>
    private static bool HasInternalDoorOnEdge(
        string roomId,
        FhPoint a,
        double rx,
        double ry,
        double edgeLen,
        double outNx,
        double outNy,
        IReadOnlyList<FhDoorPortal>? doors)
    {
        if (doors is null || doors.Count == 0)
            return false;

        for (var d = 0; d < doors.Count; d++)
        {
            var door = doors[d];
            if (!string.Equals(door.RoomA, roomId, StringComparison.Ordinal) &&
                !string.Equals(door.RoomB, roomId, StringComparison.Ordinal))
                continue;

            var align = System.Math.Abs(door.Axis.X * rx + door.Axis.Y * ry);
            if (align < 0.95) continue;

            var midS = (door.SpanStartMm + door.SpanEndMm) * 0.5;
            var dMidX = door.Origin.X + door.Axis.X * midS;
            var dMidY = door.Origin.Y + door.Axis.Y * midS;
            var perp = System.Math.Abs((dMidX - a.X) * outNx + (dMidY - a.Y) * outNy);
            if (perp > door.WallThicknessMm + 60.0) continue;

            var along = (dMidX - a.X) * rx + (dMidY - a.Y) * ry;
            if (along >= -50.0 && along <= edgeLen + 50.0)
                return true;
        }
        return false;
    }

    /// <summary>Выполняет классический ray-casting тест попадания точки внутрь простого полигона.</summary>
    private static bool PointInPolygon(double px, double py, IReadOnlyList<FhPoint> pts)
    {
        var inside = false;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
        {
            var xi = pts[i].X;
            var yi = pts[i].Y;
            var xj = pts[j].X;
            var yj = pts[j].Y;
            var intersect = ((yi > py) != (yj > py)) &&
                            (px < (xj - xi) * (py - yi) / ((yj - yi) == 0.0 ? 1e-9 : (yj - yi)) + xi);
            if (intersect) inside = !inside;
        }
        return inside;
    }
}
