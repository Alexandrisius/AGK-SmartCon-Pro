using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Structure;
using SmartCon.Core.Logging;
using SmartCon.Core.Math;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Часть <see cref="RevitFloorHeatingLayoutBuilder"/>: прямая вставка встроенного ADSK-отвода
/// (<c>Поворот без фиксатора</c>) на коротких перемычках (<c>&lt; 150 мм</c>).
/// Выставляет <c>Угол</c> и целевой <c>Коэффициент гиба</c> ДО подключения к трубам,
/// чтобы дефолтный <c>k = 2</c> (<c>L ≈ 80 мм</c>) не переворачивал короткую трубу
/// и не вызывал откат транзакции (<c>opposite direction</c>).
/// </summary>
public sealed partial class RevitFloorHeatingLayoutBuilder
{
    private FamilyInstance? TryPlaceDirectShortBridgeElbow(
        Document doc,
        Level level,
        Pipe prevPipe,
        Pipe nextPipe,
        Connector cPrev,
        Connector cNext,
        double pipeZFt,
        FhBuildOptions opts,
        FhElbowHint hint,
        int circuitIndex,
        List<FhBuildIssue> issues)
    {
        var symbolId = _familyProvider.FindFittingSymbolId(doc, FloorHeatingEmbeddedFamilies.ElbowFamilyName);
        if (symbolId is null || doc.GetElement(symbolId) is not FamilySymbol symbol)
            return null;

        var turnRad = hint.TurnAngleDeg * (System.Math.PI / 180.0);
        if (turnRad <= 1e-3 || turnRad >= System.Math.PI - 1e-3)
            return null;

        var apexPt = ToXyz(hint.ApexMm, pipeZFt);
        var dirToPrev = GetPipeDirFromEnd(prevPipe, cPrev.Origin);
        var dirToNext = GetPipeDirFromEnd(nextPipe, cNext.Origin);
        if (dirToPrev is null || dirToNext is null)
            return null;

        try
        {
            if (!symbol.IsActive) symbol.Activate();
            var instance = doc.Create.NewFamilyInstance(apexPt, symbol, level, StructuralType.NonStructural);
            TryApplyDoubleParameter(instance, "R", FloorHeatingRevitPlanBuilder.MmToFeet(opts.PipeDiameterMm * 0.5), circuitIndex, issues, warnOnly: true);
            var angParam = instance.LookupParameter("Угол");
            if (angParam is not null && !angParam.IsReadOnly && angParam.StorageType == StorageType.Double)
                angParam.Set(turnRad);
            doc.Regenerate();

            TryApplyElbowBendRadius(doc, instance, opts.ElbowRadiusParameterName, hint.TargetRadiusMm, circuitIndex, issues);
            doc.Regenerate();

            var fitConns = GetPipingEndConnectors(instance);
            if (fitConns.Count < 2)
            {
                doc.Delete(instance.Id);
                return null;
            }

            var vecPrev = new Vec3(dirToPrev.X, dirToPrev.Y, 0.0);
            var vecNext = new Vec3(dirToNext.X, dirToNext.Y, 0.0);
            var (fitA, fitB, rotRad, angErr) = ChooseElbowPortPair(fitConns[0], fitConns[1], vecPrev, vecNext);
            if (angErr > 0.05)
            {
                var mp = Plane.CreateByNormalAndOrigin(XYZ.BasisY, instance.GetTransform().Origin);
                var mirrored = ElementTransformUtils.MirrorElements(doc, new[] { instance.Id }, mp, mirrorCopies: false);
                doc.Regenerate();
                if (mirrored.Count > 0 && doc.GetElement(mirrored.First()) is FamilyInstance mi)
                    instance = mi;
                fitConns = GetPipingEndConnectors(instance);
                if (fitConns.Count < 2)
                {
                    doc.Delete(instance.Id);
                    return null;
                }
                (fitA, fitB, rotRad, angErr) = ChooseElbowPortPair(fitConns[0], fitConns[1], vecPrev, vecNext);
                if (angErr > 0.05)
                {
                    doc.Delete(instance.Id);
                    return null;
                }
            }

            var fitAId = fitA.Id;
            var fitBId = fitB.Id;
            if (System.Math.Abs(rotRad) > 1e-6)
            {
                var instOrigin = instance.GetTransform().Origin;
                ElementTransformUtils.RotateElement(doc, instance.Id, Line.CreateBound(instOrigin, instOrigin + XYZ.BasisZ), rotRad);
                doc.Regenerate();
            }

            var corr = apexPt - instance.GetTransform().Origin;
            if (corr.GetLength() > 1e-6)
            {
                ElementTransformUtils.MoveElement(doc, instance.Id, corr);
                doc.Regenerate();
            }

            fitA = FindConnectorById(instance, fitAId);
            fitB = FindConnectorById(instance, fitBId);
            if (fitA is null || fitB is null)
            {
                doc.Delete(instance.Id);
                return null;
            }

            if (!TryTrimPipeEndToPoint(prevPipe, cPrev.Origin, fitA.Origin) ||
                !TryTrimPipeEndToPoint(nextPipe, cNext.Origin, fitB.Origin))
            {
                doc.Delete(instance.Id);
                return null;
            }

            doc.Regenerate();
            var newPrevConn = FindClosestFreePipeConnector(prevPipe, fitA.Origin);
            var newNextConn = FindClosestFreePipeConnector(nextPipe, fitB.Origin);
            if (newPrevConn is null || newNextConn is null)
            {
                doc.Delete(instance.Id);
                return null;
            }

            fitA.ConnectTo(newPrevConn);
            fitB.ConnectTo(newNextConn);
            return instance;
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("Direct short-bridge elbow fallback (" + hint.FirstSegmentIndex + "->" + hint.SecondSegmentIndex + "): " + ex.Message);
            return null;
        }
    }

