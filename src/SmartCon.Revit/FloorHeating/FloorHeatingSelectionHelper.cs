using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Интерактивный выбор помещений (<see cref="Room"/>) или пространств (<see cref="Space"/>)
/// рамкой или одиночными кликами в Revit.
/// Гарантирует строго однородный набор — либо только <c>Room</c>, либо только <c>Space</c>.
/// </summary>
public static class FloorHeatingSelectionHelper
{
    /// <summary>
    /// Возвращает уже выделенные элементы (если в них есть замкнутые Room/Space),
    /// либо запрашивает интерактивный выбор рамкой/кликом через <see cref="Selection.PickObjects(ObjectType, ISelectionFilter, string)"/>.
    /// </summary>
    public static (List<SpatialElement> Elements, FhSpatialKind Kind, bool Cancelled) PickOrUseSelected(
        UIDocument uiDoc,
        bool forceRepick = false,
        bool allowInteractivePick = true)
    {
        var doc = uiDoc.Document;
        if (!forceRepick)
        {
            var preSelected = ExtractFromIds(doc, uiDoc.Selection.GetElementIds());
            if (preSelected.Elements.Count > 0)
                return (preSelected.Elements, preSelected.Kind, false);
        }

        if (!allowInteractivePick)
            return (new List<SpatialElement>(), FhSpatialKind.Room, false);

        try
        {
            var filter = new SpatialSelectionFilter();
            var refs = uiDoc.Selection.PickObjects(
                ObjectType.Element,
                filter,
                "Выделите помещения (Room) или пространства (Space) рамкой или кликами, затем нажмите «Готово» (Esc — отмена)");

            var ids = new List<ElementId>(refs.Count);
            for (var i = 0; i < refs.Count; i++)
                ids.Add(refs[i].ElementId);

            var picked = ExtractFromIds(doc, ids);
            return (picked.Elements, picked.Kind, false);
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            return (new List<SpatialElement>(), FhSpatialKind.Room, true);
        }
    }

    /// <summary>
    /// Восстанавливает список замкнутых помещений/пространств по сохранённым <c>ElementId</c>.
    /// </summary>
    public static List<SpatialElement> RestoreByIds(Document doc, IReadOnlyList<long> ids, FhSpatialKind kind)
    {
        var result = new List<SpatialElement>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var elem = doc.GetElement(SmartCon.Core.Compatibility.ElementIdCompat.Create(ids[i]));
            if (kind == FhSpatialKind.Room && elem is Room r && r.Area > 1e-4)
                result.Add(r);
            else if (kind == FhSpatialKind.Space && elem is Space s && s.Area > 1e-4)
                result.Add(s);
        }
        return result;
    }

    private static (List<SpatialElement> Elements, FhSpatialKind Kind) ExtractFromIds(
        Document doc,
        ICollection<ElementId> ids)
    {
        var rooms = new List<SpatialElement>();
        var spaces = new List<SpatialElement>();
        FhSpatialKind? firstKind = null;

        foreach (var id in ids)
        {
            var elem = doc.GetElement(id);
            if (elem is Room r && r.Area > 1e-4)
            {
                firstKind ??= FhSpatialKind.Room;
                rooms.Add(r);
            }
            else if (elem is Space s && s.Area > 1e-4)
            {
                firstKind ??= FhSpatialKind.Space;
                spaces.Add(s);
            }
        }

        // Строго один тип элементов (приоритет у типа первого выделенного элемента).
        if (firstKind == FhSpatialKind.Space && spaces.Count > 0)
            return (spaces, FhSpatialKind.Space);
        if (rooms.Count > 0)
            return (rooms, FhSpatialKind.Room);
        if (spaces.Count > 0)
            return (spaces, FhSpatialKind.Space);
        return (new List<SpatialElement>(), FhSpatialKind.Room);
    }

    /// <summary>
    /// Фильтр выбора Revit: допускает только размещённые замкнутые Room и Space.
    /// </summary>
    private sealed class SpatialSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) =>
            (elem is Room r && r.Area > 1e-4) ||
            (elem is Space s && s.Area > 1e-4);

        public bool AllowReference(Reference reference, XYZ position) => false;
    }
}
