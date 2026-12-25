using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Structure;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Данные расчётного паспорта одного контура для записи в мини-семейство <c>AGK_Тёплый пол</c>
/// (задаёт расход жидкости для суммирования на коллекторе и заполняет поля спецификации контуров).
/// </summary>
public sealed record FhLoopMarkerData(
    string CollectorId,
    string RoomId,
    int CircuitIndex,
    IReadOnlyList<long> CreatedElementIds,
    double PipeOuterDiameterMm,
    double PitchMm,
    double TotalLengthM,
    double FlowRateLpm,
    double PressureDropKpa,
    double MaxFloorTempC,
    double AvgFloorTempC,
    long? SupplyPipeId = null,
    long? ReturnPipeId = null);

/// <summary>
/// Вставляет в центр (на самую длинную горизонтальную прямую верхней петли) каждого контура
/// мини-семейство <c>AGK_Тёплый пол</c> (<c>OST_MechanicalEquipment</c>), подключает оба коннектора
/// и записывает расчётные параметры расхода, потерь давления, температур пола, длины и шага.
/// </summary>
public static class FloorHeatingLoopMarkerPlacer
{
    private const double MinHostPipeLengthMm = 180.0;
    private const double MinRemainingHalfPipeMm = 35.0;

    /// <summary>Размещает маркеры расхода во всех построенных контурах в одной транзакции.</summary>
    public static int PlaceAll(
        Document doc,
        ITransactionService txService,
        IFloorHeatingFamilyProvider familyProvider,
        IReadOnlyList<FhLoopMarkerData> circuits,
        string generationTag)
    {
        if (doc is null || txService is null || familyProvider is null || circuits.Count == 0)
            return 0;

        var symbolId = FindMarkerSymbolId(doc);
        if (symbolId is null)
        {
            SmartConLogger.Warn(
                "Семейство маркера контура '" + FloorHeatingEmbeddedFamilies.MarkerFamilyName +
                "' не найдено [Action: проверьте EmbeddedResource agk_floor_heating_marker.rfa]");
            return 0;
        }

        var placed = 0;
        txService.RunInTransaction(doc, "SmartCon: маркеры расхода ТП", d =>
        {
            if (d.GetElement(symbolId) is not FamilySymbol symbol) return;
            if (!symbol.IsActive)
            {
                symbol.Activate();
                d.Regenerate();
            }

            for (var i = 0; i < circuits.Count; i++)
            {
                var data = circuits[i];
                if (TryPlaceInCircuit(d, symbol, data, generationTag))
                    placed++;
            }
        });

        SmartConLogger.Info("FloorHeating markers placed: " + placed + " / " + circuits.Count);
        return placed;
    }

    /// <summary>Проверяет, загружено ли семейство маркера <c>AGK_Тёплый пол</c> в документ Revit.</summary>
    public static bool IsMarkerFamilyLoaded(Document doc) =>
        doc is not null && FindMarkerSymbolId(doc) is not null;

    /// <summary>
    /// Ищет типоразмер маркера <c>AGK_Тёплый пол</c> в категории оборудования (<c>OST_MechanicalEquipment</c>),
    /// т.к. <c>FindFittingSymbolId</c> ищет только в <c>OST_PipeFitting</c>.
    /// </summary>
    private static ElementId? FindMarkerSymbolId(Document doc)
    {
        using var col = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .OfCategory(BuiltInCategory.OST_MechanicalEquipment);
        foreach (var elem in col)
        {
            if (elem is FamilySymbol fs &&
                string.Equals(fs.FamilyName, FloorHeatingEmbeddedFamilies.MarkerFamilyName, StringComparison.OrdinalIgnoreCase))
            {
                return fs.Id;
            }
        }
        return null;
    }

