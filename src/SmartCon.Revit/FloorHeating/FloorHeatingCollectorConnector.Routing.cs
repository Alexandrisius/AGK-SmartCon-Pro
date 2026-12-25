using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Часть <see cref="FloorHeatingCollectorConnector"/>: бесколлизионная 3D-разводка стояков и подводок
/// между реальными портами коллектора и обрезанными прямыми концами контуров на полу.
/// <para>
/// Схема (в локальной СК гребёнки <c>u</c> вдоль стены, <c>v</c> вперёд от стены, <c>z</c> вверх):
/// 1) выбираем центральное окно портов над пучком пола;
/// 2) основной режим — **чистая двухплоскостная схема** (когда <c>vFront - vBack ≥ 18 мм</c>, либо когда порты
///    уже разнесены в шахматном порядке по <c>u</c>): каждая труба остаётся в вертикальной плоскости своего
///    ряда портов (задний в <c>vBack</c>, передний в <c>vFront</c>) без лишних перескоков по <c>v</c> и <c>u</c>
///    (всего 4 сегмента и 3 отвода на ветку вместо 8 сегментов и 7 отводов);
/// 3) интервалы высот рассчитаны по реальным вылетам <c>takeout</c> встроенного ADSK-отвода
///    «Поворот без фиксатора» (<c>Ø16</c>: <c>80 мм</c> на произвольном угле, <c>40 мм</c> на <c>45°</c>, <c>96 мм</c> на <c>90°</c>):
///    минимум <c>120 мм</c> от порта, <c>220 мм</c> вертикали перед полом и <c>160 мм</c> горизонтали до обрезанного торца пола;
/// 4) запасной режим — только для редкого коллектора, у которого ряды лежат в одной плоскости <c>v</c> и перекрываются по <c>u</c>;
/// 5) все внутренние отводы создаются ДО подключения верхнего стояка к коллектору (исключает <c>NetworkValidityError</c>).
/// </para>
/// </summary>
public static partial class FloorHeatingCollectorConnector
{
    private const double MaxFloorSearchMm = 2500.0;
    // Минимальные безопасные длины по фактическим замерам встроенного ADSK-отвода Ø16 в Revit 2025:
    //   takeout = 80 мм (5°..30°, 60°), 40 мм (44°..45°), 96 мм (90°).
    // Чтобы ни один сегмент не вырождался и не переворачивался (opposite direction):
    //   - от порта до первого отвода: ≥ 120 мм (80 + 40 мм запаса);
    //   - вертикаль перед отводом 90° к полу: ≥ 220 мм (80 + 96 + 44 мм запаса);
    //   - горизонталь от переднего ряда до линии обрезки пола: ≥ 160 мм (96 + 64 мм запаса).
    private const double MinTopStraightMm = 120.0;
    private const double MinVerticalBeforeFloorMm = 220.0;
    private const double FloorCutClearanceFromFrontMm = 160.0;
    private const double MinFloorPipeRemainingMm = 100.0;
    private const double MinTwoPlaneSepMm = 18.0;
    private const double OverlapUToleranceMm = 22.0;
    private const double MaxJogAngleDeg = 35.0;
    private const double FallbackStepDzMm = 200.0;
    private const double FallbackMidVertMm = 195.0;

    /// <summary>Метаданные свободного конца трубы пола, подходящей к стене коллектора.</summary>
    private sealed class FloorBranchEnd
    {
        public FloorBranchEnd(
            FhCollectorConnectionTarget target,
            Pipe pipe,
            Connector openConn,
            XYZ farPt,
            XYZ nearPt,
            bool keepStart,
            XYZ inwardDir,
            double uFt,
            double vFt,
            double farVFt)
        {
            Target = target;
            Pipe = pipe;
            OpenConn = openConn;
            FarPt = farPt;
            NearPt = nearPt;
            KeepStart = keepStart;
            InwardDir = inwardDir;
            UFt = uFt;
            VFt = vFt;
            FarVFt = farVFt;
        }

        public FhCollectorConnectionTarget Target { get; }
        public Pipe Pipe { get; }
        public Connector OpenConn { get; set; }
        public XYZ FarPt { get; }
        public XYZ NearPt { get; set; }
        public bool KeepStart { get; }
        public XYZ InwardDir { get; }
        public double UFt { get; set; }
        public double VFt { get; set; }
        public double FarVFt { get; }
    }

    /// <summary>Запланированная ветка от одного порта коллектора до одного обрезанного торца пола.</summary>
    private sealed record PlannedBranch(
        Connector Port,
        FloorBranchEnd FloorEnd,
        ElementId BranchSystemTypeId,
        bool IsFrontPortRow,
        double PortUFt,
        double PortVFt,
        double TargetUFt,
        double TargetVFt,
        double FloorUFt,
        double FloorVFt,
        double FloorZFt);

    /// <summary>Параметры вертикальных интервалов для зоны расхождения стояков и запасного обхода.</summary>
    private sealed record RoutingBandPlan(
        bool UseFallbackPullBack,
        double Drop1Ft,
        double StepDzFt,
        double MidVertFt,
        double JogTopLimitFt,
        double MinVertBeforeFloorFt);

