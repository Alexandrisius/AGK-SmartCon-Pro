using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Предварительный валидатор входных DTO перед сериализацией и передачей в нативное ядро <c>agk_fh_core.dll</c> v3.2.
/// Гарантирует отсутствие нечисловых значений (<c>NaN</c> / <c>Infinity</c>), которые жёстко отклоняются
/// верификаторами ядра (<c>INVALID_BOUNDARY</c> / <c>INVALID_FLOOR</c>).
/// </summary>
public static class FloorHeatingInputValidator
{
    /// <summary>Проверяет запрос раскладки одного помещения на отсутствие <c>NaN</c> и <c>Infinity</c>.</summary>
    public static bool TryValidateRoomRequest(FhRoomLayoutRequest request, out string? error)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));

        if (!ValidateContour(request.Boundary, "request.boundary", out error))
            return false;
        if (!ValidateEdgeMetas(request.BoundaryEdges, "request.boundaryEdges", out error))
            return false;
        if (!ValidateHoles(request.Holes, "request.holes", out error))
            return false;
        if (!ValidateEntryPortal(request.Entry, "request.entry", out error))
            return false;
        if (!ValidateLayoutParams(request.Params, "request.params", out error))
            return false;

        error = null;
        return true;
    }

    /// <summary>Проверяет граф этажа на отсутствие <c>NaN</c> и <c>Infinity</c> во всех координатах и параметрах.</summary>
    public static bool TryValidateFloorGraph(FhFloorGraph graph, out string? error)
    {
        if (graph is null)
            throw new ArgumentNullException(nameof(graph));

        if (!ValidatePoint(graph.GridOrigin, "graph.gridOrigin", out error))
            return false;
        if (!ValidateFinite(graph.ElevationShiftMm, "graph.elevationShiftMm", out error))
            return false;
        if (!ValidateFinite(graph.MinWallEdgeClearanceMm, "graph.minWallEdgeClearanceMm", out error))
            return false;
        if (!ValidateFinite(graph.WallPenetrationPitchMm, "graph.wallPenetrationPitchMm", out error))
            return false;
        if (!ValidateNullableFinite(graph.WallPenetrationSleeveDiameterMm, "graph.wallPenetrationSleeveDiameterMm", out error))
            return false;

        if (!ValidateCollector(graph.Collector, "graph.collector", out error))
            return false;

        if (graph.Collectors is not null)
        {
            for (var i = 0; i < graph.Collectors.Count; i++)
            {
                if (graph.Collectors[i] is null)
                {
                    error = $"INVALID_INPUT: Элемент graph.collectors[{i}] равен null.";
                    return false;
                }
                if (!ValidateCollector(graph.Collectors[i], $"graph.collectors[{i}]", out error))
                    return false;
            }
        }

        if (graph.Doors is not null)
        {
            for (var i = 0; i < graph.Doors.Count; i++)
            {
                var d = graph.Doors[i];
                if (d is null)
                {
                    error = $"INVALID_INPUT: Элемент graph.doors[{i}] равен null.";
                    return false;
                }
                var p = $"graph.doors[{i}]";
                if (!ValidatePoint(d.Origin, p + ".origin", out error) ||
                    !ValidatePoint(d.Axis, p + ".axis", out error) ||
                    !ValidateFinite(d.SpanStartMm, p + ".spanStartMm", out error) ||
                    !ValidateFinite(d.SpanEndMm, p + ".spanEndMm", out error) ||
                    !ValidateFinite(d.WallThicknessMm, p + ".wallThicknessMm", out error))
                {
                    return false;
                }
            }
        }

        if (graph.Rooms is not null)
        {
            for (var i = 0; i < graph.Rooms.Count; i++)
            {
                var r = graph.Rooms[i];
                if (r is null)
                {
                    error = $"INVALID_INPUT: Элемент graph.rooms[{i}] равен null.";
                    return false;
                }
                var p = $"graph.rooms[{i}]({r.RoomId})";
                if (!ValidateContour(r.Boundary, p + ".boundary", out error) ||
                    !ValidateEdgeMetas(r.BoundaryEdges, p + ".boundaryEdges", out error) ||
                    !ValidateHoles(r.Holes, p + ".holes", out error) ||
                    !ValidateLayoutParams(r.Params, p + ".params", out error))
                {
                    return false;
                }
            }
        }

        error = null;
        return true;
    }

    /// <summary>Проверяет конечность координат и параметров одного коллектора.</summary>
    private static bool ValidateCollector(FhFloorCollector? c, string path, out string? error)
    {
        if (c is null)
        {
            error = "INVALID_INPUT: Объект " + path + " равен null.";
            return false;
        }

        if (!ValidatePoint(c.CenterPoint, path + ".centerPoint", out error) ||
            !ValidateFinite(c.SpanMm, path + ".spanMm", out error) ||
            !ValidateFinite(c.PortPitchMm, path + ".portPitchMm", out error) ||
            !ValidateFinite(c.OuterLeadDepthMm, path + ".outerLeadDepthMm", out error))
        {
            return false;
        }

        if (c.ForwardDir.HasValue && !ValidatePoint(c.ForwardDir.Value, path + ".forwardDir", out error))
            return false;

        error = null;
        return true;
    }

    /// <summary>Проверяет конечность всех вершин полигонального контура.</summary>
    private static bool ValidateContour(FhContour? contour, string path, out string? error)
    {
        if (contour?.Points is null)
        {
            error = null;
            return true;
        }

        for (var i = 0; i < contour.Points.Count; i++)
        {
            if (!ValidatePoint(contour.Points[i], $"{path}.points[{i}]", out error))
                return false;
        }

        error = null;
        return true;
    }

    /// <summary>Проверяет конечность параметров метаданных рёбер и спецификаций рантовых зон.</summary>
    private static bool ValidateEdgeMetas(IReadOnlyList<FhEdgeMeta>? edges, string path, out string? error)
    {
        if (edges is null)
        {
            error = null;
            return true;
        }

        for (var i = 0; i < edges.Count; i++)
        {
            var e = edges[i];
            if (e is null)
                continue;
            var p = $"{path}[{i}]";
            if (!ValidateNullableFinite(e.OverrideOffsetMm, p + ".overrideOffsetMm", out error))
                return false;
            if (e.PerimeterZone is { } pz)
            {
                if (!ValidateFinite(pz.WidthMm, p + ".perimeterZone.widthMm", out error) ||
                    !ValidateFinite(pz.PitchMm, p + ".perimeterZone.pitchMm", out error) ||
                    !ValidateNullableFinite(pz.OuterOffsetMm, p + ".perimeterZone.outerOffsetMm", out error))
                {
                    return false;
                }
            }
        }

        error = null;
        return true;
    }

    /// <summary>Проверяет конечность контуров и параметров всех внутренних вырезов помещения.</summary>
    private static bool ValidateHoles(IReadOnlyList<FhHole>? holes, string path, out string? error)
    {
        if (holes is null)
        {
            error = null;
            return true;
        }

        for (var i = 0; i < holes.Count; i++)
        {
            var h = holes[i];
            if (h is null)
                continue;
            var p = $"{path}[{i}]";
            if (!ValidateContour(h.Contour, p + ".contour", out error) ||
                !ValidateEdgeMetas(h.Edges, p + ".edges", out error))
            {
                return false;
            }

            if (h.WarmPerimeterBand is { } wb)
            {
                if (!ValidateNullableFinite(wb.ExclusionOffsetMm, p + ".warmPerimeterBand.exclusionOffsetMm", out error) ||
                    !ValidateNullableFinite(wb.CustomBandWidthMm, p + ".warmPerimeterBand.customBandWidthMm", out error))
                {
                    return false;
                }
            }
        }

        error = null;
        return true;
    }

    /// <summary>Проверяет конечность геометрии и параметров входного портала помещения.</summary>
    private static bool ValidateEntryPortal(FhEntryPortal? entry, string path, out string? error)
    {
        if (entry is null)
        {
            error = "INVALID_INPUT: Объект " + path + " равен null.";
            return false;
        }

        if (!ValidatePoint(entry.CenterPoint, path + ".centerPoint", out error) ||
            !ValidateNullableFinite(entry.SpanStartMm, path + ".spanStartMm", out error) ||
            !ValidateNullableFinite(entry.SpanEndMm, path + ".spanEndMm", out error) ||
            !ValidateNullableFinite(entry.PortPitchMm, path + ".portPitchMm", out error) ||
            !ValidateFinite(entry.OuterLeadDepthMm, path + ".outerLeadDepthMm", out error))
        {
            return false;
        }

        if (entry.ExternalTransitLengthsMm is not null)
        {
            for (var i = 0; i < entry.ExternalTransitLengthsMm.Count; i++)
            {
                if (!ValidateFinite(entry.ExternalTransitLengthsMm[i], $"{path}.externalTransitLengthsMm[{i}]", out error))
                    return false;
            }
        }

        error = null;
        return true;
    }

    /// <summary>Проверяет конечность всех инженерных параметров раскладки <see cref="FhLayoutParams"/>.</summary>
    private static bool ValidateLayoutParams(FhLayoutParams? p, string path, out string? error)
    {
        if (p is null)
        {
            error = "INVALID_INPUT: Объект " + path + " равен null.";
            return false;
        }

        if (!ValidateFinite(p.PitchMm, path + ".pitchMm", out error) ||
            !ValidateFinite(p.PipeOuterDiameterMm, path + ".pipeOuterDiameterMm", out error) ||
            !ValidateNullableFinite(p.CustomMinBendRadiusMm, path + ".customMinBendRadiusMm", out error) ||
            !ValidateNullableFinite(p.SnapGridMm, path + ".snapGridMm", out error) ||
            !ValidateNullableFinite(p.DefaultExteriorWallOffsetMm, path + ".defaultExteriorWallOffsetMm", out error) ||
            !ValidateNullableFinite(p.DefaultInteriorWallOffsetMm, path + ".defaultInteriorWallOffsetMm", out error) ||
            !ValidateNullableFinite(p.DefaultHoleOffsetMm, path + ".defaultHoleOffsetMm", out error) ||
            !ValidateNullableFinite(p.MinTransitPitchMm, path + ".minTransitPitchMm", out error) ||
            !ValidateFinite(p.MaxLoopLengthMm, path + ".maxLoopLengthMm", out error) ||
            !ValidateFinite(p.TargetLengthSpreadPct, path + ".targetLengthSpreadPct", out error) ||
            !ValidateNullableFinite(p.MaxAllowedSpreadPct, path + ".maxAllowedSpreadPct", out error) ||
            !ValidateFinite(p.MaxCenterGapMm, path + ".maxCenterGapMm", out error) ||
            !ValidateFinite(p.ExternalTransitLengthMm, path + ".externalTransitLengthMm", out error) ||
            !ValidateFinite(p.MaxZoneAspectRatio, path + ".maxZoneAspectRatio", out error) ||
            !ValidateNullableFinite(p.Elbow45EqLengthMm, path + ".elbow45EqLengthMm", out error) ||
            !ValidateNullableFinite(p.Elbow90EqLengthMm, path + ".elbow90EqLengthMm", out error) ||
            !ValidateNullableFinite(p.UTurn180EqLengthMm, path + ".uTurn180EqLengthMm", out error))
        {
            return false;
        }

        if (p.GridOrigin.HasValue && !ValidatePoint(p.GridOrigin.Value, path + ".gridOrigin", out error))
            return false;

        error = null;
        return true;
    }

    /// <summary>Проверяет конечность координат 2D-точки <see cref="FhPoint"/>.</summary>
    private static bool ValidatePoint(FhPoint pt, string path, out string? error)
    {
        if (!IsFinite(pt.X) || !IsFinite(pt.Y))
        {
            error = "INVALID_INPUT: Некорректная координата (NaN/Infinity) в поле " + path + ".";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>Проверяет конечность обязательного числа с плавающей точкой.</summary>
    private static bool ValidateFinite(double value, string path, out string? error)
    {
        if (!IsFinite(value))
        {
            error = "INVALID_INPUT: Некорректное числовое значение (NaN/Infinity) в поле " + path + ".";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>Проверяет конечность опционального числа с плавающей точкой.</summary>
    private static bool ValidateNullableFinite(double? value, string path, out string? error)
    {
        if (value.HasValue && !IsFinite(value.Value))
        {
            error = "INVALID_INPUT: Некорректное числовое значение (NaN/Infinity) в поле " + path + ".";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>Проверка конечности числа, совместимая с <c>net48</c> и <c>net8.0</c>.</summary>
    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}
