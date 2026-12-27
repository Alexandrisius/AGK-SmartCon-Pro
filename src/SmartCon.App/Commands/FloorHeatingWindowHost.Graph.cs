using System.Globalization;
using System.IO;
using System.Text;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.UI.FloorHeating;

namespace SmartCon.App.Commands;

/// <summary>
/// Часть <see cref="FloorHeatingWindowHost"/>: нормализация привязки коллекторов,
/// сборка графа этажа (<see cref="FhFloorGraph"/>), тепловой карты, SVG-примитивов и дампов сбоев.
/// </summary>
internal sealed partial class FloorHeatingWindowHost
{
    private static readonly object FailureDumpLock = new();

    /// <summary>
    /// Железно доводит стеновой коллектор до точного ортогонального ребра комнаты (устраняет расхождение 0.01–0.1 мм
    /// после JS-привязки или JSON-сериализации, т.к. <c>RiverGate.Resolve</c> требует допуск ≤ 0.001 мм),
    /// зажимает его центр от углов на <c>spanMm / 2</c> и по возможности выводит из дверного проёма.
    /// Если коллектор стоит глубоко внутри комнаты (&gt; 50 мм от всех стен), оставляет координаты без изменений.
    /// </summary>
    private static (FhPoint Center, FhPoint? ForwardDir) NormalizeCollectorPlacement(
        FhCollectorSettings col,
        FhUiRoomSnapshot room,
        IReadOnlyList<FhDoorPortal> doors)
    {
        var pts = room.Boundary;
        if (pts.Count < 3) return (col.CenterPoint, col.ForwardDir);

        var p = col.CenterPoint;
        var span = System.Math.Max(100.0, col.SpanMm);
        var half = span * 0.5;
        var area = 0.0;
        for (var i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            area += a.X * b.Y - b.X * a.Y;
        }
        var ccwSign = area >= 0 ? 1.0 : -1.0;

        var bestDist = double.PositiveInfinity;
        var bestProj = p;
        FhPoint? bestFwd = col.ForwardDir;
        var foundOrth = false;

        for (var i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var len = System.Math.Sqrt(dx * dx + dy * dy);
            if (len < 1.0) continue;

            var isHoriz = System.Math.Abs(dy) <= 1e-4;
            var isVert = System.Math.Abs(dx) <= 1e-4;
            if (!isHoriz && !isVert) continue;

            var tRaw = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / (len * len);
            var tClamped = System.Math.Max(0.0, System.Math.Min(1.0, tRaw));
            var qx = a.X + tClamped * dx;
            var qy = a.Y + tClamped * dy;
            var dist = System.Math.Sqrt((p.X - qx) * (p.X - qx) + (p.Y - qy) * (p.Y - qy));

            if (dist >= bestDist) continue;
            bestDist = dist;
            foundOrth = true;

            // Точная кардинальная нормаль внутрь комнаты и орт вдоль ребра.
            var rx = isHoriz ? (dx >= 0 ? 1.0 : -1.0) : 0.0;
            var ry = isVert ? (dy >= 0 ? 1.0 : -1.0) : 0.0;
            var fx = -ry * ccwSign;
            var fy = rx * ccwSign;
            bestFwd = new FhPoint(fx, fy);

            // Позиция вдоль ребра в мм с зажимом от углов стены и попыткой не залезать в дверь.
            var s = tClamped * len;
            var sLo = len >= span ? half : len * 0.5;
            var sHi = len >= span ? len - half : len * 0.5;
            var sBest = System.Math.Max(sLo, System.Math.Min(sHi, s));

            if (len >= span)
            {
                // Собираем запретные интервалы дверей, лежащих на этом же ребре.
                var blocked = new List<(double Lo, double Hi)>();
                for (var d = 0; d < doors.Count; d++)
                {
                    var door = doors[d];
                    if (door.RoomA != room.RoomId && door.RoomB != room.RoomId) continue;
                    var dMid = new FhPoint(
                        door.Origin.X + door.Axis.X * ((door.SpanStartMm + door.SpanEndMm) * 0.5),
                        door.Origin.Y + door.Axis.Y * ((door.SpanStartMm + door.SpanEndMm) * 0.5));
                    var perpDist = System.Math.Abs((dMid.X - a.X) * fx + (dMid.Y - a.Y) * fy);
                    var align = System.Math.Abs(door.Axis.X * rx + door.Axis.Y * ry);
                    if (align < 0.99 || perpDist > door.WallThicknessMm + 2.0) continue;

                    var sDoor = (dMid.X - a.X) * rx + (dMid.Y - a.Y) * ry;
                    var dHalf = (door.SpanEndMm - door.SpanStartMm) * 0.5;
                    blocked.Add((sDoor - dHalf, sDoor + dHalf));
                }

                if (blocked.Count > 0)
                {
                    // Если текущий центр конфликтует с дверью, выбираем ближайший допустимый интервал шириной ≥ span.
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

            // Формируем координату на точной линии ребра (фиксированная координата без потери точности!).
            var px = isHoriz ? a.X + sBest * rx : a.X;
            var py = isVert ? a.Y + sBest * ry : a.Y;
            bestProj = new FhPoint(px, py);
        }

        // Если коллектор стоит глубоко внутри помещения (> 50 мм от ближайшей стены), не притягиваем его.
        if (!foundOrth || bestDist > 50.0)
            return (col.CenterPoint, col.ForwardDir);

        return (bestProj, bestFwd);
    }

    /// <summary>
    /// Автоматически сохраняет последний неудачный вход ядра в <c>FloorHeatingDumps\last_failure.json</c>
    /// и текстовую сводку причин в <c>last_failure_meta.txt</c>, чтобы разработчику ядра было достаточно
    /// передать одну ссылку без ручного поиска координат. Перезаписывается только при новом сбое.
    /// </summary>
    private static string? TrySaveFailureDump(
        FhFloorGraph graph,
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        IReadOnlyList<FhDiagnostic> diagnostics)
    {
        if (settings.Collectors.Count == 0) return null;
        try
        {
            lock (FailureDumpLock)
            {
                var jsonPath = FloorHeatingJsonSerializer.SaveFloorDump(DumpDirectory, "last_failure", graph);
                var metaPath = Path.Combine(DumpDirectory, "last_failure_meta.txt");
                var sb = new StringBuilder();
                sb.AppendLine("Timestamp: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                sb.AppendLine("GraphJson: " + jsonPath);
                sb.AppendLine("Mode: " + settings.RoutingMode);
                sb.AppendLine("Pipe: OD=" + settings.PipeOuterDiameterMm.ToString("0.#", CultureInfo.InvariantCulture) +
                              " wall=" + settings.PipeWallThicknessMm.ToString("0.##", CultureInfo.InvariantCulture) + " mm");
                sb.AppendLine("MaxLoopLengthMm: " + settings.MaxLoopLengthMm.ToString("0", CultureInfo.InvariantCulture) +
                              " LimitByDp=" + settings.LimitLoopByPressureDrop +
                              " MaxDpKpa=" + settings.MaxLoopPressureDropKpa.ToString("0.#", CultureInfo.InvariantCulture));
                sb.AppendLine("AllowWallPenetrationFallback: " + settings.AllowWallPenetrationFallback);
                sb.AppendLine("Collectors (" + settings.Collectors.Count + "):");
                foreach (var c in settings.Collectors)
                {
                    var fwd = c.ForwardDir is { } f
                        ? "(" + f.X.ToString("0.###", CultureInfo.InvariantCulture) + "," + f.Y.ToString("0.###", CultureInfo.InvariantCulture) + ")"
                        : "null";
                    sb.AppendLine("  - " + c.CollectorId + " room=" + c.RoomId +
                                  " pt=(" + c.CenterPoint.X.ToString("0.##", CultureInfo.InvariantCulture) + "," + c.CenterPoint.Y.ToString("0.##", CultureInfo.InvariantCulture) + ")" +
                                  " fwd=" + fwd + " spanMm=" + c.SpanMm.ToString("0", CultureInfo.InvariantCulture) +
                                  " maxCircuits=" + (c.MaxCircuits?.ToString(CultureInfo.InvariantCulture) ?? "null") +
                                  " t=" + c.SupplyTempC.ToString("0.#", CultureInfo.InvariantCulture) + "/" + c.ReturnTempC.ToString("0.#", CultureInfo.InvariantCulture) + "C");
                }
                var offRooms = roomsSnap
                    .Where(r => settings.Rooms.TryGetValue(r.RoomId, out var rs) && !rs.IsHeated)
                    .Select(r => r.RoomId + " (" + r.Name + ")")
                    .ToList();
                sb.AppendLine("UnheatedRooms (" + offRooms.Count + "): " + string.Join(", ", offRooms));
                sb.AppendLine("Diagnostics (" + diagnostics.Count + "):");
                foreach (var d in diagnostics)
                    sb.AppendLine("  - [" + d.Severity + "] " + d.Code + ": " + d.Message);

                File.WriteAllText(metaPath, sb.ToString(), Encoding.UTF8);
                return jsonPath;
            }
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("FloorHeating failure dump skipped: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Логирует детальную сводку <c>Horizontal.Issues</c> / <c>Vertical.Issues</c> и счётчики аудитора,
    /// когда ядро вернуло <c>ok=True</c>, но <c>IsFullyRigidRevitBuild=False</c>.
    /// </summary>
    private static void LogNonRigidPlanDetails(
        FhRevitFloorPlan plan,
        FhFloorGraph graph,
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap)
    {
        static string FormatReport(string tag, FhRevitAssemblyReport? rep)
        {
            if (rep is null) return tag + "=null";
            var issueSummary = rep.Issues.Count == 0
                ? "none"
                : string.Join(" | ", rep.Issues.Take(5).Select(i => "[" + i.Severity + "] " + i.Code + " C" + i.CircuitIndex + ": " + i.Message));
            return tag + "(rigid=" + rep.IsFullyRigidRevitBuild +
                   ", err=" + (rep.ErrorCount?.ToString(CultureInfo.InvariantCulture) ?? "null") +
                   ", asymDrop=" + rep.AsymmetricDropCount +
                   ", nonStdU=" + rep.NonStandardUTurnCount +
                   ", sNoPipe=" + rep.SBendMissingStraightPipeCount +
                   ", arcArc=" + rep.DirectArcToArcJointCount +
                   ", microAng=" + rep.MicroAngleElbowCount +
                   ", over90=" + rep.Over90ElbowCount +
                   ", rViol=" + rep.RadiusViolationArcCount +
                   ", issues=" + rep.Issues.Count + " [" + issueSummary + "])";
        }

        var dumpPath = TrySaveNonRigidDump(graph, settings, roomsSnap, plan);
        SmartConLogger.Warn(
            "FloorHeating non-rigid RevitFloorPlan (ok=True, rigid=False): " +
            FormatReport("H", plan.Horizontal) + "; " + FormatReport("V", plan.Vertical) +
            (dumpPath is not null ? " [Dump=" + dumpPath + "]" : string.Empty) +
            " [Action: проверьте перечисленные issues и JSON-дамп в FloorHeatingDumps]");
    }

    /// <summary>Сохраняет JSON-дамп графа для случаев <c>ok=True &amp;&amp; rigid=False</c> в <c>FloorHeatingDumps\last_non_rigid.json</c>.</summary>
    private static string? TrySaveNonRigidDump(
        FhFloorGraph graph,
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        FhRevitFloorPlan plan)
    {
        if (settings.Collectors.Count == 0) return null;
        try
        {
            lock (FailureDumpLock)
            {
                var jsonPath = FloorHeatingJsonSerializer.SaveFloorDump(DumpDirectory, "last_non_rigid", graph);
                var metaPath = Path.Combine(DumpDirectory, "last_non_rigid_meta.txt");
                var sb = new StringBuilder();
                sb.AppendLine("Timestamp: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                sb.AppendLine("GraphJson: " + jsonPath);
                sb.AppendLine("Mode: " + settings.RoutingMode + " Rooms=" + roomsSnap.Count + " Circuits=" + plan.Circuits.Count);
                sb.AppendLine("Horizontal Issues (" + plan.Horizontal.Issues.Count + "):");
                foreach (var i in plan.Horizontal.Issues)
                    sb.AppendLine("  - [" + i.Severity + "] " + i.Code + " C" + i.CircuitIndex + ": " + i.Message);
                if (plan.Vertical is not null)
                {
                    sb.AppendLine("Vertical Issues (" + plan.Vertical.Issues.Count + "):");
                    foreach (var i in plan.Vertical.Issues)
                        sb.AppendLine("  - [" + i.Severity + "] " + i.Code + " C" + i.CircuitIndex + ": " + i.Message);
                }
                File.WriteAllText(metaPath, sb.ToString(), Encoding.UTF8);
                return jsonPath;
            }
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("FloorHeating non-rigid dump skipped: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Вычисляет связанный теплотехнический баланс всего этажа с учётом теплоотдачи транзитов,
    /// вычета занятой ими площади и остывания теплоносителя до входа в дальние помещения.
    /// </summary>
    private static (List<FhRoomThermalResult> List, Dictionary<string, FhRoomThermalResult> Map) ComputeThermalMap(
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        FhFloorRoutingOutput output,
        IReadOnlyDictionary<string, double>? pitchOverrides = null)
    {
        var roomAreas = new List<(string RoomId, double AreaM2)>(roomsSnap.Count);
        for (var i = 0; i < roomsSnap.Count; i++)
            roomAreas.Add((roomsSnap[i].RoomId, roomsSnap[i].AreaM2));

        return FloorHeatingTransitThermalEngine.EvaluateFloor(settings, roomAreas, output.Layout, pitchOverrides);
    }

    /// <summary>
    /// Собирает граф этажа <see cref="FhFloorGraph"/> для Rust-ядра маршрутизации,
    /// включая геометрические отверстия и пользовательские зоны без тёплого пола (<see cref="FhHoleKind.UserExclusion"/>).
    /// </summary>
    private static FhFloorGraph BuildFloorGraph(
        FhProjectSettings settings,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        IReadOnlyList<FhDoorPortal> doorsSnap,
        IReadOnlyDictionary<string, int>? forcedCountOverrides = null,
        IReadOnlyDictionary<string, double>? pitchOverrides = null)
    {
        // Собираем все валидные пользовательские зоны без ТП со всего этажа, чтобы они работали свободно
        // при перетаскивании через границы помещений (как на стенде ядра), а зоны за пределами комнаты не передавались лишний раз.
        var allExclusions = new List<FhManualExclusionZone>();
        var seenExIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var roomCfg in settings.Rooms.Values)
        {
            if (roomCfg?.ManualExclusions is not { Count: > 0 }) continue;
            for (var exIdx = 0; exIdx < roomCfg.ManualExclusions.Count; exIdx++)
            {
                var ex = roomCfg.ManualExclusions[exIdx];
                if (ex is null || ex.WidthMm < 150.0 || ex.HeightMm < 150.0) continue;
                if (!string.IsNullOrWhiteSpace(ex.Id) && !seenExIds.Add(ex.Id)) continue;
                allExclusions.Add(ex);
            }
        }

        var collectorsById = new Dictionary<string, FhCollectorSettings>(StringComparer.OrdinalIgnoreCase);
        for (var ci = 0; ci < settings.Collectors.Count; ci++)
        {
            var cItem = settings.Collectors[ci];
            if (!string.IsNullOrWhiteSpace(cItem.CollectorId) && !collectorsById.ContainsKey(cItem.CollectorId))
                collectorsById[cItem.CollectorId] = cItem;
        }
        var defaultCollector = settings.Collectors.FirstOrDefault();

        var floorRooms = new List<FhFloorRoom>(roomsSnap.Count);
        for (var i = 0; i < roomsSnap.Count; i++)
        {
            var snap = roomsSnap[i];
            if (!settings.Rooms.TryGetValue(snap.RoomId, out var rs))
                rs = new FhRoomDesignSettings();

            int? forcedCount = rs.ForcedCircuitCount;
            if (!forcedCount.HasValue && forcedCountOverrides is not null &&
                forcedCountOverrides.TryGetValue(snap.RoomId, out var ovCount))
                forcedCount = ovCount;

            var effectivePitch = pitchOverrides is not null && pitchOverrides.TryGetValue(snap.RoomId, out var ovPitch) && ovPitch >= 50.0
                ? ovPitch
                : rs.PitchMm;

            // Q8: рассчитываем эквивалентные длины отводов и калача по формуле Идельчика с учётом
            // диаметра/толщины стенки, режима гибки и теплоносителя назначенного коллектора.
            FhCollectorSettings? roomCol = null;
            if (!string.IsNullOrWhiteSpace(rs.CollectorId))
                collectorsById.TryGetValue(rs.CollectorId!, out roomCol);
            roomCol ??= defaultCollector;
            var carrier = roomCol?.HeatCarrier ?? FhHeatCarrierType.Water;
            var avgTempC = roomCol is not null ? 0.5 * (roomCol.SupplyTempC + roomCol.ReturnTempC) : 38.5;
            var (eq45Mm, eq90Mm, eq180Mm) = FloorHeatingHydraulicsEngine.ComputeFittingEquivalentLengthsMm(
                settings.PipeOuterDiameterMm,
                settings.PipeWallThicknessMm,
                settings.PipeRoughnessMm,
                settings.BendMode,
                customMinBendRadiusMm: null,
                heatCarrier: carrier,
                avgTempC: avgTempC);

            // Рантовые (краевые) зоны FM-04: передаём только для отапливаемых помещений и когда существует шаг строго меньше основного.
            IReadOnlyList<FhEdgeMeta>? boundaryEdges = null;
            FhPerimeterZoneMode? perimMode = null;
            bool? perimSupplyFirst = null;
            if (rs.IsHeated && effectivePitch > 50.0 && rs.EdgePerimeterZones is { Count: > 0 } && snap.Boundary.Count >= 3)
            {
                var perimByEdge = new Dictionary<int, FhEdgePerimeterZoneSetting>();
                for (var ei = 0; ei < rs.EdgePerimeterZones.Count; ei++)
                {
                    var epz = rs.EdgePerimeterZones[ei];
                    if (epz is null || epz.EdgeIndex < 0 || epz.EdgeIndex >= snap.Boundary.Count) continue;
                    if (epz.WidthMm <= 150.0 || epz.PitchMm < 50.0) continue;
                    perimByEdge[epz.EdgeIndex] = epz;
                }

                if (perimByEdge.Count > 0)
                {
                    var edgeList = new List<FhEdgeMeta>(snap.Boundary.Count);
                    for (var ei = 0; ei < snap.Boundary.Count; ei++)
                    {
                        if (perimByEdge.TryGetValue(ei, out var epz))
                        {
                            var safePitch = System.Math.Max(50.0, System.Math.Min(epz.PitchMm, effectivePitch - 50.0));
                            edgeList.Add(new FhEdgeMeta(
                                SourceEdgeId: ei,
                                IsExteriorWall: true,
                                ThermalZoneTag: "perimeter",
                                PerimeterZone: new FhEdgePerimeterZoneSpec(
                                    WidthMm: epz.WidthMm,
                                    PitchMm: safePitch,
                                    Mode: epz.Mode,
                                    OuterOffsetMm: epz.OuterOffsetMm)));
                        }
                        else
                        {
                            edgeList.Add(new FhEdgeMeta(SourceEdgeId: ei));
                        }
                    }
                    boundaryEdges = edgeList;
                    perimMode = rs.PerimeterZoneMode;
                    perimSupplyFirst = rs.PerimeterSupplyFirst;
                }
            }

            var p = new FhLayoutParams
            {
                PitchMm = effectivePitch,
                PipeOuterDiameterMm = settings.PipeOuterDiameterMm,
                BendMode = settings.BendMode,
                MaxLoopLengthMm = settings.MaxLoopLengthMm,
                ForcedCircuitCount = forcedCount,
                // Балансировка не должна блокировать построение физически валидной модели Revit:
                // ядро продолжает минимизировать разброс (TargetLengthSpreadPct = 2 %),
                // а при разбросе > 5 % мы показываем неблокирующее предупреждение пользователю.
                MaxAllowedSpreadPct = null,
                AllowInternalParallelism = false,
                SBendProfile = settings.SBendProfile,
                Elbow45EqLengthMm = eq45Mm,
                Elbow90EqLengthMm = eq90Mm,
                UTurn180EqLengthMm = eq180Mm,
                BalanceMode = FhCircuitBalanceMode.PressureDropProxy,
                PerimeterZoneMode = perimMode,
                PerimeterSupplyFirst = perimSupplyFirst
            };

            var holes = snap.Holes
                .Select((h, idx) => new FhHole("H_" + idx, new FhContour(h), FhHoleKind.StructuralColumn))
                .ToList();
            if (allExclusions.Count > 0 && snap.Boundary.Count >= 3)
            {
                var rMinX = snap.Boundary[0].X;
                var rMaxX = rMinX;
                var rMinY = snap.Boundary[0].Y;
                var rMaxY = rMinY;
                for (var bp = 1; bp < snap.Boundary.Count; bp++)
                {
                    var ptB = snap.Boundary[bp];
                    if (ptB.X < rMinX) rMinX = ptB.X;
                    if (ptB.X > rMaxX) rMaxX = ptB.X;
                    if (ptB.Y < rMinY) rMinY = ptB.Y;
                    if (ptB.Y > rMaxY) rMaxY = ptB.Y;
                }

                for (var exIdx = 0; exIdx < allExclusions.Count; exIdx++)
                {
                    var ex = allExclusions[exIdx];
                    // Передаём зону в комнату только если она заходит в её габарит глубже 50 мм (исключает случайные касания сквозь стену).
                    if (ex.XMm + ex.WidthMm <= rMinX + 50.0 || ex.XMm >= rMaxX - 50.0 ||
                        ex.YMm + ex.HeightMm <= rMinY + 50.0 || ex.YMm >= rMaxY - 50.0)
                        continue;
                    var holeId = string.IsNullOrWhiteSpace(ex.Id) ? "EX_" + exIdx : "EX_" + ex.Id;
                    holes.Add(new FhHole(holeId, ex.ToContour(), FhHoleKind.UserExclusion));
                }
            }

            floorRooms.Add(new FhFloorRoom(snap.RoomId, new FhContour(snap.Boundary), holes, p, rs.IsHeated, boundaryEdges)
            {
                HeatByTransitsInSingleLayer = rs.HeatByTransitsInSingleLayer,
                CollectorId = string.IsNullOrWhiteSpace(rs.CollectorId) ? null : rs.CollectorId,
                ContinueFromParentCircuit = rs.ContinueFromParentCircuit,
                ContinueFromRoomId = string.IsNullOrWhiteSpace(rs.ContinueFromRoomId) ? null : rs.ContinueFromRoomId
            });
        }

        var collectors = settings.Collectors.Select(c =>
        {
            // Ширину створа всегда считаем строго по числу контуров (инженер оперирует кол-вом выходов,
            // а не физической шириной шкафа — иначе старые/усечённые значения вроде 700 мм блокируют расчёт).
            var cap = c.MaxCircuits ?? 12;
            var pitch = System.Math.Max(50.0, c.PortPitchMm);
            var effectiveSpan = System.Math.Ceiling(((2 * System.Math.Max(2, cap) - 1) * pitch + settings.PipeOuterDiameterMm + 150.0) / 50.0) * 50.0;
            var colForCore = c with { SpanMm = effectiveSpan };

            var roomSnap = roomsSnap.FirstOrDefault(r => string.Equals(r.RoomId, c.RoomId, StringComparison.Ordinal));
            var (pt, fwd) = roomSnap is not null
                ? NormalizeCollectorPlacement(colForCore, roomSnap, doorsSnap)
                : (c.CenterPoint, c.ForwardDir);
            return new FhFloorCollector(c.RoomId, pt, effectiveSpan, c.PortPitchMm, 0.0, fwd)
            {
                CollectorId = c.CollectorId,
                MaxCircuits = c.MaxCircuits
            };
        }).ToList();

        var fallbackPt = roomsSnap[0].Boundary.Count > 0 ? roomsSnap[0].Boundary[0] : new FhPoint(0, 0);
        var primary = collectors.Count > 0
            ? collectors[0]
            : new FhFloorCollector(roomsSnap[0].RoomId, fallbackPt, 1400.0, 50.0);

        return new FhFloorGraph(
            primary,
            floorRooms,
            doorsSnap,
            settings.RoutingMode,
            new FhPoint(0, 0),
            settings.ElevationShiftMm)
        {
            Collectors = collectors.Count > 0 ? collectors : null,
            SBendProfile = settings.SBendProfile,
            // Глобальное авто-объединение выключено (ускоряет первичную генерацию): объединяются только помещения с явной галочкой ContinueFromParentCircuit.
            AllowAdjacentRoomContinuation = false,
            AllowWallPenetrationFallback = settings.AllowWallPenetrationFallback,
            MinWallEdgeClearanceMm = settings.MinWallEdgeClearanceMm,
            WallPenetrationPitchMm = settings.WallPenetrationPitchMm
        };
    }

    /// <summary>Преобразует рассчитанную раскладку этажа в плоские SVG-примитивы для отображения в WebView2.</summary>
    private static List<FhUiCircuitDrawData> BuildSvgDrawData(FhFloorLayoutResult layout)
    {
        var list = new List<FhUiCircuitDrawData>();
        for (var i = 0; i < layout.Transits.Count; i++)
        {
            var tr = layout.Transits[i];
            var segs = new List<FhUiSvgSegment>();
            for (var p = 0; p < tr.Passages.Count; p++)
            {
                AppendPrimitives(segs, tr.Passages[p].Supply, forceRole: "TransitSupply");
                AppendPrimitives(segs, tr.Passages[p].Return, forceRole: "TransitReturn");
            }
            if (segs.Count > 0)
                list.Add(new FhUiCircuitDrawData(tr.CollectorId, tr.RoomId, tr.CircuitIndex, tr.LengthMm / 1000.0, true, segs));
        }

        for (var r = 0; r < layout.Rooms.Count; r++)
        {
            var rm = layout.Rooms[r];
            for (var c = 0; c < rm.Circuits.Count; c++)
            {
                var cir = rm.Circuits[c];
                var segs = new List<FhUiSvgSegment>();
                AppendPrimitives(segs, cir.Primitives);
                if (segs.Count > 0)
                    list.Add(new FhUiCircuitDrawData(rm.CollectorId ?? "C1", rm.RoomId, cir.CircuitIndex, cir.TotalLengthMm / 1000.0, false, segs));
            }
        }
        return list;
    }

    /// <summary>Добавляет отрезки и дуги из списка <paramref name="prims"/> в буфер SVG-сегментов.</summary>
    private static void AppendPrimitives(List<FhUiSvgSegment> target, IReadOnlyList<FhPathPrimitive> prims, string? forceRole = null)
    {
        for (var i = 0; i < prims.Count; i++)
        {
            var pr = prims[i];
            if (pr is FhLineSegment ln)
            {
                target.Add(new FhUiSvgSegment("line", ln.StartPoint.X, ln.StartPoint.Y, ln.EndPoint.X, ln.EndPoint.Y, Role: forceRole ?? ln.Role.ToString()));
            }
            else if (pr is FhCircularArc arc)
            {
                var p1 = arc.PointAtAngle(arc.StartAngleRad);
                var p2 = arc.PointAtAngle(arc.EndAngleRad);
                target.Add(new FhUiSvgSegment("arc", p1.X, p1.Y, p2.X, p2.Y, arc.Center.X, arc.Center.Y, arc.RadiusMm, arc.StartAngleRad, arc.SweepAngleRad, forceRole ?? arc.Role.ToString()));
            }
        }
    }
}
