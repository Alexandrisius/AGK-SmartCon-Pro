using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Извлекает геометрию контуров, отверстий и дверных проёмов из модели Revit
/// для расчёта водяного тёплого пола в <see cref="Core.Services.Interfaces.IFloorHeatingCoreAdapter"/>.
/// Поддерживает одинаково архитектурные помещения (<see cref="Room"/>) и инженерные пространства (<see cref="Space"/>)
/// через общий базовый класс <see cref="SpatialElement"/>.
/// </summary>
public static class RevitFloorHeatingGeometryExtractor
{
    private const double MinEdgeLengthMm = 1.0;

    /// <summary>
    /// Извлекает внешний контур и внутренние отверстия (колонны/шахты) одного <see cref="SpatialElement"/> в миллиметрах.
    /// </summary>
    /// <param name="spatial">Помещение (<see cref="Room"/>) или пространство (<see cref="Space"/>) с замкнутым контуром.</param>
    /// <param name="defaultParams">Параметры раскладки для данного помещения.</param>
    /// <param name="isHeated">Греется ли данное помещение (по умолчанию <c>true</c>).</param>
    /// <param name="collectorId">Идентификатор обслуживающего коллектора.</param>
    /// <param name="boundaryLocation">
    /// Способ извлечения границы: по умолчанию <see cref="SpatialElementBoundaryLocation.Finish"/>
    /// (чистые грани отделки в паре с <see cref="FhDoorPortal.WallThicknessMm"/>).
    /// </param>
    /// <returns>Модель <see cref="FhFloorRoom"/> для графа этажа.</returns>
    public static FhFloorRoom ExtractFloorRoom(
        SpatialElement spatial,
        FhLayoutParams defaultParams,
        bool isHeated = true,
        string collectorId = "C1",
        SpatialElementBoundaryLocation boundaryLocation = SpatialElementBoundaryLocation.Finish)
    {
        if (spatial is null) throw new ArgumentNullException(nameof(spatial));
        if (defaultParams is null) throw new ArgumentNullException(nameof(defaultParams));

        var options = new SpatialElementBoundaryOptions
        {
            SpatialElementBoundaryLocation = boundaryLocation
        };
        var loops = spatial.GetBoundarySegments(options);
        if (loops is null || loops.Count == 0)
        {
            throw new InvalidOperationException(
                "Элемент '" + spatial.Name + "' (Id=" + spatial.Id.GetValue().ToString(CultureInfo.InvariantCulture) +
                ") не имеет замкнутой границы.");
        }

        // Выбираем наибольший по модулю знаковой площади контур как внешний, остальные — как отверстия.
        // Одновременно извлекаем признак наружной стены/витража/окна для каждого ребра (FM-04).
        var doc = spatial.Document;
        var exteriorCache = new Dictionary<(int DocHash, long WallId), bool>();
        var converted = new List<(FhContour Contour, IReadOnlyList<bool> EdgeExterior, double AbsArea)>(loops.Count);
        for (var i = 0; i < loops.Count; i++)
        {
            var (contour, edgeExt) = ConvertBoundaryLoopToMm(doc, loops[i], exteriorCache);
            if (contour.Points.Count < 3) continue;
            converted.Add((contour, edgeExt, System.Math.Abs(ComputeSignedAreaMm2(contour.Points))));
        }

        if (converted.Count == 0)
        {
            throw new InvalidOperationException(
                "Не удалось извлечь корректные полигоны границы для '" + spatial.Name + "'.");
        }

        converted.Sort((a, b) => b.AbsArea.CompareTo(a.AbsArea));
        var roomId = BuildStableRoomId(spatial);
        var (outer, outerExterior) = EnsureCcwWithEdgeFlags(converted[0].Contour, converted[0].EdgeExterior);
        IReadOnlyList<FhEdgeMeta>? boundaryEdges = null;
        if (outerExterior.Count == outer.Points.Count && outerExterior.Any(x => x))
        {
            var metas = new List<FhEdgeMeta>(outer.Points.Count);
            for (var ei = 0; ei < outer.Points.Count; ei++)
                metas.Add(new FhEdgeMeta(ei, IsExteriorWall: outerExterior[ei]));
            boundaryEdges = metas;
        }

        var holes = new List<FhHole>(System.Math.Max(0, converted.Count - 1));
        for (var i = 1; i < converted.Count; i++)
        {
            var holeContour = EnsureCw(converted[i].Contour);
            holes.Add(new FhHole(roomId + "_H" + i.ToString(CultureInfo.InvariantCulture), holeContour, FhHoleKind.StructuralColumn));
        }

        return new FhFloorRoom(roomId, outer, holes, defaultParams, isHeated, boundaryEdges)
        {
            CollectorId = collectorId
        };
    }

