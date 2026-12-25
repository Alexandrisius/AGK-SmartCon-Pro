using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Math;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Revit.Extensions;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Часть <see cref="RevitFloorHeatingLayoutBuilder"/>: точное выравнивание и подключение
/// жёсткого семейства <c>UTurn</c> (калач) коннектор-к-коннектору с переиспользованием
/// векторной математики <see cref="VectorUtils"/> (PipeConnect) и общие утилиты коннекторов.
/// Не зависит от положения Origin в <c>.rfa</c> и знака обхода петли (<c>OK</c>/<c>FLIPPED</c>).
/// </summary>
public sealed partial class RevitFloorHeatingLayoutBuilder
{
    /// <summary>
    /// Выравнивает плоский U-калач по фактическим коннекторам обоих портов (выбирая наилучшее
    /// из двух назначений портов) и выполняет <c>ConnectTo</c> к входящей и выходящей трубам.
    /// </summary>
    private static void AlignAndConnectUTurn(
        Document doc,
        FamilyInstance instance,
        FhUTurnInstancePlan uturn,
        double pipeZFt,
        Dictionary<int, ElementId> segmentStartPipeIds,
        Dictionary<int, ElementId> segmentEndPipeIds,
        int circuitIndex,
        List<FhBuildIssue> issues)
    {
        var fitConns = GetPipingEndConnectors(instance);
        if (fitConns.Count < 2)
        {
            issues.Add(new FhBuildIssue(
                FhBuildIssueKind.ConnectorNotAligned,
                circuitIndex,
                "U-калач #" + uturn.SlotIndex + ": найдено коннекторов меньше 2 (" + fitConns.Count + ").",
                uturn.InsertPointMm));
            return;
        }

        var portInPt = ToXyz(uturn.PortInMm, pipeZFt);
        var portOutPt = ToXyz(uturn.PortOutMm, pipeZFt);
        var inPipe = ResolvePipeByIndex(doc, uturn.InSegmentIndex, segmentEndPipeIds);
        var outPipe = ResolvePipeByIndex(doc, uturn.OutSegmentIndex, segmentStartPipeIds);
        var inPipeConn = inPipe is not null ? FindClosestFreePipeConnector(inPipe, portInPt) : null;
        var outPipeConn = outPipe is not null ? FindClosestFreePipeConnector(outPipe, portOutPt) : null;

        // Направление входа трубы В калач (коннектор калача должен смотреть противоположно, т.е. -inDir).
        var rawFwd = new XYZ(uturn.ForwardDir.X, uturn.ForwardDir.Y, 0.0);
        var inDir = rawFwd.GetLength() > 1e-6 ? rawFwd.Normalize() : XYZ.BasisX;
        if (inPipeConn is not null)
        {
            var pipeOutDir = new XYZ(inPipeConn.CoordinateSystem.BasisZ.X, inPipeConn.CoordinateSystem.BasisZ.Y, 0.0);
            if (pipeOutDir.GetLength() > 1e-6)
                inDir = pipeOutDir.Normalize();
        }
        var targetFitBasisZ = new Vec3(-inDir.X, -inDir.Y, 0.0);
        var targetInPt = inPipeConn?.Origin ?? portInPt;
        var targetOutPt = outPipeConn?.Origin ?? portOutPt;
        var targetVec = new Vec3(targetOutPt.X - targetInPt.X, targetOutPt.Y - targetInPt.Y, 0.0);

        // Пробуем оба назначения (c0→in, c1→out) и (c1→in, c0→out): выбираем с минимальной невязкой второго порта.
        var c0 = fitConns[0];
        var c1 = fitConns[1];
        var err01 = ComputeUTurnPairMismatchFt(c0, c1, targetFitBasisZ, targetVec, out var rot01);
        var err10 = ComputeUTurnPairMismatchFt(c1, c0, targetFitBasisZ, targetVec, out var rot10);
        var useSwap = err10 < err01;
        var fitIn = useSwap ? c1 : c0;
        var fitOut = useSwap ? c0 : c1;
        var fitInId = fitIn.Id;
        var fitOutId = fitOut.Id;
        var rotZ = useSwap ? rot10 : rot01;

        ApplyPlanMoveAndRotateZ(doc, instance, fitIn.Origin, targetInPt, rotZ);

        // После Regenerate перечитываем коннекторы и делаем финальную коррекцию позиции (паттерн PipeConnect).
        fitIn = FindConnectorById(instance, fitInId);
        if (fitIn is not null)
        {
            var corr = targetInPt - fitIn.Origin;
            if (corr.GetLength() > 1e-6 && corr.GetLength() < 10.0)
            {
                ElementTransformUtils.MoveElement(doc, instance.Id, corr);
                doc.Regenerate();
            }
        }

        fitIn = FindConnectorById(instance, fitInId);
        fitOut = FindConnectorById(instance, fitOutId);
        TryConnectWithDiagnostics(fitIn, inPipeConn, "U-калач #" + uturn.SlotIndex + " (вход)", circuitIndex, uturn.PortInMm, issues);
        TryConnectWithDiagnostics(fitOut, outPipeConn, "U-калач #" + uturn.SlotIndex + " (выход)", circuitIndex, uturn.PortOutMm, issues);
    }