    /// <summary>Подключает свободные концы построенных контуров к реальным 3D-коннекторам выбранного коллектора
    /// через заднеплоскостную расчёску у стены и обрезанную гребёнку труб на полу.
    /// При передаче <paramref name="returnSystemTypeId"/> стояки обратки создаются в системе обратки
    /// и строго сопоставляются с обратными ветвями контуров.</summary>
    public static int ConnectCircuitsToCollector(
        Document doc,
        ITransactionService txService,
        FamilyInstance collector,
        IReadOnlyList<FhCollectorConnectionTarget> targets,
        ElementId pipeTypeId,
        ElementId supplySystemTypeId,
        ElementId levelId,
        double pipeDiameterMm,
        string generationTag,
        ElementId? returnSystemTypeId = null)
    {
        if (targets.Count == 0) return 0;

        var effectiveReturnSystemId = returnSystemTypeId ?? supplySystemTypeId;
        var hasDistinctSystems = effectiveReturnSystemId != supplySystemTypeId;

        var (supplyPorts, returnPorts, axisHost, centerFt, _, _) = ExtractPortPairs(collector);
        var pairCount = System.Math.Min(supplyPorts.Count, returnPorts.Count);
        if (pairCount == 0) return 0;

        var diameterFt = FloorHeatingRevitPlanBuilder.MmToFeet(pipeDiameterMm);
        var forwardFt = new XYZ(-axisHost.Y, axisHost.X, 0.0).Normalize();
        var maxSearchFt = FloorHeatingRevitPlanBuilder.MmToFeet(MaxFloorSearchMm);

        // Определяем сторону нормали forwardFt от стены в комнату:
        // приоритет — среднее направление ОТ открытого торца ВНУТРЬ трубы пола (inwardDir = farPt - nearPt),
        // т.к. расстояние centerFt → nearPt может быть всего 30–50 мм и давать ложный знак.
        var roughEnds = new List<Connector>();
        var sumInwardX = 0.0;
        var sumInwardY = 0.0;
        var inwardSamples = 0;
        for (var i = 0; i < targets.Count; i++)
        {
            var open = FindOpenPipeEnds(doc, targets[i].CreatedElementIds);
            for (var k = 0; k < open.Count; k++)
            {
                var c = open[k];
                if (c.Origin.DistanceTo(centerFt) > maxSearchFt) continue;
                roughEnds.Add(c);
                if (c.Owner is Pipe p && p.Location is LocationCurve lc && lc.Curve is Line ln)
                {
                    var p0 = ln.GetEndPoint(0);
                    var p1 = ln.GetEndPoint(1);
                    var farPt = p0.DistanceTo(c.Origin) >= p1.DistanceTo(c.Origin) ? p0 : p1;
                    var vec = farPt - c.Origin;
                    if (vec.GetLength() > 1e-4)
                    {
                        var dir = vec.Normalize();
                        if (System.Math.Abs(DotXY(dir, forwardFt)) >= 0.3)
                        {
                            sumInwardX += dir.X;
                            sumInwardY += dir.Y;
                            inwardSamples++;
                        }
                    }
                }
            }
        }
        if (roughEnds.Count == 0)
        {
            SmartConLogger.Warn("FloorHeating collector connect: не найдено открытых торцов труб пола рядом с коллектором.");
            return 0;
        }

        if (inwardSamples > 0)
        {
            var inwardDot = sumInwardX * forwardFt.X + sumInwardY * forwardFt.Y;
            if (inwardDot < 0.0)
                forwardFt = new XYZ(-forwardFt.X, -forwardFt.Y, 0.0);
        }
        else
        {
            var avgFloorDelta = new XYZ(
                roughEnds.Average(c => c.Origin.X) - centerFt.X,
                roughEnds.Average(c => c.Origin.Y) - centerFt.Y,
                0.0);
            if (DotXY(avgFloorDelta, forwardFt) < 0.0)
                forwardFt = new XYZ(-forwardFt.X, -forwardFt.Y, 0.0);
        }

        var connected = 0;
        var elbowsOk = 0;
        var elbowsFailed = 0;
        var directOk = 0;
        var connectSkipped = 0;
        var trimmedCount = 0;

        txService.RunInTransaction(doc, "SmartCon: подключение контуров к коллектору", d =>
        {
            // 1. Отбираем подходящие пары открытых труб пола (3-ступенчатый фильтр по углу с нормалью стены).
            var openPairs = CollectFloorPairs(d, targets, centerFt, axisHost, forwardFt, maxSearchFt, minForwardDot: 0.7);
            if (openPairs.Count < targets.Count)
                openPairs = CollectFloorPairs(d, targets, centerFt, axisHost, forwardFt, maxSearchFt, minForwardDot: 0.25);
            if (openPairs.Count == 0)
                openPairs = CollectFloorPairs(d, targets, centerFt, axisHost, forwardFt, maxSearchFt, minForwardDot: -2.0);

            if (openPairs.Count == 0)
            {
                SmartConLogger.Warn(
                    "FloorHeating collector connect: нет пар труб пола, подходящих к стене коллектора (roughEnds=" +
                    roughEnds.Count + ", inwardSamples=" + inwardSamples +
                    ", fwd=(" + forwardFt.X.ToString("0.00", CultureInfo.InvariantCulture) + "," +
                    forwardFt.Y.ToString("0.00", CultureInfo.InvariantCulture) + ")).");
                return;
            }

            // 2. Сортируем пары слева направо и определяем соответствие концов пола рядам подачи и обратки ПОПАРНО:
            //    если пара на полу разделена (Supply + Return), строго сопоставляем по типу системы трубы пола;
            //    если конкретный контур остался односистемным, геометрический fallback применяется только к нему.
            openPairs.Sort((a, b) => a.CenterU.CompareTo(b.CenterU));
            var usableCount = System.Math.Min(openPairs.Count, pairCount);

            // Сначала центрируем окно портов коллектора по всем концам пола, чтобы точно знать isSupBack.
            var allCandidateU = openPairs.Take(usableCount)
                .SelectMany(p => new[] { p.EndA.UFt, p.EndB.UFt })
                .ToList();
            var bundleCenterU = allCandidateU.Average();
            var startIdx = ChooseCenteredPortWindow(supplyPorts, usableCount, centerFt, axisHost, bundleCenterU);

            var selSup = supplyPorts.Skip(startIdx).Take(usableCount).ToList();
            var selRet = returnPorts.Skip(startIdx).Take(usableCount).ToList();
            var avgSupV = selSup.Average(c => DotXY(c.Origin - centerFt, forwardFt));
            var avgRetV = selRet.Average(c => DotXY(c.Origin - centerFt, forwardFt));
            var isSupBack = avgSupV <= avgRetV;
            var backPorts = isSupBack ? selSup : selRet;
            var frontPorts = isSupBack ? selRet : selSup;

            var supEnds = new List<FloorBranchEnd>(usableCount);
            var retEnds = new List<FloorBranchEnd>(usableCount);
            for (var i = 0; i < usableCount; i++)
            {
                var p = openPairs[i];
                if (hasDistinctSystems)
                {
                    var sysA = p.EndA.Pipe.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId();
                    var sysB = p.EndB.Pipe.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId();
                    if (sysA == supplySystemTypeId && sysB == effectiveReturnSystemId)
                    {
                        supEnds.Add(p.EndA);
                        retEnds.Add(p.EndB);
                        continue;
                    }
                    if (sysB == supplySystemTypeId && sysA == effectiveReturnSystemId)
                    {
                        supEnds.Add(p.EndB);
                        retEnds.Add(p.EndA);
                        continue;
                    }
                }

                // Геометрическое распределение для односистемной пары (левый конец -> задний ряд, правый -> передний).
                var leftEnd = p.EndA.UFt <= p.EndB.UFt ? p.EndA : p.EndB;
                var rightEnd = p.EndA.UFt <= p.EndB.UFt ? p.EndB : p.EndA;
                if (isSupBack) { supEnds.Add(leftEnd); retEnds.Add(rightEnd); }
                else { retEnds.Add(leftEnd); supEnds.Add(rightEnd); }
            }

            supEnds.Sort((a, b) => a.UFt.CompareTo(b.UFt));
            retEnds.Sort((a, b) => a.UFt.CompareTo(b.UFt));
            var backEnds = isSupBack ? supEnds : retEnds;
            var frontEnds = isSupBack ? retEnds : supEnds;

            var vBackFt = backPorts.Average(c => DotXY(c.Origin - centerFt, forwardFt));
            var vFrontFt = frontPorts.Average(c => DotXY(c.Origin - centerFt, forwardFt));
            var planeSepFt = vFrontFt - vBackFt;

            // Линию обрезки труб пола считаем от ПЕРЕДНЕЙ плоскости vFront, чтобы даже у самого короткого
            // горизонтального участка (переднего ряда) было ≥ 160 мм под отвод 90° (takeout 96 мм + 64 мм запаса).
            var desiredCutVFt = vFrontFt + FloorHeatingRevitPlanBuilder.MmToFeet(FloorCutClearanceFromFrontMm);
            var minKeepFt = FloorHeatingRevitPlanBuilder.MmToFeet(MinFloorPipeRemainingMm);
            var allEnds = backEnds.Concat(frontEnds).ToList();
            var maxSafeCutVFt = allEnds.Min(e => e.FarVFt - minKeepFt);
            var cutVFt = System.Math.Min(desiredCutVFt, maxSafeCutVFt);

            for (var i = 0; i < allEnds.Count; i++)
            {
                if (TryTrimFloorEndToV(allEnds[i], centerFt, forwardFt, cutVFt, minKeepFt))
                    trimmedCount++;
            }

            if (trimmedCount > 0)
            {
                d.Regenerate();
                for (var i = 0; i < allEnds.Count; i++)
                {
                    var e = allEnds[i];
                    var updated = FindNearestFreeEnd(e.Pipe, e.NearPt);
                    if (updated is not null)
                    {
                        e.OpenConn = updated;
                        e.NearPt = updated.Origin;
                        e.UFt = DotXY(updated.Origin - centerFt, axisHost);
                        e.VFt = DotXY(updated.Origin - centerFt, forwardFt);
                    }
                }
            }

            // Проверяем, нужны ли вообще перескоки по v:
            //   - если плоскости vBack и vFront разнесены ≥ 18 мм (у KAN-therm 24 мм),
            //     каждый ряд спокойно идёт прямо в своей плоскости (чистая 4-сегментная схема, 3 отвода на ветку!);
            //   - если ряды в одной плоскости v, но порты по u в шахматном порядке — тоже 4 сегмента;
            //   - только если |vFront - vBack| < 18 мм И порты перекрываются по u — запасной отвод переднего ряда.
            var backUList = backPorts.Select(c => DotXY(c.Origin - centerFt, axisHost)).ToList();
            var frontUList = frontPorts.Select(c => DotXY(c.Origin - centerFt, axisHost)).ToList();
            var overlapTolFt = FloorHeatingRevitPlanBuilder.MmToFeet(OverlapUToleranceMm);
            var hasUOverlap = frontUList.Any(fu => backUList.Any(bu => System.Math.Abs(fu - bu) < overlapTolFt));
            var twoPlaneOk = planeSepFt >= FloorHeatingRevitPlanBuilder.MmToFeet(MinTwoPlaneSepMm);
            var useFallbackPullBack = !twoPlaneOk && hasUOverlap;

            var sideShiftFt = 0.0;
            if (useFallbackPullBack)
            {
                var pitchFt = FloorHeatingRevitPlanBuilder.MmToFeet(50.0);
                if (backUList.Count >= 2)
                {
                    var diffs = new List<double>();
                    for (var i = 1; i < backUList.Count; i++)
                    {
                        var df = System.Math.Abs(backUList[i] - backUList[i - 1]);
                        if (df > FloorHeatingRevitPlanBuilder.MmToFeet(20.0)) diffs.Add(df);
                    }
                    if (diffs.Count > 0) pitchFt = diffs.Min();
                }
                sideShiftFt = pitchFt * 0.5;
            }

            // 5. Формируем планы всех 2*usableCount веток.
            //    В двухплоскостном режиме TargetU = PortU, TargetV = PortV (никаких лишних изгибов!).
            var branches = new List<PlannedBranch>(usableCount * 2);
            for (var i = 0; i < usableCount; i++)
            {
                if (!selSup[i].IsConnected)
                {
                    var supU = DotXY(selSup[i].Origin - centerFt, axisHost);
                    var supV = DotXY(selSup[i].Origin - centerFt, forwardFt);
                    var isFront = !isSupBack;
                    var targetU = useFallbackPullBack && isFront ? supU + sideShiftFt : supU;
                    var targetV = useFallbackPullBack && isFront ? vBackFt : supV;
                    var supFloorSysId = supEnds[i].Pipe.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId();
                    var effectiveSupBranchSysId = supFloorSysId is not null && supFloorSysId != ElementId.InvalidElementId
                        ? supFloorSysId
                        : supplySystemTypeId;
                    branches.Add(new PlannedBranch(
                        selSup[i], supEnds[i], effectiveSupBranchSysId, isFront,
                        supU, supV, targetU, targetV,
                        supEnds[i].UFt, supEnds[i].VFt, supEnds[i].NearPt.Z));
                }
                if (!selRet[i].IsConnected)
                {
                    var retU = DotXY(selRet[i].Origin - centerFt, axisHost);
                    var retV = DotXY(selRet[i].Origin - centerFt, forwardFt);
                    var isFront = isSupBack;
                    var targetU = useFallbackPullBack && isFront ? retU + sideShiftFt : retU;
                    var targetV = useFallbackPullBack && isFront ? vBackFt : retV;
                    var retFloorSysId = retEnds[i].Pipe.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId();
                    var effectiveRetBranchSysId = retFloorSysId is not null && retFloorSysId != ElementId.InvalidElementId
                        ? retFloorSysId
                        : effectiveReturnSystemId;
                    branches.Add(new PlannedBranch(
                        selRet[i], retEnds[i], effectiveRetBranchSysId, isFront,
                        retU, retV, targetU, targetV,
                        retEnds[i].UFt, retEnds[i].VFt, retEnds[i].NearPt.Z));
                }
            }

            var minPortZFt = branches.Min(b => b.Port.Origin.Z);
            var bandPlan = ComputeRoutingBandPlan(useFallbackPullBack, minPortZFt);
            var jogBand = ComputeCommonJogBand(branches, bandPlan);

            // Лог реальной геометрии гребёнки, режима (2plane/fallback) и линии обрезки.
            var sup0 = selSup[0];
            var ret0 = selRet[0];
            var s0z = sup0.CoordinateSystem.BasisZ;
            var r0z = ret0.CoordinateSystem.BasisZ;
            var fl0 = supEnds[0].NearPt;
            SmartConLogger.Info(
                "FloorHeating collector plan (mm): mode=" + (useFallbackPullBack ? "fallback" : "2plane") +
                " startIdx=" + startIdx + "/" + pairCount + " used=" + usableCount +
                " axis=(" + axisHost.X.ToString("0.00", CultureInfo.InvariantCulture) + "," + axisHost.Y.ToString("0.00", CultureInfo.InvariantCulture) + ")" +
                " fwd=(" + forwardFt.X.ToString("0.00", CultureInfo.InvariantCulture) + "," + forwardFt.Y.ToString("0.00", CultureInfo.InvariantCulture) + ")" +
                " sup0=(" + Mm(sup0.Origin.X) + "," + Mm(sup0.Origin.Y) + "," + Mm(sup0.Origin.Z) + ")" +
                " sup0Dir=(" + s0z.X.ToString("0.00", CultureInfo.InvariantCulture) + "," + s0z.Y.ToString("0.00", CultureInfo.InvariantCulture) + "," + s0z.Z.ToString("0.00", CultureInfo.InvariantCulture) + ")" +
                " ret0=(" + Mm(ret0.Origin.X) + "," + Mm(ret0.Origin.Y) + "," + Mm(ret0.Origin.Z) + ")" +
                " ret0Dir=(" + r0z.X.ToString("0.00", CultureInfo.InvariantCulture) + "," + r0z.Y.ToString("0.00", CultureInfo.InvariantCulture) + "," + r0z.Z.ToString("0.00", CultureInfo.InvariantCulture) + ")" +
                " floor0=(" + Mm(fl0.X) + "," + Mm(fl0.Y) + "," + Mm(fl0.Z) + ")" +
                " vBack=" + Mm(vBackFt) + " vFront=" + Mm(vFrontFt) + " sep=" + Mm(planeSepFt) +
                " vCut=" + Mm(cutVFt) + " backRow=" + (isSupBack ? "sup" : "ret") +
                " jogTop=" + (jogBand.Enabled ? Mm(jogBand.ZTopFt) : "-") +
                " jogBot=" + (jogBand.Enabled ? Mm(jogBand.ZBotFt) : "-") +
                " trimmed=" + trimmedCount);

            // 6. Сначала создаём все прямые сегменты всех веток, делаем ЕДИНЫЙ Regenerate(),
            //    затем ставим ВСЕ внутренние отводы, и только в конце подключаем к коллектору и трубам пола!
            var built = new List<(PlannedBranch Branch, List<XYZ> Waypoints, List<Pipe> Pipes)>(branches.Count);
            for (var i = 0; i < branches.Count; i++)
            {
                var br = branches[i];
                var waypoints = BuildBranchWaypoints(br, centerFt, axisHost, forwardFt, bandPlan, jogBand);
                if (waypoints.Count < 2) continue;

                var segPipes = new List<Pipe>(waypoints.Count - 1);
                for (var s = 0; s < waypoints.Count - 1; s++)
                {
                    var a = waypoints[s];
                    var b = waypoints[s + 1];
                    if (a.DistanceTo(b) < FloorHeatingRevitPlanBuilder.MmToFeet(15.0)) continue;
                    var seg = Pipe.Create(d, br.BranchSystemTypeId, pipeTypeId, levelId, a, b);
                    TrySetDiameter(seg, diameterFt);
                    FloorHeatingElementMarker.Mark(seg, generationTag, br.FloorEnd.Target.CollectorId, br.FloorEnd.Target.CircuitIndex);
                    segPipes.Add(seg);
                }
                if (segPipes.Count > 0)
                    built.Add((br, waypoints, segPipes));
            }

            if (built.Count == 0) return;
            d.Regenerate();

            // Внутренние отводы каждой ветки (ДО привязки к коллектору — исключает NetworkValidityError!).
            var loggedElbowSample = false;
            for (var i = 0; i < built.Count; i++)
            {
                var item = built[i];
                for (var s = 0; s < item.Pipes.Count - 1; s++)
                {
                    var jointPt = item.Waypoints[System.Math.Min(s + 1, item.Waypoints.Count - 1)];
                    if (TryCreateElbowStrict(d, item.Pipes[s], item.Pipes[s + 1], jointPt, generationTag, item.Branch.FloorEnd.Target, out var isDirect, ref loggedElbowSample))
                    {
                        if (isDirect) directOk++; else elbowsOk++;
                    }
                    else
                    {
                        elbowsFailed++;
                    }
                }
            }

            d.Regenerate();

            // Финальная стыковка: верх — к порту коллектора, низ — к обрезанному торцу трубы пола.
            // Используем ссылку на объект target (в нём нет RoomId, но на каждый контур он уникален).
            var connectedCircuits = new HashSet<FhCollectorConnectionTarget>();
            for (var i = 0; i < built.Count; i++)
            {
                var item = built[i];
                var topOk = TryConnectOpposingPort(item.Branch.Port, item.Pipes[0], "port C" + item.Branch.FloorEnd.Target.CircuitIndex);
                if (!topOk) connectSkipped++;

                var lastPipe = item.Pipes[item.Pipes.Count - 1];
                var botOk = TryCreateElbowStrict(d, lastPipe, item.Branch.FloorEnd.Pipe, item.Branch.FloorEnd.NearPt, generationTag, item.Branch.FloorEnd.Target, out var botDirect, ref loggedElbowSample);
                if (botOk)
                {
                    if (botDirect) directOk++; else elbowsOk++;
                }
                else
                {
                    elbowsFailed++;
                }

                if (topOk || botOk)
                    connectedCircuits.Add(item.Branch.FloorEnd.Target);
            }

            connected = connectedCircuits.Count;
        });

        SmartConLogger.Info(
            "FloorHeating collector connected: circuits=" + connected + " / " + targets.Count +
            " (ports=" + pairCount + ", trimmed=" + trimmedCount +
            ", elbowsOk=" + elbowsOk + ", directOk=" + directOk +
            ", elbowsFailed=" + elbowsFailed + ", portSkipped=" + connectSkipped + ")");
        return connected;
    }