    /// <summary>
    /// Измеряет максимальную полутолщину наружных и внутренних граничащих стен (<see cref="Wall.Width"/>)
    /// по выбранным помещениям/пространствам. Нужно при передаче границ по <c>Center</c>, чтобы
    /// отступ труб от оси стены гарантированно выходил за чистовую грань стены.
    /// </summary>
    public static (double ExteriorHalfMm, double InteriorHalfMm) EstimateWallHalfThicknessMm(
        Document doc,
        IReadOnlyList<SpatialElement> spatialElements)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (spatialElements is null || spatialElements.Count == 0) return (0.0, 0.0);

        var options = new SpatialElementBoundaryOptions
        {
            SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Center
        };

        var maxExtHalfMm = 0.0;
        var maxIntHalfMm = 0.0;
        var maxAnyHalfMm = 0.0;
        var visitedWalls = new HashSet<long>();

        for (var i = 0; i < spatialElements.Count; i++)
        {
            var loops = spatialElements[i].GetBoundarySegments(options);
            if (loops is null) continue;
            for (var l = 0; l < loops.Count; l++)
            {
                var segs = loops[l];
                for (var s = 0; s < segs.Count; s++)
                {
                    var elemId = segs[s].ElementId;
                    var linkElemId = segs[s].LinkElementId;
                    Wall? wall = null;
                    if (elemId is not null && elemId != ElementId.InvalidElementId)
                    {
                        var hostElem = doc.GetElement(elemId);
                        if (hostElem is Wall hw)
                            wall = hw;
                        else if (hostElem is RevitLinkInstance link && linkElemId is not null && linkElemId != ElementId.InvalidElementId)
                            wall = link.GetLinkDocument()?.GetElement(linkElemId) as Wall;
                    }
                    if (wall is null) continue;
                    var key = (wall.Document.Title.GetHashCode() * 397L) ^ wall.Id.GetValue();
                    if (!visitedWalls.Add(key)) continue;

                    var halfMm = FloorHeatingRevitPlanBuilder.FeetToMm(wall.Width) * 0.5;
                    if (halfMm <= 0.0) continue;
                    if (halfMm > maxAnyHalfMm) maxAnyHalfMm = halfMm;

                    if (wall.WallType?.Function == WallFunction.Exterior)
                    {
                        if (halfMm > maxExtHalfMm) maxExtHalfMm = halfMm;
                    }
                    else if (halfMm > maxIntHalfMm)
                    {
                        maxIntHalfMm = halfMm;
                    }
                }
            }
        }