    private static Connector? FindClosestFreePipeConnectorWithin(
        Document doc,
        IReadOnlyList<ElementId> pipeIds,
        XYZ targetPt,
        double maxDistFt,
        Connector? exclude)
    {
        var best = FindClosestFreePipeConnectorGlobal(doc, pipeIds, targetPt, exclude);
        return best is not null && best.Origin.DistanceTo(targetPt) <= maxDistFt ? best : null;
    }

    private static Connector? FindClosestFreePipeConnectorGlobal(
        Document doc,
        IReadOnlyList<ElementId> pipeIds,
        XYZ targetPt,
        Connector? exclude)
    {
        Connector? best = null;
        var minDist = double.MaxValue;
        var exclOwner = exclude?.Owner?.Id.GetValue();
        var exclId = exclude?.Id;
        for (var i = 0; i < pipeIds.Count; i++)
        {
            if (doc.GetElement(pipeIds[i]) is not Pipe pipe) continue;
            var ownerId = pipe.Id.GetValue();
            foreach (Connector c in pipe.ConnectorManager.Connectors)
            {
                if (c.IsConnected || c.ConnectorType == ConnectorType.Curve) continue;
                if (c.Domain != Domain.DomainPiping) continue;
                if (exclOwner.HasValue && ownerId == exclOwner.Value && c.Id == exclId) continue;

                var d = c.Origin.DistanceTo(targetPt);
                if (d < minDist) { minDist = d; best = c; }
            }
        }
        return best;
    }

    private static double ComputeUTurnPairMismatchFt(
        Connector fitIn,
        Connector fitOut,
        Vec3 targetFitInBasisZ,
        Vec3 targetVec,
        out double rotAngleRad)
    {
        var curZ = NormalizePlanVec(fitIn.CoordinateSystem.BasisZ);
        rotAngleRad = VectorUtils.AngleBetweenInPlane(curZ, targetFitInBasisZ, Vec3.BasisZ);
        var rel = new Vec3(fitOut.Origin.X - fitIn.Origin.X, fitOut.Origin.Y - fitIn.Origin.Y, 0.0);
        var rotRel = RotateVecAroundZ(rel, rotAngleRad);
        return VectorUtils.DistanceTo(rotRel, targetVec);
    }

    private static void ApplyPlanMoveAndRotateZ(
        Document doc,
        FamilyInstance instance,
        XYZ currentAnchor,
        XYZ targetAnchor,
        double rotZRad)
    {
        var delta = targetAnchor - currentAnchor;
        if (delta.GetLength() > 1e-6)
            ElementTransformUtils.MoveElement(doc, instance.Id, delta);

        if (System.Math.Abs(rotZRad) > 1e-6)
            ElementTransformUtils.RotateElement(doc, instance.Id, Line.CreateBound(targetAnchor, targetAnchor + XYZ.BasisZ), rotZRad);

        doc.Regenerate();
    }