    private static (Connector FitA, Connector FitB, double RotRad, double SecondAngleErrRad) ChooseElbowPortPair(
        Connector c0,
        Connector c1,
        Vec3 targetPrevOutDir,
        Vec3 targetNextOutDir)
    {
        var r0 = VectorUtils.AngleBetweenInPlane(NormalizePlanVec(c0.CoordinateSystem.BasisZ), targetPrevOutDir, Vec3.BasisZ);
        var e0 = VectorUtils.AngleBetween(RotateVecAroundZ(NormalizePlanVec(c1.CoordinateSystem.BasisZ), r0), targetNextOutDir);

        var r1 = VectorUtils.AngleBetweenInPlane(NormalizePlanVec(c1.CoordinateSystem.BasisZ), targetPrevOutDir, Vec3.BasisZ);
        var e1 = VectorUtils.AngleBetween(RotateVecAroundZ(NormalizePlanVec(c0.CoordinateSystem.BasisZ), r1), targetNextOutDir);

        return e0 <= e1 ? (c0, c1, r0, e0) : (c1, c0, r1, e1);
    }

    private static XYZ? GetPipeDirFromEnd(Pipe pipe, XYZ nearEnd)
    {
        if (pipe.Location is not LocationCurve lc || lc.Curve is not Line line)
            return null;
        var p0 = line.GetEndPoint(0);
        var p1 = line.GetEndPoint(1);
        var far = p0.DistanceTo(nearEnd) <= p1.DistanceTo(nearEnd) ? p1 : p0;
        var v = far - nearEnd;
        return v.GetLength() > 1e-6 ? v.Normalize() : null;
    }

    private static bool TryTrimPipeEndToPoint(Pipe pipe, XYZ oldEnd, XYZ newEnd)
    {
        if (pipe.Location is not LocationCurve lc || lc.Curve is not Line line)
            return false;
        var p0 = line.GetEndPoint(0);
        var p1 = line.GetEndPoint(1);
        var keep0 = p0.DistanceTo(oldEnd) > p1.DistanceTo(oldEnd);
        var start = keep0 ? p0 : newEnd;
        var end = keep0 ? newEnd : p1;
        if (start.DistanceTo(end) <= FloorHeatingRevitPlanBuilder.MmToFeet(FloorHeatingRevitPlanBuilder.RevitMinPipeLengthMm))
            return false;
        lc.Curve = Line.CreateBound(start, end);
        return true;
    }
}