    private static bool TryPlaceInCircuit(Document doc, FamilySymbol symbol, FhLoopMarkerData data, string generationTag)
    {
        Pipe? pipeA;
        Pipe? pipeB;
        XYZ midPt;
        XYZ dir;
        Level? level;
        var hasPreSplitSystems = false;

        if (data.SupplyPipeId.HasValue && data.ReturnPipeId.HasValue &&
            doc.GetElement(ElementIdCompat.Create(data.SupplyPipeId.Value)) is Pipe preSup &&
            doc.GetElement(ElementIdCompat.Create(data.ReturnPipeId.Value)) is Pipe preRet &&
            TryResolvePreSplitPair(preSup, preRet, out midPt, out dir))
        {
            pipeA = preSup;
            pipeB = preRet;
            hasPreSplitSystems = true;
            var levelId = pipeA.ReferenceLevel?.Id ?? pipeA.LevelId;
            level = levelId != ElementId.InvalidElementId ? doc.GetElement(levelId) as Level : null;
        }
        else
        {
            var hostPipe = FindBestHorizontalPipe(doc, data.CreatedElementIds);
            if (hostPipe is null || hostPipe.Location is not LocationCurve lc || lc.Curve is not Line line)
                return false;

            var p0 = line.GetEndPoint(0);
            var p1 = line.GetEndPoint(1);
            dir = (p1 - p0).Normalize();
            midPt = (p0 + p1) * 0.5;
            var levelId = hostPipe.ReferenceLevel?.Id ?? hostPipe.LevelId;
            level = levelId != ElementId.InvalidElementId ? doc.GetElement(levelId) as Level : null;

            // 1. Разрезаем выбранную трубу ровно посередине — PlumbingUtils.BreakCurve сохраняет все соединения по краям!
            ElementId secondPipeId;
            try
            {
                secondPipeId = PlumbingUtils.BreakCurve(doc, hostPipe.Id, midPt);
            }
            catch (Exception ex)
            {
                SmartConLogger.Debug("Marker BreakCurve failed for C" + data.CircuitIndex + ": " + ex.Message);
                return false;
            }

            doc.Regenerate();
            pipeA = hostPipe;
            if (doc.GetElement(secondPipeId) is not Pipe splitB) return false;
            pipeB = splitB;
            FloorHeatingElementMarker.Mark(pipeB, generationTag, data.CollectorId, data.CircuitIndex);
        }

        // Запоминаем неизменяемые внешние (дальние от разреза) концы обеих половин трубы,
        // чтобы гарантированно не перепутать стороны маркера и не изменить направление LocationCurve.
        if (!TryGetPipeEndpoints(pipeA, midPt, out var aFar, out var aNear, out var aKeep0) ||
            !TryGetPipeEndpoints(pipeB, midPt, out var bFar, out var bNear, out var bKeep0))
        {
            return false;
        }

        // 2. Размещаем семейство AGK_Тёплый пол и сразу задаём диаметр + все расчётные параметры.
        var inst = level is not null
            ? doc.Create.NewFamilyInstance(midPt, symbol, level, StructuralType.NonStructural)
            : doc.Create.NewFamilyInstance(midPt, symbol, StructuralType.NonStructural);
        FloorHeatingElementMarker.Mark(inst, generationTag, data.CollectorId, data.CircuitIndex);
        WriteMarkerParameters(inst, data);
        doc.Regenerate();

        // Гарантируем удаление неподключённого экземпляра маркера при любом раннем отказе.
        var placedOk = false;
        try
        {
            // 3. Определяем реальные 2 трубных коннектора семейства, поворачиваем строго вокруг оси Z в плоскости XY.
            // При предразделённом контуре (Подача → Обратка) ориентируем строго: SupplyHydronic → pipeA, ReturnHydronic → pipeB.
            var conns = GetPipingConnectors(inst);
            if (conns.Count < 2)
            {
                SmartConLogger.Debug("Маркер AGK_Тёплый пол имеет < 2 трубных коннекторов.");
                return false;
            }

            var (cSup, cRet) = OrderConnectorsSupplyFirst(conns[0], conns[1]);
            var cAxisXY = new XYZ(cRet.Origin.X - cSup.Origin.X, cRet.Origin.Y - cSup.Origin.Y, 0.0);
            var desiredAxis = hasPreSplitSystems ? (bFar - aFar) : dir;
            var dirXY = new XYZ(desiredAxis.X, desiredAxis.Y, 0.0);
            if (dirXY.GetLength() < 1e-6) return false;
            dirXY = dirXY.Normalize();

            // Если коннекторы разнесены в XY — выравниваем ось (Supply -> Return) вдоль направления от подачи к обратке.
            var curDirXY = cAxisXY.GetLength() > 1e-5
                ? cAxisXY.Normalize()
                : new XYZ(cRet.CoordinateSystem.BasisZ.X, cRet.CoordinateSystem.BasisZ.Y, 0.0);
            if (curDirXY.GetLength() > 1e-5)
            {
                curDirXY = curDirXY.Normalize();
                var crossZ = curDirXY.X * dirXY.Y - curDirXY.Y * dirXY.X;
                var dotXY = System.Math.Max(-1.0, System.Math.Min(1.0, curDirXY.X * dirXY.X + curDirXY.Y * dirXY.Y));
                var signedAngle = System.Math.Atan2(crossZ, dotXY);
                if (System.Math.Abs(signedAngle) > 1e-4)
                {
                    var instOrigin = inst.GetTransform().Origin;
                    var axisLine = Line.CreateBound(instOrigin, instOrigin + XYZ.BasisZ);
                    ElementTransformUtils.RotateElement(doc, inst.Id, axisLine, signedAngle);
                    doc.Regenerate();
                }
            }

            // Перечитываем коннекторы после поворота и смещаем маркер точно в центр разреза midPt.
            conns = GetPipingConnectors(inst);
            if (conns.Count < 2) return false;
            (cSup, cRet) = OrderConnectorsSupplyFirst(conns[0], conns[1]);
            var connMid = (cSup.Origin + cRet.Origin) * 0.5;
            var shift = midPt - connMid;
            if (shift.GetLength() > 1e-5)
            {
                ElementTransformUtils.MoveElement(doc, inst.Id, shift);
                doc.Regenerate();
            }

            // 4. Назначаем коннекторы маркера на стороны pipeA и pipeB:
            //    при двух системах — строго по PipeSystemType (SupplyHydronic ↔ pipeA, ReturnHydronic ↔ pipeB);
            //    при одной системе — по направлению к дальнему концу каждой половины трубы.
            conns = GetPipingConnectors(inst);
            if (conns.Count < 2) return false;
            (cSup, cRet) = OrderConnectorsSupplyFirst(conns[0], conns[1]);
            var toFarA = (aFar - aNear).Normalize();
            var toFarB = (bFar - bNear).Normalize();
            var (cForA, cForB) = hasPreSplitSystems
                ? (cSup, cRet)
                : AssignMarkerConnectors(cSup, cRet, midPt, toFarA, toFarB);

            var gapMm = FloorHeatingRevitPlanBuilder.FeetToMm(cSup.Origin.DistanceTo(cRet.Origin));
            var zOffsetMm = FloorHeatingRevitPlanBuilder.FeetToMm(
                System.Math.Max(System.Math.Abs(cForA.Origin.Z - midPt.Z), System.Math.Abs(cForB.Origin.Z - midPt.Z)));
            var minKeepFt = FloorHeatingRevitPlanBuilder.MmToFeet(MinRemainingHalfPipeMm);

            // Проецируем точки обрезки строго на оси половин трубы, чтобы не вносить паразитный наклон в LocationCurve.
            var targetEndA = ProjectOntoPipeAxis(cForA.Origin, aFar, toFarA);
            var targetEndB = ProjectOntoPipeAxis(cForB.Origin, bFar, toFarB);
            var newLenA = aFar.DistanceTo(targetEndA);
            var newLenB = bFar.DistanceTo(targetEndB);
            var keepsDirA = (targetEndA - aFar).DotProduct(-toFarA) > 0.0;
            var keepsDirB = (targetEndB - bFar).DotProduct(-toFarB) > 0.0;

            if (!keepsDirA || !keepsDirB || newLenA < minKeepFt || newLenB < minKeepFt || zOffsetMm > 5.0)
            {
                SmartConLogger.Warn(
                    "FloorHeating marker skipped (geometry) C" + data.CircuitIndex +
                    ": gapMm=" + gapMm.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) +
                    ", zOffMm=" + zOffsetMm.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) +
                    ", lenAMm=" + FloorHeatingRevitPlanBuilder.FeetToMm(newLenA).ToString("0") +
                    ", lenBMm=" + FloorHeatingRevitPlanBuilder.FeetToMm(newLenB).ToString("0") +
                    ", keepsDir=" + keepsDirA + "/" + keepsDirB +
                    " [Action: проверьте длину центрального сегмента контура и геометрию AGK_Тёплый пол.rfa]");
                return false;
            }

