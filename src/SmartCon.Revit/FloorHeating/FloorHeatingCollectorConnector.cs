using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Информация о построенном контуре для автоподключения к реальному коллектору Revit.
/// </summary>
public sealed record FhCollectorConnectionTarget(
    string CollectorId,
    int CircuitIndex,
    IReadOnlyList<long> CreatedElementIds);

/// <summary>
/// Универсальный анализатор и автоподключатель произвольного коллекторного шкафа Revit
/// (<c>OST_MechanicalEquipment</c> / <c>OST_PipeAccessory</c>) к контурам водяного тёплого пола.
/// Не зависит от имён параметров конкретного производителя (работает по физическим <see cref="Connector"/>).
/// Трассировка 3D-узла подключения вынесена в <c>FloorHeatingCollectorConnector.Routing.cs</c>.
/// </summary>
public static partial class FloorHeatingCollectorConnector
{
    private const double MinLoopPipeSpacingMm = 20.0;

    /// <summary>
    /// Запрашивает у пользователя выбор коллектора в активном виде Revit и считывает его координаты,
    /// реальное число пар выходов, ширину створа, шаг портов и комнату расположения.
    /// </summary>
    public static FhCollectorSettings? PickAndAnalyze(
        UIDocument uiDoc,
        IReadOnlyList<(string RoomId, IReadOnlyList<FhPoint> Boundary)> rooms)
    {
        if (uiDoc is null) throw new ArgumentNullException(nameof(uiDoc));
        try
        {
            var picked = uiDoc.Selection.PickObject(
                ObjectType.Element,
                new CollectorSelectionFilter(),
                "Выберите коллектор тёплого пола в модели Revit (Esc — отмена)");
            if (uiDoc.Document.GetElement(picked.ElementId) is not FamilyInstance inst)
                return null;

            return AnalyzeCollector(inst, rooms);
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Анализирует произвольное семейство коллектора по физическим трубным коннекторам:
    /// отсекает магистральные торцевые входы, группирует контуры на подачу/обратку и сортирует вдоль оси гребёнки.
    /// </summary>
    public static FhCollectorSettings? AnalyzeCollector(
        FamilyInstance inst,
        IReadOnlyList<(string RoomId, IReadOnlyList<FhPoint> Boundary)> rooms)
    {
        var (supply, ret, axisHost, centerFt, spanMm, pitchMm) = ExtractPortPairs(inst);
        if (supply.Count == 0 || ret.Count == 0)
        {
            SmartConLogger.Warn(
                "У выбранного элемента '" + inst.Name + "' не найдена пара рядов трубных коннекторов.");
            return null;
        }

        var centerMm = new FhPoint(
            System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(centerFt.X), 2),
            System.Math.Round(FloorHeatingRevitPlanBuilder.FeetToMm(centerFt.Y), 2));

        // Определяем комнату, содержащую коллектор (или ближайшую к нему).
        var roomId = FindContainingOrNearestRoomId(centerMm, rooms);
        var normal = new FhPoint(-axisHost.Y, axisHost.X);

        // Выбираем сторону нормали, направленную внутрь комнаты (от стены к центру помещения).
        IReadOnlyList<FhPoint>? hostBoundary = null;
        for (var i = 0; i < rooms.Count; i++)
        {
            if (string.Equals(rooms[i].RoomId, roomId, StringComparison.Ordinal))
            {
                hostBoundary = rooms[i].Boundary;
                break;
            }
        }
        if (hostBoundary is not null && hostBoundary.Count >= 3)
        {
            var rx = hostBoundary.Average(p => p.X) - centerMm.X;
            var ry = hostBoundary.Average(p => p.Y) - centerMm.Y;
            if (rx * normal.X + ry * normal.Y < 0.0)
                normal = new FhPoint(-normal.X, -normal.Y);
        }

        var pairCount = System.Math.Min(supply.Count, ret.Count);
        var effectivePitchMm = System.Math.Max(50.0, System.Math.Round(pitchMm / 10.0) * 10.0);
        // Ширину створа для ядра и превью считаем строго от числа контуров (единая формула с UI),
        // а не от физической дистанции между евроконусами семейства (у Серия 75А это всего 700 мм).
        var routingSpanMm = System.Math.Ceiling(((2 * System.Math.Max(2, pairCount) - 1) * effectivePitchMm + 16.0 + 150.0) / 50.0) * 50.0;
        SmartConLogger.Info(
            "FloorHeating collector picked: name='" + inst.Name +
            "', id=" + inst.Id.GetValue() +
            ", pairs=" + pairCount +
            ", physSpanMm=" + spanMm.ToString("0") +
            ", routingSpanMm=" + routingSpanMm.ToString("0") +
            ", pitchMm=" + effectivePitchMm.ToString("0") +
            ", room=" + roomId);

        return new FhCollectorSettings
        {
            CollectorId = "C1",
            DisplayName = inst.Name,
            RoomId = roomId,
            CenterPoint = centerMm,
            SpanMm = routingSpanMm,
            PortPitchMm = effectivePitchMm,
            MaxCircuits = pairCount,
            ForwardDir = normal,
            LinkedElementId = inst.Id.GetValue(),
            LinkedUniqueId = inst.UniqueId
        };
    }

    /// <summary>
    /// Извлекает пары портов подачи и обратки, вычисляя ось гребёнки СТРОГО по одному ряду портов,
    /// чтобы смещение между рядами по глубине (25 мм) не давало ложный наклон оси (например 2.6°).
    /// </summary>
    private static (List<Connector> Supply, List<Connector> Return, XYZ AxisHost, XYZ CenterFt, double SpanMm, double PitchMm) ExtractPortPairs(FamilyInstance inst)
    {
        var all = new List<Connector>();
        var mgr = inst.MEPModel?.ConnectorManager;
        if (mgr is null)
            return (all, new List<Connector>(), XYZ.BasisX, XYZ.Zero, 600.0, 50.0);

        foreach (Connector c in mgr.Connectors)
        {
            if (c.Domain == Domain.DomainPiping && c.ConnectorType == ConnectorType.End)
                all.Add(c);
        }
        if (all.Count < 2)
            return (new List<Connector>(), new List<Connector>(), XYZ.BasisX, XYZ.Zero, 600.0, 50.0);

        // Отбираем самую многочисленную группу по диаметру (отсекаем магистральные входы DN20/DN25!).
        var loopGroup = all
            .GroupBy(c => System.Math.Round(c.Radius * 2.0 * 304.8, 0))
            .OrderByDescending(g => g.Count())
            .First()
            .ToList();

        var centerFt = new XYZ(
            loopGroup.Average(c => c.Origin.X),
            loopGroup.Average(c => c.Origin.Y),
            loopGroup.Average(c => c.Origin.Z));

        // Сначала разделяем на подачу и обратку (по типу системы или по высоте Z), и только потом
        // считаем продольную ось строго по одному ряду, исключая паразитный угол между передней и задней гребёнками.
        var sup = loopGroup.Where(c => c.PipeSystemType == PipeSystemType.SupplyHydronic).ToList();
        var ret = loopGroup.Where(c => c.PipeSystemType == PipeSystemType.ReturnHydronic).ToList();
        if (sup.Count == 0 || ret.Count == 0)
        {
            var avgZ = loopGroup.Average(c => c.Origin.Z);
            sup = loopGroup.Where(c => c.Origin.Z >= avgZ).ToList();
            ret = loopGroup.Where(c => c.Origin.Z < avgZ).ToList();
        }

        XYZ axis;
        if (sup.Count >= 2)
        {
            axis = ComputePrincipalAxisXY(sup);
        }
        else if (ret.Count >= 2)
        {
            axis = ComputePrincipalAxisXY(ret);
        }
        else
        {
            axis = ComputePrincipalAxisXY(loopGroup);
        }

        // Последний резерв (если оба ряда лежат на одной высоте без классификации системы).
        if (sup.Count == 0 || ret.Count == 0)
        {
            var sortedAll = loopGroup.OrderBy(c => DotXY(c.Origin - centerFt, axis)).ToList();
            sup = sortedAll.Where((_, idx) => idx % 2 == 0).ToList();
            ret = sortedAll.Where((_, idx) => idx % 2 == 1).ToList();
        }

        sup.Sort((a, b) => DotXY(a.Origin - centerFt, axis).CompareTo(DotXY(b.Origin - centerFt, axis)));
        ret.Sort((a, b) => DotXY(a.Origin - centerFt, axis).CompareTo(DotXY(b.Origin - centerFt, axis)));

        var minU = loopGroup.Min(c => DotXY(c.Origin - centerFt, axis));
        var maxU = loopGroup.Max(c => DotXY(c.Origin - centerFt, axis));
        var spanMm = FloorHeatingRevitPlanBuilder.FeetToMm(maxU - minU) + 150.0;

        var pitchMm = 50.0;
        if (sup.Count >= 2)
        {
            var diffs = new List<double>(sup.Count - 1);
            for (var i = 1; i < sup.Count; i++)
            {
                var d = FloorHeatingRevitPlanBuilder.FeetToMm(System.Math.Abs(DotXY(sup[i].Origin - sup[i - 1].Origin, axis)));
                if (d >= MinLoopPipeSpacingMm) diffs.Add(d);
            }
            if (diffs.Count > 0) pitchMm = diffs.Min();
        }

        return (sup, ret, axis, centerFt, spanMm, pitchMm);
    }

    private static XYZ ComputePrincipalAxisXY(List<Connector> list)
    {
        var bestLen = 0.0;
        var best = XYZ.BasisX;
        for (var i = 0; i < list.Count; i++)
        {
            for (var j = i + 1; j < list.Count; j++)
            {
                var dx = list[j].Origin.X - list[i].Origin.X;
                var dy = list[j].Origin.Y - list[i].Origin.Y;
                var len = System.Math.Sqrt(dx * dx + dy * dy);
                if (len > bestLen)
                {
                    bestLen = len;
                    best = new XYZ(dx / len, dy / len, 0.0);
                }
            }
        }
        return best;
    }

    private static double DotXY(XYZ v, XYZ axis) => v.X * axis.X + v.Y * axis.Y;

    private static string Mm(double ft) =>
        FloorHeatingRevitPlanBuilder.FeetToMm(ft).ToString("0", System.Globalization.CultureInfo.InvariantCulture);

    private static List<Connector> FindOpenPipeEnds(Document doc, IReadOnlyList<long> createdIds)
    {
        var result = new List<Connector>();
        for (var i = 0; i < createdIds.Count; i++)
        {
            if (doc.GetElement(ElementIdCompat.Create(createdIds[i])) is not Pipe p) continue;
            foreach (Connector c in p.ConnectorManager.Connectors)
            {
                if (c.ConnectorType == ConnectorType.End && !c.IsConnected)
                    result.Add(c);
            }
        }
        return result;
    }

    private static string FindContainingOrNearestRoomId(
        FhPoint pt,
        IReadOnlyList<(string RoomId, IReadOnlyList<FhPoint> Boundary)> rooms)
    {
        string? nearest = null;
        var bestDist = double.PositiveInfinity;
        for (var i = 0; i < rooms.Count; i++)
        {
            var r = rooms[i];
            if (r.Boundary.Count < 3) continue;
            if (PointInPolygon(pt, r.Boundary)) return r.RoomId;

            var cx = r.Boundary.Average(p => p.X);
            var cy = r.Boundary.Average(p => p.Y);
            var d = System.Math.Sqrt((pt.X - cx) * (pt.X - cx) + (pt.Y - cy) * (pt.Y - cy));
            if (d < bestDist)
            {
                bestDist = d;
                nearest = r.RoomId;
            }
        }
        return nearest ?? (rooms.Count > 0 ? rooms[0].RoomId : string.Empty);
    }

    private static bool PointInPolygon(FhPoint pt, IReadOnlyList<FhPoint> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var yi = poly[i].Y;
            var yj = poly[j].Y;
            if ((yi > pt.Y) != (yj > pt.Y))
            {
                var xi = poly[i].X;
                var xj = poly[j].X;
                if (pt.X < (xj - xi) * (pt.Y - yi) / (yj - yi) + xi)
                    inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>Фильтр выбора Revit: допускает оборудование и арматуру трубопроводов с ≥ 2 трубными коннекторами.</summary>
    private sealed class CollectorSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
        {
            if (elem is not FamilyInstance fi) return false;
            var catId = fi.Category?.Id.GetValue() ?? 0;
            if (catId != (long)BuiltInCategory.OST_MechanicalEquipment &&
                catId != (long)BuiltInCategory.OST_PipeAccessory &&
                catId != (long)BuiltInCategory.OST_PlumbingFixtures)
                return false;

            var mgr = fi.MEPModel?.ConnectorManager;
            if (mgr is null) return false;
            var count = 0;
            foreach (Connector c in mgr.Connectors)
            {
                if (c.Domain == Domain.DomainPiping && c.ConnectorType == ConnectorType.End)
                    count++;
            }
            return count >= 2;
        }

        public bool AllowReference(Reference reference, XYZ position) => false;
    }
}