    private static List<(FloorBranchEnd EndA, FloorBranchEnd EndB, double CenterU)> CollectFloorPairs(
        Document doc,
        IReadOnlyList<FhCollectorConnectionTarget> targets,
        XYZ centerFt,
        XYZ axisHost,
        XYZ forwardFt,
        double maxSearchFt,
        double minForwardDot)
    {
        var result = new List<(FloorBranchEnd EndA, FloorBranchEnd EndB, double CenterU)>();
        for (var i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            var open = FindOpenPipeEnds(doc, t.CreatedElementIds);
            var candidates = new List<FloorBranchEnd>(4);
            for (var k = 0; k < open.Count; k++)
            {
                var c = open[k];
                if (c.Origin.DistanceTo(centerFt) > maxSearchFt) continue;
                if (c.Owner is not Pipe p || p.Location is not LocationCurve lc || lc.Curve is not Line ln) continue;

                var p0 = ln.GetEndPoint(0);
                var p1 = ln.GetEndPoint(1);
                var keepStart = p0.DistanceTo(c.Origin) >= p1.DistanceTo(c.Origin);
                var farPt = keepStart ? p0 : p1;
                var nearPt = keepStart ? p1 : p0;
                var vec = farPt - nearPt;
                if (vec.GetLength() < 1e-4) continue;
                var inwardDir = vec.Normalize();
                if (DotXY(inwardDir, forwardFt) < minForwardDot) continue;

                candidates.Add(new FloorBranchEnd(
                    t, p, c, farPt, nearPt, keepStart, inwardDir,
                    DotXY(nearPt - centerFt, axisHost),
                    DotXY(nearPt - centerFt, forwardFt),
                    DotXY(farPt - centerFt, forwardFt)));
            }

            if (candidates.Count < 2) continue;
            candidates.Sort((a, b) => a.VFt.CompareTo(b.VFt));
            var endA = candidates[0];
            var endB = candidates[1];
            result.Add((endA, endB, (endA.UFt + endB.UFt) * 0.5));
        }
        return result;
    }