            // Укорачиваем внутренние концы с сохранением исходного порядка (p0, p1) каждой трубы.
            TrimPipeEndPreservingOrientation(pipeA, aFar, targetEndA, aKeep0);
            TrimPipeEndPreservingOrientation(pipeB, bFar, targetEndB, bKeep0);
            doc.Regenerate();

            // Перечитываем коннекторы и проверяем встречность осей ДО ConnectTo (защита от переворота трубы!).
            conns = GetPipingConnectors(inst);
            if (conns.Count < 2) return false;
            (cSup, cRet) = OrderConnectorsSupplyFirst(conns[0], conns[1]);
            (cForA, cForB) = hasPreSplitSystems
                ? (cSup, cRet)
                : AssignMarkerConnectors(cSup, cRet, midPt, toFarA, toFarB);
            var pipeAConn = FindNearestEndConnector(pipeA, targetEndA);
            var pipeBConn = FindNearestEndConnector(pipeB, targetEndB);
            if (pipeAConn is null || pipeBConn is null) return false;

            var dotA = pipeAConn.CoordinateSystem.BasisZ.DotProduct(cForA.CoordinateSystem.BasisZ);
            var dotB = pipeBConn.CoordinateSystem.BasisZ.DotProduct(cForB.CoordinateSystem.BasisZ);
            if (data.CircuitIndex == 0 || dotA > -0.95 || dotB > -0.95)
            {
                SmartConLogger.Info(
                    "FloorHeating marker geometry C" + data.CircuitIndex +
                    ": gapMm=" + gapMm.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) +
                    ", zOffMm=" + zOffsetMm.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) +
                    ", dotA=" + dotA.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) +
                    ", dotB=" + dotB.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) +
                    ", pipeALenMm=" + FloorHeatingRevitPlanBuilder.FeetToMm(newLenA).ToString("0") +
                    ", pipeBLenMm=" + FloorHeatingRevitPlanBuilder.FeetToMm(newLenB).ToString("0") +
                    ", cA=(" + cForA.CoordinateSystem.BasisZ.X.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "," +
                    cForA.CoordinateSystem.BasisZ.Y.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "," +
                    cForA.CoordinateSystem.BasisZ.Z.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ")" +
                    ", cB=(" + cForB.CoordinateSystem.BasisZ.X.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "," +
                    cForB.CoordinateSystem.BasisZ.Y.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "," +
                    cForB.CoordinateSystem.BasisZ.Z.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ")");
            }

            // Если оси коннекторов не встречны, не вызываем ConnectTo — иначе Revit разворачивает/удаляет трубу!
            if (dotA > -0.95 || dotB > -0.95)
            {
                SmartConLogger.Warn(
                    "FloorHeating marker ConnectTo skipped (non-opposing axes) C" + data.CircuitIndex +
                    ": dotA=" + dotA.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) +
                    ", dotB=" + dotB.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) +
                    " [Action: проверьте ориентацию коннекторов в семействе AGK_Тёплый пол.rfa]");
                return false;
            }

            try
            {
                if (!pipeAConn.IsConnected && !cForA.IsConnected)
                    pipeAConn.ConnectTo(cForA);
                if (!pipeBConn.IsConnected && !cForB.IsConnected)
                    pipeBConn.ConnectTo(cForB);
            }
            catch (Exception ex)
            {
                SmartConLogger.Debug("Marker ConnectTo skipped for C" + data.CircuitIndex + ": " + ex.Message);
                return false;
            }

            placedOk = true;
            return true;
        }
        finally
        {
            if (!placedOk)
            {
                try
                {
                    if (doc.GetElement(inst.Id) is not null)
                        doc.Delete(inst.Id);
                }
                catch { /* Игнорируем ошибку очистки при откате маркера */ }
            }
        }
    }

    /// <summary>Вычисляет центр окна и направление от подающей трубы к обратной для предразделённой пары труб.</summary>
    private static bool TryResolvePreSplitPair(Pipe pipeSup, Pipe pipeRet, out XYZ midPt, out XYZ dir)
    {
        midPt = XYZ.Zero;
        dir = XYZ.BasisX;
        if (pipeSup.Location is not LocationCurve lcA || lcA.Curve is not Line lnA ||
            pipeRet.Location is not LocationCurve lcB || lcB.Curve is not Line lnB)
            return false;

        // Ищем ближайшую пару торцов двух предразделённых половин.
        var ptsA = new[] { lnA.GetEndPoint(0), lnA.GetEndPoint(1) };
        var ptsB = new[] { lnB.GetEndPoint(0), lnB.GetEndPoint(1) };
        var bestDist = double.PositiveInfinity;
        XYZ nearA = ptsA[1], farA = ptsA[0], nearB = ptsB[0], farB = ptsB[1];
        for (var i = 0; i < 2; i++)
        {
            for (var j = 0; j < 2; j++)
            {
                var d = ptsA[i].DistanceTo(ptsB[j]);
                if (d < bestDist)
                {
                    bestDist = d;
                    nearA = ptsA[i];
                    farA = ptsA[1 - i];
                    nearB = ptsB[j];
                    farB = ptsB[1 - j];
                }
            }
        }

        var v = farB - farA;
        if (v.GetLength() < 1e-4) return false;
        midPt = (nearA + nearB) * 0.5;
        dir = v.Normalize();
        return true;
    }

    /// <summary>Упорядочивает пару коннекторов маркера: первый — <c>SupplyHydronic</c>, второй — <c>ReturnHydronic</c>.</summary>
    private static (Connector Supply, Connector Return) OrderConnectorsSupplyFirst(Connector c0, Connector c1)
    {
        if (c0.PipeSystemType == PipeSystemType.SupplyHydronic || c1.PipeSystemType == PipeSystemType.ReturnHydronic)
            return (c0, c1);
        if (c1.PipeSystemType == PipeSystemType.SupplyHydronic || c0.PipeSystemType == PipeSystemType.ReturnHydronic)
            return (c1, c0);
        return (c0, c1);
    }

    /// <summary>Выделяет дальний и ближний к разрезу концы трубы с сохранением признака, какой конец является Start.</summary>
    private static bool TryGetPipeEndpoints(Pipe pipe, XYZ splitPt, out XYZ farPt, out XYZ nearPt, out bool keepStart)
    {
        farPt = XYZ.Zero;
        nearPt = XYZ.Zero;
        keepStart = true;
        if (pipe.Location is not LocationCurve lc || lc.Curve is not Line ln) return false;
        var p0 = ln.GetEndPoint(0);
        var p1 = ln.GetEndPoint(1);
        keepStart = p0.DistanceTo(splitPt) >= p1.DistanceTo(splitPt);
        farPt = keepStart ? p0 : p1;
        nearPt = keepStart ? p1 : p0;
        return farPt.DistanceTo(nearPt) > 1e-4;
    }

    /// <summary>
    /// Однозначно назначает коннекторы маркера на стороны <c>pipeA</c> и <c>pipeB</c>:
    /// приоритет — знак проекции смещения коннектора от центра разреза на направление к дальнему концу,
    /// запасной признак (если оба коннектора в одной точке) — направление оси <c>BasisZ</c>.
    /// </summary>
    private static (Connector ForA, Connector ForB) AssignMarkerConnectors(
        Connector c0, Connector c1, XYZ midPt, XYZ toFarA, XYZ toFarB)
    {
        var score0 = (c0.Origin - midPt).DotProduct(toFarA) + (c1.Origin - midPt).DotProduct(toFarB);
        var score1 = (c1.Origin - midPt).DotProduct(toFarA) + (c0.Origin - midPt).DotProduct(toFarB);
        if (System.Math.Abs(score0 - score1) > 1e-5)
            return score0 >= score1 ? (c0, c1) : (c1, c0);

        // Резерв при нулевой длине корпуса маркера: выбираем коннектор, смотрящий в сторону соответствующей трубы.
        var dirScore0 = c0.CoordinateSystem.BasisZ.DotProduct(toFarA) + c1.CoordinateSystem.BasisZ.DotProduct(toFarB);
        var dirScore1 = c1.CoordinateSystem.BasisZ.DotProduct(toFarA) + c0.CoordinateSystem.BasisZ.DotProduct(toFarB);
        return dirScore0 >= dirScore1 ? (c0, c1) : (c1, c0);
    }

    /// <summary>Проецирует целевую точку обрезки на прямую трубы, проходящую через её неподвижный дальний конец.</summary>
    private static XYZ ProjectOntoPipeAxis(XYZ candidatePt, XYZ farPt, XYZ dirToFar)
    {
        var t = (candidatePt - farPt).DotProduct(-dirToFar);
        return farPt - dirToFar * t;
    }

    /// <summary>Обрезает трубу с сохранением исходной ориентации <c>LocationCurve</c> (не меняет Start и End местами).</summary>
    private static void TrimPipeEndPreservingOrientation(Pipe pipe, XYZ farPt, XYZ newNearPt, bool keepStart)
    {
        if (pipe.Location is not LocationCurve lc) return;
        lc.Curve = keepStart
            ? Line.CreateBound(farPt, newNearPt)
            : Line.CreateBound(newNearPt, farPt);
    }

    /// <summary>
    /// Записывает расчётные параметры в маркер контура по согласованному стандарту:
    /// <c>ADSK_*</c> — для общих гидравлических/спецификационных параметров (<c>ADSK_Расход жидкости</c>, <c>ADSK_Потеря давления жидкости</c>),
    /// <c>SC_*</c> — для уникальных параметров водяного тёплого пола.
    /// </summary>
    private static void WriteMarkerParameters(FamilyInstance inst, FhLoopMarkerData data)
    {
        // Параметры диаметра и геометрии ТП (SC_*)
        TrySetDoubleInUnit(inst, "Диаметр", data.PipeOuterDiameterMm, UnitKind.Millimeters);
        TrySetDoubleInUnit(inst, "SC_Шаг укладки тёплого пола", data.PitchMm, UnitKind.Millimeters);
        TrySetDoubleInUnit(inst, "SC_Длина контура тёплого пола", data.TotalLengthM, UnitKind.Meters);

        // Общие гидравлические параметры стандарта ADSK (ADSK_Расход жидкости задаёт расход для коллектора!)
        TrySetDoubleInUnit(inst, "ADSK_Расход жидкости", data.FlowRateLpm / 60.0, UnitKind.LitersPerSecond);
        TrySetDoubleInUnit(inst, "ADSK_Потеря давления жидкости", data.PressureDropKpa * 1000.0, UnitKind.Pascals);
        TrySetDoubleInUnit(inst, "SC_Максимальная температура пола", data.MaxFloorTempC, UnitKind.Celsius);
        TrySetDoubleInUnit(inst, "SC_Средняя температура пола", data.AvgFloorTempC, UnitKind.Celsius);
    }

    private static void TrySetDoubleInUnit(Element elem, string paramName, double value, UnitKind kind)
    {
        var p = elem.LookupParameter(paramName);
        if (p is null || p.IsReadOnly || p.StorageType != StorageType.Double)
        {
            SmartConLogger.Debug("Marker parameter unavailable or read-only: '" + paramName + "'");
            return;
        }

        double internalValue;
#if REVIT2021_OR_GREATER
        var unitId = kind switch
        {
            UnitKind.Millimeters => UnitTypeId.Millimeters,
            UnitKind.Meters => UnitTypeId.Meters,
            UnitKind.LitersPerSecond => UnitTypeId.LitersPerSecond,
            UnitKind.Pascals => UnitTypeId.Pascals,
            UnitKind.Celsius => UnitTypeId.Celsius,
            _ => UnitTypeId.Millimeters
        };
        internalValue = UnitUtils.ConvertToInternalUnits(value, unitId);
#else
        var dut = kind switch
        {
            UnitKind.Millimeters => DisplayUnitType.DUT_MILLIMETERS,
            UnitKind.Meters => DisplayUnitType.DUT_METERS,
            UnitKind.LitersPerSecond => DisplayUnitType.DUT_LITERS_PER_SECOND,
            UnitKind.Pascals => DisplayUnitType.DUT_PASCALS,
            UnitKind.Celsius => DisplayUnitType.DUT_CELSIUS,
            _ => DisplayUnitType.DUT_MILLIMETERS
        };
        internalValue = UnitUtils.ConvertToInternalUnits(value, dut);
#endif
        try { p.Set(internalValue); }
        catch (Exception ex) { SmartConLogger.Debug("Set param '" + paramName + "' warning: " + ex.Message); }
    }

    private static Pipe? FindBestHorizontalPipe(Document doc, IReadOnlyList<long> createdIds)
    {
        Pipe? best = null;
        var bestZ = double.NegativeInfinity;
        var bestLen = 0.0;
        var minLenFt = FloorHeatingRevitPlanBuilder.MmToFeet(MinHostPipeLengthMm);

        for (var i = 0; i < createdIds.Count; i++)
        {
            if (doc.GetElement(ElementIdCompat.Create(createdIds[i])) is not Pipe pipe) continue;
            if (pipe.Location is not LocationCurve lc || lc.Curve is not Line ln) continue;
            var p0 = ln.GetEndPoint(0);
            var p1 = ln.GetEndPoint(1);
            if (System.Math.Abs(p0.Z - p1.Z) > 0.01) continue; // только горизонтальные трубы

            var len = p0.DistanceTo(p1);
            if (len < minLenFt) continue;
            var z = (p0.Z + p1.Z) * 0.5;
            // Приоритет: верхняя греющая петля (макс. Z), внутри неё — самая длинная прямая.
            if (z > bestZ + 0.05 || (System.Math.Abs(z - bestZ) <= 0.05 && len > bestLen))
            {
                best = pipe;
                bestZ = z;
                bestLen = len;
            }
        }
        return best;
    }

    private static Connector? FindNearestEndConnector(Pipe pipe, XYZ point)
    {
        Connector? best = null;
        var bestDist = double.PositiveInfinity;
        foreach (Connector c in pipe.ConnectorManager.Connectors)
        {
            if (c.ConnectorType != ConnectorType.End) continue;
            var d = c.Origin.DistanceTo(point);
            if (d < bestDist) { bestDist = d; best = c; }
        }
        return best;
    }

    private static List<Connector> GetPipingConnectors(FamilyInstance inst)
    {
        var list = new List<Connector>(4);
        var mgr = inst.MEPModel?.ConnectorManager;
        if (mgr is null) return list;
        foreach (Connector c in mgr.Connectors)
        {
            if (c.Domain == Domain.DomainPiping && c.ConnectorType == ConnectorType.End)
                list.Add(c);
        }
        return list;
    }

    private enum UnitKind { Millimeters, Meters, LitersPerSecond, Pascals, Celsius }
}
