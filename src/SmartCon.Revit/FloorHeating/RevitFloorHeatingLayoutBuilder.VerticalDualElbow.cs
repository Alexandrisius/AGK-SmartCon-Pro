using System.Globalization;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.Revit.FloorHeating;

/// <summary>
/// Часть <see cref="RevitFloorHeatingLayoutBuilder"/>: построение 3D-вертикальных переходов уровней
/// (двухслойная разводка <c>DualLayerSubSlab</c>) через два штатных отвода и наклонную прямую трубу
/// (<c>Pipe → NewElbowFitting → Pipe(наклонная) → NewElbowFitting → Pipe</c>) без семейства S-утки и <c>MirrorElements</c>.
/// </summary>
public sealed partial class RevitFloorHeatingLayoutBuilder
{
    /// <summary>
    /// Строит все вертикальные переходы контура через пару штатных 3D-отводов и наклонную трубу;
    /// при невозможности построить переход отводами фиксирует диагностику <see cref="FhBuildIssueKind.ElbowCreationFailed"/>.
    /// </summary>
    private static (int PipesAdded, int ElbowsAdded) PlaceVerticalDualElbows(
        Document doc,
        IReadOnlyList<FhSBendInstancePlan> transitions,
        ElementId pipeTypeId,
        ElementId systemTypeId,
        ElementId levelId,
        double upperBaseZFt,
        double diameterFt,
        FhBuildOptions opts,
        FhTagContext tagCtx,
        int circuitIndex,
        IReadOnlyList<ElementId> allCircuitPipeIds,
        List<long> createdIds,
        List<FhBuildIssue> issues)
    {
        if (doc.GetElement(levelId) is not Level level)
            return (0, 0);

        var pipesAdded = 0;
        var elbowsAdded = 0;

        for (var i = 0; i < transitions.Count; i++)
        {
            var tr = transitions[i];
            if (TryPlaceSingleVerticalDualElbow(
                    doc, tr, level, pipeTypeId, systemTypeId, upperBaseZFt, diameterFt,
                    opts, tagCtx, circuitIndex, allCircuitPipeIds, createdIds, issues, out var failureReason))
            {
                pipesAdded += 1;
                elbowsAdded += 2;
                continue;
            }

            issues.Add(new FhBuildIssue(
                FhBuildIssueKind.ElbowCreationFailed,
                circuitIndex,
                "Не удалось построить 3D-переход #" + tr.SlotIndex + " через 2 отвода: " + failureReason,
                tr.InsertPointMm,
                tr.LateralOffsetMm));
        }

        return (pipesAdded, elbowsAdded);
    }