    private static int ChooseCenteredPortWindow(
        List<Connector> supPorts,
        int neededCount,
        XYZ centerFt,
        XYZ axisHost,
        double bundleCenterU)
    {
        if (neededCount >= supPorts.Count) return 0;
        var maxStart = supPorts.Count - neededCount;
        var bestIdx = 0;
        var bestDist = double.PositiveInfinity;
        for (var s = 0; s <= maxStart; s++)
        {
            var winU = (DotXY(supPorts[s].Origin - centerFt, axisHost) +
                        DotXY(supPorts[s + neededCount - 1].Origin - centerFt, axisHost)) * 0.5;
            var d = System.Math.Abs(winU - bundleCenterU);
            if (d < bestDist) { bestDist = d; bestIdx = s; }
        }
        return bestIdx;
    }

    private static bool TryTrimFloorEndToV(
        FloorBranchEnd end,
        XYZ centerFt,
        XYZ forwardFt,
        double targetVFt,
        double minKeepFt)
    {
        // Если конец уже дальше линии обрезки — не удлиняем его, подключаемся к фактическому торцу.
        if (end.VFt >= targetVFt - FloorHeatingRevitPlanBuilder.MmToFeet(5.0))
            return false;

        var dirDotFwd = DotXY(end.InwardDir, forwardFt);
        if (dirDotFwd < 0.2) return false;

        var advanceFt = (targetVFt - end.VFt) / dirDotFwd;
        var newNear = end.NearPt + end.InwardDir * advanceFt;
        if (end.FarPt.DistanceTo(newNear) < minKeepFt) return false;
        if ((end.FarPt - newNear).DotProduct(end.InwardDir) <= 0.0) return false;
        if (end.Pipe.Location is not LocationCurve lc) return false;

        lc.Curve = end.KeepStart
            ? Line.CreateBound(end.FarPt, newNear)
            : Line.CreateBound(newNear, end.FarPt);
        end.NearPt = newNear;
        return true;
    }