    private static void TryConnectWithDiagnostics(
        Connector? fitConn,
        Connector? pipeConn,
        string label,
        int circuitIndex,
        FhPoint fallbackPtMm,
        List<FhBuildIssue> issues)
    {
        if (fitConn is null || pipeConn is null)
        {
            issues.Add(new FhBuildIssue(
                FhBuildIssueKind.ConnectorNotAligned,
                circuitIndex,
                label + ": отсутствует свободный коннектор фитинга или трубы.",
                fallbackPtMm));
            return;
        }

        var gapMm = FloorHeatingRevitPlanBuilder.FeetToMm(fitConn.Origin.DistanceTo(pipeConn.Origin));
        if (gapMm > FloorHeatingRevitPlanBuilder.FeetToMm(ConnectorMatchToleranceFt))
        {
            issues.Add(new FhBuildIssue(
                FhBuildIssueKind.ConnectorNotAligned,
                circuitIndex,
                label + ": зазор до трубы " + gapMm.ToString("F1", CultureInfo.InvariantCulture) + " мм превышает допуск.",
                fallbackPtMm,
                gapMm));
            return;
        }

        // Проверяем встречность осей коннекторов до ConnectTo, чтобы в логе сразу видеть причину переворота сети.
        var axisDot = fitConn.CoordinateSystem.BasisZ.DotProduct(pipeConn.CoordinateSystem.BasisZ);
        if (axisDot > -0.95)
        {
            SmartConLogger.Warn(
                label + ": оси коннекторов не встречны (dot=" + axisDot.ToString("F3", CultureInfo.InvariantCulture) +
                ", gap=" + gapMm.ToString("F1", CultureInfo.InvariantCulture) + " мм, fit=" + fitConn.Owner.Id.GetValue() +
                ", pipe=" + pipeConn.Owner.Id.GetValue() + ") [Action: проверьте ориентацию фитинга/трубы и последний JSON-дамп]");
        }

        try
        {
            fitConn.ConnectTo(pipeConn);
        }
        catch (Exception ex)
        {
            issues.Add(new FhBuildIssue(
                FhBuildIssueKind.ConnectorNotAligned,
                circuitIndex,
                label + ": ошибка ConnectTo (зазор " + gapMm.ToString("F1", CultureInfo.InvariantCulture) + " мм): " + ex.Message,
                fallbackPtMm,
                gapMm));
        }
    }

    private static List<Connector> GetPipingEndConnectors(FamilyInstance instance)
    {
        var result = new List<Connector>(2);
        var cm = instance.MEPModel?.ConnectorManager;
        if (cm is null) return result;
        foreach (Connector c in cm.Connectors)
        {
            if (c.ConnectorType == ConnectorType.Curve) continue;
            if (c.Domain != Domain.DomainPiping) continue;
            result.Add(c);
        }
        return result;
    }

    private static Connector? FindConnectorById(FamilyInstance instance, int connectorId)
    {
        var cm = instance.MEPModel?.ConnectorManager;
        if (cm is null) return null;
        return cm.FindByIndex(connectorId);
    }

    private static Pipe? ResolvePipeByIndex(Document doc, int? segIndex, Dictionary<int, ElementId> segmentPipeIds)
    {
        if (!segIndex.HasValue || !segmentPipeIds.TryGetValue(segIndex.Value, out var pipeId))
            return null;
        return doc.GetElement(pipeId) as Pipe;
    }

    private static Connector? FindClosestFreePipeConnector(Pipe pipe, XYZ targetPt)
    {
        Connector? best = null;
        var minDist = double.MaxValue;
        foreach (Connector c in pipe.ConnectorManager.Connectors)
        {
            if (c.IsConnected || c.ConnectorType == ConnectorType.Curve) continue;
            if (c.Domain != Domain.DomainPiping) continue;
            var d = c.Origin.DistanceTo(targetPt);
            if (d < minDist) { minDist = d; best = c; }
        }
        return best;
    }

    private static Vec3 NormalizePlanVec(XYZ v)
    {
        var len = System.Math.Sqrt(v.X * v.X + v.Y * v.Y);
        return len > 1e-6 ? new Vec3(v.X / len, v.Y / len, 0.0) : Vec3.BasisX;
    }

    private static Vec3 RotateVecAroundZ(Vec3 v, double angleRad)
    {
        var cos = System.Math.Cos(angleRad);
        var sin = System.Math.Sin(angleRad);
        return new Vec3(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos, v.Z);
    }

    private static void LogIssuesSummary(IReadOnlyList<FhBuildIssue> issues)
    {
        if (issues.Count == 0) return;
        foreach (var grp in issues.GroupBy(i => i.Kind))
        {
            var sample = grp.First();
            SmartConLogger.Warn(
                "FloorHeating issue [" + grp.Key + "] x" + grp.Count().ToString(CultureInfo.InvariantCulture) +
                ": " + sample.Message +
                " [Action: проверьте семейство UTurn, правило отвода в PipeType и последний JSON-дамп в FloorHeatingDumps]");
        }
    }
}