        // Если наружные/внутренние функции стен в шаблоне не разделены, используем общую полутолщину.
        if (maxExtHalfMm <= 0.0) maxExtHalfMm = maxAnyHalfMm;
        if (maxIntHalfMm <= 0.0) maxIntHalfMm = maxAnyHalfMm;
        return (System.Math.Round(maxExtHalfMm, 1), System.Math.Round(maxIntHalfMm, 1));
    }

    /// <summary>
    /// Возвращает стабильный строковый идентификатор помещения/пространства (использует <see cref="ElementIdCompat.GetValue"/>, I-05).
    /// </summary>
    public static string BuildStableRoomId(SpatialElement spatial)
    {
        if (spatial is null) throw new ArgumentNullException(nameof(spatial));
        var number = spatial.Number;
        var id = spatial.Id.GetValue().ToString(CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(number) ? "R_" + id : "R_" + number.Trim() + "_" + id;
    }

    /// <summary>
    /// Считывает отопительную нагрузку пространства (<see cref="Space"/>) в ваттах:
    /// сначала проектную (<c>ROOM_DESIGN_HEATING_LOAD_PARAM</c>), затем расчётную
    /// (<c>ROOM_CALCULATED_HEATING_LOAD_PARAM</c>). Возвращает <c>null</c>, если значение не задано или ≤ 0.
    /// </summary>
    public static double? TryReadSpaceHeatingLoadWatts(SpatialElement spatial)
    {
        if (spatial is not Space) return null;

        var bipCandidates = new[]
        {
            BuiltInParameter.ROOM_DESIGN_HEATING_LOAD_PARAM,
            BuiltInParameter.ROOM_CALCULATED_HEATING_LOAD_PARAM
        };

        for (var i = 0; i < bipCandidates.Length; i++)
        {
            var param = spatial.get_Parameter(bipCandidates[i]);
            if (param is null || param.StorageType != StorageType.Double || !param.HasValue) continue;
            var raw = param.AsDouble();
            if (raw <= 1e-6) continue;

            double watts;
#if REVIT2021_OR_GREATER
            watts = UnitUtils.ConvertFromInternalUnits(raw, UnitTypeId.Watts);
#else
            watts = UnitUtils.ConvertFromInternalUnits(raw, DisplayUnitType.DUT_WATTS);
#endif
            if (watts > 0.5)
                return System.Math.Round(watts, 0);
        }

        return null;
    }

    /// <summary>
    /// Собирает полный граф этажа <see cref="FhFloorGraph"/> по выбранным <see cref="Room"/> или <see cref="Space"/>,
    /// заданной точке коллектора и найденным дверям (либо явно переданному списку <paramref name="explicitDoors"/>).
    /// </summary>
    public static FhFloorGraph ExtractFloorGraph(
        Document doc,
        IReadOnlyList<SpatialElement> spatialElements,
        SpatialElement collectorHost,
        FhPoint collectorPointMm,
        FhLayoutParams defaultParams,
        double collectorSpanMm = 600.0,
        FhPoint? collectorForwardDir = null,
        FhFloorRoutingMode mode = FhFloorRoutingMode.DualLayerSubSlab,
        double elevationShiftMm = 100.0,
        ICollection<long>? unheatedElementIds = null,
        IReadOnlyList<FhDoorPortal>? explicitDoors = null,
        SpatialElementBoundaryLocation boundaryLocation = SpatialElementBoundaryLocation.Finish)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (spatialElements is null || spatialElements.Count == 0)
            throw new ArgumentException("Список помещений/пространств пуст.", nameof(spatialElements));
        if (collectorHost is null) throw new ArgumentNullException(nameof(collectorHost));
        if (defaultParams is null) throw new ArgumentNullException(nameof(defaultParams));

        var collectorHostId = collectorHost.Id.GetValue();
        var hostIncluded = false;
        var roomIdByElemId = new Dictionary<long, string>(spatialElements.Count);
        var rooms = new List<FhFloorRoom>(spatialElements.Count);
        for (var i = 0; i < spatialElements.Count; i++)
        {
            var sp = spatialElements[i];
            var spId = sp.Id.GetValue();
            if (spId == collectorHostId) hostIncluded = true;
            var isHeated = unheatedElementIds is null || !unheatedElementIds.Contains(spId);
            var room = ExtractFloorRoom(sp, defaultParams, isHeated, "C1", boundaryLocation);
            rooms.Add(room);
            roomIdByElemId[spId] = room.RoomId;
        }

        if (!hostIncluded)
        {
            throw new ArgumentException(
                "Помещение/пространство коллектора '" + collectorHost.Name + "' должно входить в список выбранных элементов.",
                nameof(collectorHost));
        }

        var collectorRoomId = BuildStableRoomId(collectorHost);
        var collector = new FhFloorCollector(
            collectorRoomId,
            collectorPointMm,
            collectorSpanMm,
            PortPitchMm: 50.0,
            OuterLeadDepthMm: 0.0,
            ForwardDir: collectorForwardDir)
        {
            CollectorId = "C1"
        };

        var includeWallThickness = boundaryLocation == SpatialElementBoundaryLocation.Finish;
        var doors = explicitDoors ?? RevitFloorHeatingDoorDiscovery.Discover(
            doc, spatialElements, roomIdByElemId, rooms, includeWallThickness);
        return new FhFloorGraph(
            collector,
            rooms,
            doors,
            mode,
            GridOrigin: new FhPoint(0.0, 0.0),
            ElevationShiftMm: elevationShiftMm)
        {
            Collectors = [collector],
            SBendProfile = defaultParams.SBendProfile
        };
    }

    /// <summary>
    /// Автоматически находит двери, проёмы и разделители помещений, соединяющие пары выбранных <see cref="Room"/> или <see cref="Space"/>
    /// (включая связанные файлы <see cref="RevitLinkInstance"/>), используя универсальный 4-уровневый детектор
    /// <see cref="RevitFloorHeatingDoorDiscovery"/>.
    /// </summary>
    public static IReadOnlyList<FhDoorPortal> DiscoverDoorPortals(
        Document doc,
        IReadOnlyDictionary<long, string> selectedRoomIdByElemId,
        bool includeWallThickness = true)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (selectedRoomIdByElemId is null || selectedRoomIdByElemId.Count == 0)
            return Array.Empty<FhDoorPortal>();

        var spatials = new List<SpatialElement>(selectedRoomIdByElemId.Count);
        foreach (var id in selectedRoomIdByElemId.Keys)
        {
            if (doc.GetElement(ElementIdCompat.Create(id)) is SpatialElement sp)
                spatials.Add(sp);
        }
        return RevitFloorHeatingDoorDiscovery.Discover(
            doc, spatials, selectedRoomIdByElemId, extractedRooms: null, includeWallThickness);
    }

    /// <summary>
    /// Расширенная перегрузка поиска порталов с передачей уже извлечённых контуров помещений (без повторного вызова <c>GetBoundarySegments</c>).
    /// </summary>
    public static IReadOnlyList<FhDoorPortal> DiscoverDoorPortals(
        Document doc,
        IReadOnlyList<SpatialElement> spatialElements,
        IReadOnlyDictionary<long, string> selectedRoomIdByElemId,
        IReadOnlyList<FhFloorRoom>? extractedRooms = null,
        bool includeWallThickness = true)
    {
        if (doc is null) throw new ArgumentNullException(nameof(doc));
        if (spatialElements is null || spatialElements.Count == 0)
            return Array.Empty<FhDoorPortal>();

        return RevitFloorHeatingDoorDiscovery.Discover(
            doc, spatialElements, selectedRoomIdByElemId, extractedRooms, includeWallThickness);
    }

    private static (FhContour Contour, IReadOnlyList<bool> EdgeExterior) ConvertBoundaryLoopToMm(
        Document? doc,
        IList<BoundarySegment> segments,
        Dictionary<(int DocHash, long WallId), bool> exteriorCache)
    {
        var pts = new List<FhPoint>(segments.Count);
        var edgeExt = new List<bool>(segments.Count);
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            var curve = seg.GetCurve();
            if (curve is null) continue;
            var isExt = IsExteriorBoundarySegment(doc, seg, exteriorCache);

            // Для прямых отрезков берём только начало; для дуг/сплайнов выполняем простую тесселяцию (без конечной точки, совместимо с net48).
            if (curve is Line)
            {
                AppendPointMm(pts, edgeExt, curve.GetEndPoint(0), isExt);
            }
            else
            {
                var tess = curve.Tessellate();
                for (var k = 0; k < tess.Count - 1; k++)
                    AppendPointMm(pts, edgeExt, tess[k], isExt);
            }
        }

        if (pts.Count > 1 && pts[pts.Count - 1].DistanceTo(pts[0]) < MinEdgeLengthMm)
        {
            pts.RemoveAt(pts.Count - 1);
            edgeExt.RemoveAt(edgeExt.Count - 1);
        }

        return SimplifyCollinearWithFlags(pts, edgeExt);
    }

    /// <summary>
    /// Определяет, соответствует ли граничный сегмент помещения наружной стене, витражу (<see cref="WallKind.Curtain"/>)
    /// либо стене со вставленными окнами (<see cref="BuiltInCategory.OST_Windows"/>), включая связанные модели <see cref="RevitLinkInstance"/>.
    /// </summary>
    private static bool IsExteriorBoundarySegment(
        Document? doc,
        BoundarySegment seg,
        Dictionary<(int DocHash, long WallId), bool> cache)
    {
        if (doc is null)
            return false;

        var elemId = seg.ElementId;
        if (elemId is null || elemId == ElementId.InvalidElementId)
            return false;

        Wall? wall = null;
        var hostElem = doc.GetElement(elemId);
        if (hostElem is Wall hw)
        {
            wall = hw;
        }
        else if (hostElem is RevitLinkInstance link &&
                 seg.LinkElementId is not null &&
                 seg.LinkElementId != ElementId.InvalidElementId)
        {
            wall = link.GetLinkDocument()?.GetElement(seg.LinkElementId) as Wall;
        }

        if (wall is null)
            return false;

        var key = (wall.Document.Title.GetHashCode(), wall.Id.GetValue());
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var result = wall.WallType?.Function == WallFunction.Exterior ||
                     wall.WallType?.Kind == WallKind.Curtain ||
                     HasInsertedWindows(wall);
        cache[key] = result;
        return result;
    }

    /// <summary>Проверяет наличие вставленных окон в стене (резервный признак наружной стены, если архитектор не заполнил Function).</summary>
    private static bool HasInsertedWindows(Wall wall)
    {
        try
        {
            var inserts = wall.FindInserts(true, false, false, false);
            if (inserts is null || inserts.Count == 0)
                return false;

            var wallDoc = wall.Document;
            const long windowCatId = (long)BuiltInCategory.OST_Windows;
            for (var i = 0; i < inserts.Count; i++)
            {
                var ins = wallDoc.GetElement(inserts[i]);
                if (ins?.Category is not null && ins.Category.Id.GetValue() == windowCatId)
                    return true;
            }
        }
        catch
        {
            // Для отдельных виртуальных/связанных стен FindInserts может быть недоступен.
        }
        return false;
    }

    /// <summary>
    /// Упрощает коллинеарные последовательные рёбра полигона, точно сохраняя признак
    /// <c>isExterior</c> для каждого итогового ребра <c>(pts[k] → pts[(k+1)%n])</c>.
    /// </summary>
    internal static (FhContour Contour, IReadOnlyList<bool> EdgeExterior) SimplifyCollinearWithFlags(
        List<FhPoint> pts,
        List<bool> edgeExt)
    {
        var changed = true;
        while (changed && pts.Count > 3)
        {
            changed = false;
            for (var i = 0; i < pts.Count; i++)
            {
                var prevIdx = (i + pts.Count - 1) % pts.Count;
                var prev = pts[prevIdx];
                var curr = pts[i];
                var next = pts[(i + 1) % pts.Count];
                var v1x = curr.X - prev.X;
                var v1y = curr.Y - prev.Y;
                var v2x = next.X - curr.X;
                var v2y = next.Y - curr.Y;
                var l1 = System.Math.Sqrt(v1x * v1x + v1y * v1y);
                var l2 = System.Math.Sqrt(v2x * v2x + v2y * v2y);
                if (l1 < 1e-6 || l2 < 1e-6) continue;
                var cross = System.Math.Abs(v1x * v2y - v1y * v2x) / (l1 * l2);
                var dot = (v1x * v2x + v1y * v2y) / (l1 * l2);
                if (cross < 1e-4 && dot > 0.9999)
                {
                    // Объединяем два коллинеарных ребра (prevIdx и i) в одно ребро prevIdx.
                    edgeExt[prevIdx] = edgeExt[prevIdx] || edgeExt[i];
                    pts.RemoveAt(i);
                    edgeExt.RemoveAt(i);
                    changed = true;
                    break;
                }
            }
        }
        return (new FhContour(pts), edgeExt);
    }

    private static void AppendPointMm(List<FhPoint> pts, List<bool> edgeExt, XYZ p, bool isExterior)
    {
        // Округление до 0.01 мм убирает шум обратного преобразования футы↔мм (IEEE 754 ~1e-12).
        var ptMm = new FhPoint(
            System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(p.X), 2),
            System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(p.Y), 2));
        if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(ptMm) >= MinEdgeLengthMm)
        {
            pts.Add(ptMm);
            edgeExt.Add(isExterior);
        }
        else if (edgeExt.Count > 0)
        {
            // Предыдущий сегмент вырожден (< 1 мм) и схлопывается в текущую вершину —
            // итоговое ребро от этой вершины принадлежит новому сегменту и получает его истинный флаг.
            edgeExt[edgeExt.Count - 1] = isExterior;
        }
    }

    private static double ComputeSignedAreaMm2(IReadOnlyList<FhPoint> pts)
    {
        var sum = 0.0;
        for (var i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return 0.5 * sum;
    }

    /// <summary>
    /// Гарантирует обход контура против часовой стрелки (CCW) с точным переиндексированием массива флагов рёбер.
    /// При развороте вершин новое ребро <c>k</c> (<c>newPts[k] → newPts[(k+1)%n]</c>) соответствует исходному ребру <c>(n - 2 - k + n) % n</c>.
    /// </summary>
    internal static (FhContour Contour, IReadOnlyList<bool> EdgeExterior) EnsureCcwWithEdgeFlags(
        FhContour contour,
        IReadOnlyList<bool> edgeExt)
    {
        if (ComputeSignedAreaMm2(contour.Points) >= 0.0)
            return (contour, edgeExt);

        var n = contour.Points.Count;
        var revPts = new FhPoint[n];
        var revExt = new bool[n];
        for (var k = 0; k < n; k++)
        {
            revPts[k] = contour.Points[n - 1 - k];
            if (edgeExt.Count == n)
                revExt[k] = edgeExt[(n - 2 - k + n) % n];
        }
        return (new FhContour(revPts), revExt);
    }

    private static FhContour EnsureCw(FhContour contour) =>
        ComputeSignedAreaMm2(contour.Points) <= 0.0
            ? contour
            : new FhContour(contour.Points.Reverse().ToArray());
}