    /// <summary>
    /// Рассчитывает границы вертикальной зоны схождения стояков под реальные вылеты ADSK-отвода.
    /// В основном двухплоскостном режиме (<c>useFallbackPullBack == false</c>) верхняя граница
    /// просто отступает на <c>120 мм</c> от самого нижнего порта.
    /// </summary>
    private static RoutingBandPlan ComputeRoutingBandPlan(bool useFallbackPullBack, double minPortZFt)
    {
        var topStraightFt = FloorHeatingRevitPlanBuilder.MmToFeet(MinTopStraightMm);
        var vertFloorFt = FloorHeatingRevitPlanBuilder.MmToFeet(MinVerticalBeforeFloorMm);
        if (!useFallbackPullBack)
            return new RoutingBandPlan(false, 0.0, 0.0, 0.0, minPortZFt - topStraightFt, vertFloorFt);

        var stepDzFt = FloorHeatingRevitPlanBuilder.MmToFeet(FallbackStepDzMm);
        var midVertFt = FloorHeatingRevitPlanBuilder.MmToFeet(FallbackMidVertMm);
        // В запасном режиме оставляем чистую вертикаль midVertFt перед началом зоны jogBand.
        var jogTopLimitFt = minPortZFt - topStraightFt - stepDzFt - midVertFt;
        return new RoutingBandPlan(true, topStraightFt, stepDzFt, midVertFt, jogTopLimitFt, vertFloorFt);
    }