    /// <summary>
    /// Пытается построить один 3D-переход уровней удлинением соосных горизонтальных труб до апексов <c>Q1</c>/<c>Q2</c>,
    /// созданием наклонной <see cref="Pipe"/> и подключением двух отводов <c>NewElbowFitting</c> с целевым радиусом.
    /// При любом отказе полностью восстанавливает исходные оси труб и удаляет частично созданные элементы.
    /// </summary>
    private static bool TryPlaceSingleVerticalDualElbow(
        Document doc,
        FhSBendInstancePlan tr,
        Level level,
        ElementId pipeTypeId,
        ElementId systemTypeId,
        double upperBaseZFt,
        double diameterFt,
        FhBuildOptions opts,
        FhTagContext tagCtx,
        int circuitIndex,
        IReadOnlyList<ElementId> allCircuitPipeIds,
        List<long> createdIds,
        List<FhBuildIssue> issues,
        out string failureReason)
    {
        failureReason = string.Empty;
        var hasExplicitZ = System.Math.Abs(tr.PortOutElevationMm - tr.PortInElevationMm) > 1e-3;
        var zInMm = hasExplicitZ ? tr.PortInElevationMm : tr.BaseElevationMm - tr.OffsetSign * tr.LateralOffsetMm * 0.5;
        var zOutMm = hasExplicitZ ? tr.PortOutElevationMm : tr.BaseElevationMm + tr.OffsetSign * tr.LateralOffsetMm * 0.5;

        var expectedInPt = ToXyz(tr.PortInMm, upperBaseZFt + FloorHeatingRevitPlanBuilder.MmToFeet(zInMm));
        var expectedOutPt = ToXyz(tr.PortOutMm, upperBaseZFt + FloorHeatingRevitPlanBuilder.MmToFeet(zOutMm));
        var searchTolFt = FloorHeatingRevitPlanBuilder.MmToFeet(40.0);

        var cIn = FindClosestFreePipeConnectorWithin(doc, allCircuitPipeIds, expectedInPt, searchTolFt, exclude: null);
        var cOut = FindClosestFreePipeConnectorWithin(doc, allCircuitPipeIds, expectedOutPt, searchTolFt, exclude: cIn);
        if (cIn?.Owner is not Pipe inPipe || cOut?.Owner is not Pipe outPipe || inPipe.Id == outPipe.Id)
        {
            failureReason = "не найдена пара свободных труб на нижней и верхней отметках.";
            return false;
        }

        if (inPipe.Location is not LocationCurve inLc || inLc.Curve is not Line origInLine ||
            outPipe.Location is not LocationCurve outLc || outLc.Curve is not Line origOutLine)
        {
            failureReason = "не удалось прочитать геометрию осей соединяемых труб.";
            return false;
        }

        var pIn = cIn.Origin;
        var pOut = cOut.Origin;
        var delta = pOut - pIn;
        var hMm = FloorHeatingRevitPlanBuilder.FeetToMm(System.Math.Abs(delta.Z));
        var deltaXY = new XYZ(delta.X, delta.Y, 0.0);
        var lMm = FloorHeatingRevitPlanBuilder.FeetToMm(deltaXY.GetLength());
        if (hMm < 5.0 || lMm < 5.0)
        {
            failureReason = "вырожденный габарит перехода (H=" + hMm.ToString("F1", CultureInfo.InvariantCulture) + ", L=" + lMm.ToString("F1", CultureInfo.InvariantCulture) + " мм).";
            return false;
        }

        var fwd3D = deltaXY.Normalize();
        var dirIn = GetPipeDirTowardEnd(origInLine, pIn);
        var dirOut = GetPipeDirAwayFromEnd(origOutLine, pOut);
        if (dirIn is null || dirOut is null ||
            dirIn.DotProduct(fwd3D) < 0.995 ||
            dirOut.DotProduct(fwd3D) < 0.995)
        {
            failureReason = "входная и выходная трубы не соосны в плане.";
            return false;
        }

        double apex1AxialMm;
        double apex2AxialMm;
        double bendRadiusMm;
        double turnAngleDeg;

        // Приоритет 1: готовый точный 3D-профиль DualElbow3d от нативного ядра v3.2 (без дублирующего декомпозитора).
        if (tr.DualElbow3d is { } de &&
            de.BendRadiusMm > 1.0 &&
            de.ElbowAngleDeg >= 10.0 &&
            System.Math.Abs(lMm - de.HorizontalRunMm) <= 5.0 &&
            System.Math.Abs(hMm - de.DeltaZMm) <= 2.0 &&
            de.FirstApexOffsetMm > 1.0 &&
            de.SecondApexOffsetMm > de.FirstApexOffsetMm &&
            de.SecondApexOffsetMm < lMm - 1.0)
        {
            apex1AxialMm = de.FirstApexOffsetMm;
            apex2AxialMm = de.SecondApexOffsetMm;
            bendRadiusMm = de.BendRadiusMm;
            turnAngleDeg = de.ElbowAngleDeg;
        }
        else
        {
            if (tr.DualElbow3d is { } mismatch)
            {
                SmartConLogger.Debug(
                    "3D DualElbow переход #" + tr.SlotIndex + ": расхождение фактических торцов (L=" +
                    lMm.ToString("F1", CultureInfo.InvariantCulture) + ", H=" + hMm.ToString("F1", CultureInfo.InvariantCulture) +
                    ") с профилем DualElbow3d (L=" + mismatch.HorizontalRunMm.ToString("F1", CultureInfo.InvariantCulture) +
                    ", H=" + mismatch.DeltaZMm.ToString("F1", CultureInfo.InvariantCulture) +
                    ") — выполнен откат на расчётный декомпозитор.");
            }

            // Резервный путь только для синтетических фикстур/старых планов без совместимого DualElbow3d.
            var targetRadiusMm = FloorHeatingSBendDecomposer.ResolveTargetRadiusMm(opts);
            var decomp = FloorHeatingSBendDecomposer.TryDecompose(lMm, hMm, targetRadiusMm, opts.DualElbowMinBridgeMm);
            if (decomp is null)
            {
                failureReason = "недостаточно длины L=" + lMm.ToString("F1", CultureInfo.InvariantCulture) + " мм для подъёма H=" + hMm.ToString("F1", CultureInfo.InvariantCulture) + " мм.";
                return false;
            }
            apex1AxialMm = decomp.Apex1AxialMm;
            apex2AxialMm = decomp.Apex2AxialMm;
            bendRadiusMm = decomp.BendRadiusMm;
            turnAngleDeg = decomp.TurnAngleDeg;
        }

        var q1 = pIn + dirIn * FloorHeatingRevitPlanBuilder.MmToFeet(apex1AxialMm);
        var tailMm = lMm - apex2AxialMm;
        var q2 = pOut - dirOut * FloorHeatingRevitPlanBuilder.MmToFeet(tailMm);

        if (q1.DistanceTo(q2) <= FloorHeatingRevitPlanBuilder.MmToFeet(FloorHeatingRevitPlanBuilder.RevitMinPipeLengthMm))
        {
            failureReason = "длина наклонной трубы меньше минимума Revit (2.54 мм).";
            return false;
        }

        // Строим и проверяем обе обновлённые оси ДО мутации модели, чтобы не оставлять сдвинутый торец при отказе.
        if (!TryBuildAdjustedLine(origInLine, pIn, q1, out var newInLine) ||
            !TryBuildAdjustedLine(origOutLine, pOut, q2, out var newOutLine))
        {
            failureReason = "невозможно безопасно удлинить соединяемые трубы до апексов.";
            return false;
        }

        Pipe? slopedPipe = null;
        FamilyInstance? elbow1 = null;
        FamilyInstance? elbow2 = null;
        var localIssues = new List<FhBuildIssue>();

        try
        {
            inLc.Curve = newInLine;
            outLc.Curve = newOutLine;

            // Наклонная труба перехода наследует тип системы (подача или обратка) от стыкуемых труб.
            var transitionSystemTypeId = inPipe.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId();
            var effectiveTransitionSystemId = transitionSystemTypeId is not null && transitionSystemTypeId != ElementId.InvalidElementId
                ? transitionSystemTypeId
                : systemTypeId;

            slopedPipe = Pipe.Create(doc, effectiveTransitionSystemId, pipeTypeId, level.Id, q1, q2);
            var diaParam = slopedPipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
            if (diaParam is not null && !diaParam.IsReadOnly)
                diaParam.Set(diameterFt);
            MarkGeneratedElement(slopedPipe, tagCtx);
            doc.Regenerate();

            var cIn1 = FindClosestFreePipeConnector(inPipe, q1);
            var cSloped1 = FindClosestFreePipeConnector(slopedPipe, q1);
            if (cIn1 is null || cSloped1 is null)
                throw new InvalidOperationException("Не найдены свободные коннекторы для 1-го 3D-отвода.");

            elbow1 = doc.Create.NewElbowFitting(cIn1, cSloped1);
            MarkGeneratedElement(elbow1, tagCtx);
            TryApplyElbowBendRadius(doc, elbow1, opts.ElbowRadiusParameterName, bendRadiusMm, circuitIndex, localIssues);
            doc.Regenerate();

            var cSloped2 = FindClosestFreePipeConnector(slopedPipe, q2);
            var cOut2 = FindClosestFreePipeConnector(outPipe, q2);
            if (cSloped2 is null || cOut2 is null)
                throw new InvalidOperationException("Не найдены свободные коннекторы для 2-го 3D-отвода.");

            elbow2 = doc.Create.NewElbowFitting(cSloped2, cOut2);
            MarkGeneratedElement(elbow2, tagCtx);
            TryApplyElbowBendRadius(doc, elbow2, opts.ElbowRadiusParameterName, bendRadiusMm, circuitIndex, localIssues);
            doc.Regenerate();

            issues.AddRange(localIssues);
            createdIds.Add(slopedPipe.Id.GetValue());
            createdIds.Add(elbow1.Id.GetValue());
            createdIds.Add(elbow2.Id.GetValue());
            return true;
        }
        catch (Exception ex)
        {
            failureReason = ex.Message;
            SmartConLogger.Warn(
                "3D DualElbow переход #" + tr.SlotIndex + " (H=" + hMm.ToString("F1", CultureInfo.InvariantCulture) +
                " мм, L=" + lMm.ToString("F1", CultureInfo.InvariantCulture) + " мм, θ=" +
                turnAngleDeg.ToString("F1", CultureInfo.InvariantCulture) + "°, R=" +
                bendRadiusMm.ToString("F1", CultureInfo.InvariantCulture) + " мм) не удался: " + ex.Message +
                " [Action: проверьте правило отвода в PipeType и параметры семейства Поворот без фиксатора]");

            // Удаляем частично созданные элементы и восстанавливаем исходные оси горизонтальных труб.
            TryDeleteSilent(doc, elbow2?.Id);
            TryDeleteSilent(doc, elbow1?.Id);
            TryDeleteSilent(doc, slopedPipe?.Id);
            try { inLc.Curve = origInLine; } catch { /* Откат транзакции очистит геометрию при критической ошибке */ }
            try { outLc.Curve = origOutLine; } catch { /* Откат транзакции очистит геометрию при критической ошибке */ }
            try { doc.Regenerate(); } catch { /* Игнорируем сбой регенерации при откате */ }
            return false;
        }
    }