    private static (bool Enabled, double ZTopFt, double ZBotFt) ComputeCommonJogBand(List<PlannedBranch> all, RoutingBandPlan plan)
    {
        if (all.Count == 0) return (false, 0.0, 0.0);
        var maxAbsDuFt = all.Max(b => System.Math.Abs(b.FloorUFt - b.TargetUFt));
        if (maxAbsDuFt <= FloorHeatingRevitPlanBuilder.MmToFeet(3.0))
            return (false, 0.0, 0.0);

        var maxFloorZFt = all.Max(b => b.FloorZFt);
        var zBotFt = maxFloorZFt + plan.MinVertBeforeFloorFt;
        var availDzFt = plan.JogTopLimitFt - zBotFt;
        if (availDzFt < FloorHeatingRevitPlanBuilder.MmToFeet(190.0))
            return (false, 0.0, 0.0);

        // Прицельный угол ≤ 35° (либо по всей доступной высоте): диагональ получается ≥ 300–600 мм,
        // а оба отвода (80 мм + 80 мм) помещаются с огромным запасом прямой трубы.
        var desiredDzFt = System.Math.Max(
            FloorHeatingRevitPlanBuilder.MmToFeet(200.0),
            maxAbsDuFt / System.Math.Tan(MaxJogAngleDeg * System.Math.PI / 180.0));
        var dzFt = System.Math.Min(desiredDzFt, availDzFt);
        return (true, zBotFt + dzFt, zBotFt);
    }

    private static List<XYZ> BuildBranchWaypoints(
        PlannedBranch br,
        XYZ centerFt,
        XYZ axisHost,
        XYZ forwardFt,
        RoutingBandPlan plan,
        (bool Enabled, double ZTopFt, double ZBotFt) jogBand)
    {
        var pts = new List<XYZ>(8) { br.Port.Origin };
        var curUFt = br.PortUFt;
        var curVFt = br.PortVFt;
        var curZFt = br.Port.Origin.Z;
        var floorZFt = br.FloorZFt;
        var minSegFt = FloorHeatingRevitPlanBuilder.MmToFeet(25.0);

        XYZ ToWorld(double uFt, double vFt, double zFt) =>
            new(centerFt.X + axisHost.X * uFt + forwardFt.X * vFt,
                centerFt.Y + axisHost.Y * uFt + forwardFt.Y * vFt,
                zFt);

        void AddIfFar(XYZ pt)
        {
            if (pt.DistanceTo(pts[pts.Count - 1]) >= minSegFt)
                pts.Add(pt);
        }

        // Запасной отвод вбок (только если оба ряда лежат в одной плоскости v и перекрываются по u).
        if (plan.UseFallbackPullBack && br.IsFrontPortRow &&
            System.Math.Abs(br.TargetUFt - curUFt) > FloorHeatingRevitPlanBuilder.MmToFeet(3.0))
        {
            curZFt -= plan.Drop1Ft;
            AddIfFar(ToWorld(curUFt, curVFt, curZFt));

            curUFt = br.TargetUFt;
            curZFt -= plan.StepDzFt;
            AddIfFar(ToWorld(curUFt, curVFt, curZFt));
        }

        // Основной шаг (в двухплоскостном режиме — единственный на всю ветку!):
        // в своей вертикальной плоскости v труба плавно уходит с PortU (или TargetU) на FloorU.
        var duFt = br.FloorUFt - curUFt;
        if (jogBand.Enabled && System.Math.Abs(duFt) > FloorHeatingRevitPlanBuilder.MmToFeet(3.0))
        {
            if (curZFt > jogBand.ZTopFt + minSegFt)
                AddIfFar(ToWorld(curUFt, curVFt, jogBand.ZTopFt));
            curUFt = br.FloorUFt;
            curZFt = jogBand.ZBotFt;
            AddIfFar(ToWorld(curUFt, curVFt, curZFt));
        }

        // Строго вертикальный спуск до отметки пола floorZ (≥ 220 мм при активном jogBand).
        AddIfFar(ToWorld(curUFt, curVFt, floorZFt));

        // Ровная горизонтальная подводка вперёд по +fwd к обрезанной трубе пола (≥ 160 мм).
        var pFloor = br.FloorEnd.NearPt;
        if (System.Math.Abs(duFt) > 1e-4 && jogBand.Enabled)
        {
            AddIfFar(new XYZ(pFloor.X, pFloor.Y, floorZFt));
            return pts;
        }

        AddIfFar(pFloor);
        return pts;
    }