    /// <summary>Возвращает единичный вектор оси трубы, направленный от дальнего конца к указанному торцу.</summary>
    private static XYZ? GetPipeDirTowardEnd(Line line, XYZ nearEnd)
    {
        var p0 = line.GetEndPoint(0);
        var p1 = line.GetEndPoint(1);
        var far = p0.DistanceTo(nearEnd) <= p1.DistanceTo(nearEnd) ? p1 : p0;
        var v = nearEnd - far;
        return v.GetLength() > 1e-6 ? v.Normalize() : null;
    }

    /// <summary>Возвращает единичный вектор оси трубы, направленный от указанного торца к дальнему концу.</summary>
    private static XYZ? GetPipeDirAwayFromEnd(Line line, XYZ nearEnd)
    {
        var p0 = line.GetEndPoint(0);
        var p1 = line.GetEndPoint(1);
        var far = p0.DistanceTo(nearEnd) <= p1.DistanceTo(nearEnd) ? p1 : p0;
        var v = far - nearEnd;
        return v.GetLength() > 1e-6 ? v.Normalize() : null;
    }

    /// <summary>
    /// Строит новую линию трубы с перенесённым торцом (<paramref name="oldEnd"/> → <paramref name="newEnd"/>)
    /// без изменения модели, проверяя минимальную длину <c>Pipe.Create</c> (2.54 мм).
    /// </summary>
    private static bool TryBuildAdjustedLine(Line origLine, XYZ oldEnd, XYZ newEnd, out Line adjusted)
    {
        adjusted = null!;
        var p0 = origLine.GetEndPoint(0);
        var p1 = origLine.GetEndPoint(1);
        var keep0 = p0.DistanceTo(oldEnd) > p1.DistanceTo(oldEnd);
        var start = keep0 ? p0 : newEnd;
        var end = keep0 ? newEnd : p1;
        if (start.DistanceTo(end) <= FloorHeatingRevitPlanBuilder.MmToFeet(FloorHeatingRevitPlanBuilder.RevitMinPipeLengthMm))
            return false;
        adjusted = Line.CreateBound(start, end);
        return true;
    }

    /// <summary>Безопасно удаляет элемент документа по ID, подавляя ошибку при уже выполненном каскадном удалении.</summary>
    private static void TryDeleteSilent(Document doc, ElementId? id)
    {
        if (id is null || id == ElementId.InvalidElementId)
            return;
        try
        {
            if (doc.GetElement(id) is not null)
                doc.Delete(id);
        }
        catch
        {
            // Элемент мог быть уже удалён каскадно вместе с соседним фитингом.
        }
    }
}