    private static bool TryCreateElbowStrict(
        Document doc,
        Pipe a,
        Pipe b,
        XYZ nearPt,
        string generationTag,
        FhCollectorConnectionTarget target,
        out bool isDirect,
        ref bool loggedElbowSample)
    {
        isDirect = false;
        try
        {
            var ca = FindNearestFreeEnd(a, nearPt);
            var cb = FindNearestFreeEnd(b, nearPt);
            if (ca is null || cb is null || ca.IsConnected || cb.IsConnected) return false;

            var dot = ca.CoordinateSystem.BasisZ.DotProduct(cb.CoordinateSystem.BasisZ);
            if (dot < -0.998)
            {
                // Строго соосное продолжение (угол ≤ ~3.6°): соединяем напрямую без лишнего фитинга.
                ca.ConnectTo(cb);
                isDirect = true;
                return true;
            }

            if (dot > 0.995)
            {
                SmartConLogger.Warn(
                    "Collector elbow skipped (parallel same-dir) C" + target.CircuitIndex +
                    ": dot=" + dot.ToString("0.000", CultureInfo.InvariantCulture));
                return false;
            }

            var elbow = doc.Create.NewElbowFitting(ca, cb);
            if (elbow is not null)
            {
                // Для компактности отводов у коллектора выставляем минимальный коэффициент гиба (k = 2 → R = 32 мм для Ø16)
                // и сразу регенерируем документ, чтобы соседний отвод на том же сегменте строился с уже уменьшенным плечом!
                var coeffParam = elbow.LookupParameter("Коэффициент гиба");
                var zParam = elbow.LookupParameter("Z");
                var coeffBefore = coeffParam is not null && coeffParam.StorageType == StorageType.Double ? coeffParam.AsDouble() : -1.0;
                var zBeforeMm = zParam is not null && zParam.StorageType == StorageType.Double ? FloorHeatingRevitPlanBuilder.FeetToMm(zParam.AsDouble()) : -1.0;
                var reducedCoeff = false;
                if (coeffParam is not null && !coeffParam.IsReadOnly && coeffParam.StorageType == StorageType.Double)
                {
                    if (coeffBefore > 2.05)
                    {
                        coeffParam.Set(2.0);
                        doc.Regenerate();
                        reducedCoeff = true;
                    }
                }
                if (!loggedElbowSample)
                {
                    loggedElbowSample = true;
                    var angDeg = System.Math.Acos(System.Math.Max(-1.0, System.Math.Min(1.0, -dot))) * (180.0 / System.Math.PI);
                    SmartConLogger.Info(
                        "FloorHeating collector elbow sample: angle=" + angDeg.ToString("0.0", CultureInfo.InvariantCulture) +
                        "deg coeffBefore=" + coeffBefore.ToString("0.00", CultureInfo.InvariantCulture) +
                        " zBeforeMm=" + zBeforeMm.ToString("0.0", CultureInfo.InvariantCulture) +
                        " reduced=" + reducedCoeff);
                }
                FloorHeatingElementMarker.Mark(elbow, generationTag, target.CollectorId, target.CircuitIndex);
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("Collector elbow warning (C" + target.CircuitIndex + "): " + ex.Message);
            return false;
        }
    }

    private static bool TryConnectOpposingPort(Connector port, Pipe topPipe, string label)
    {
        var near = FindNearestFreeEnd(topPipe, port.Origin);
        if (near is null || near.IsConnected || port.IsConnected) return false;

        var dot = port.CoordinateSystem.BasisZ.DotProduct(near.CoordinateSystem.BasisZ);
        if (dot > -0.90)
        {
            SmartConLogger.Warn(
                "Collector " + label + " ConnectTo skipped (non-opposing axes, dot=" +
                dot.ToString("0.000", CultureInfo.InvariantCulture) + ")");
            return false;
        }

        try
        {
            port.ConnectTo(near);
            return true;
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("Collector " + label + " ConnectTo error: " + ex.Message);
            return false;
        }
    }

    private static Connector? FindNearestFreeEnd(Pipe pipe, XYZ pt)
    {
        Connector? best = null;
        var bestDist = double.PositiveInfinity;
        foreach (Connector c in pipe.ConnectorManager.Connectors)
        {
            if (c.ConnectorType != ConnectorType.End || c.IsConnected) continue;
            var d = c.Origin.DistanceTo(pt);
            if (d < bestDist) { bestDist = d; best = c; }
        }
        return best;
    }

    private static void TrySetDiameter(Pipe pipe, double diameterFt)
    {
        var p = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
        if (p is not null && !p.IsReadOnly)
            p.Set(diameterFt);
    }
}
