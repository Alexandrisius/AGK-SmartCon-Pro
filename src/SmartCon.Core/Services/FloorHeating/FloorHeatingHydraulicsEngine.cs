using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Детализированный гидравлический движок водяного тёплого пола (БЕЗ приближённого коэффициента 1.3):
/// расчёт свойств воды по температуре, Дарси–Вейсбах / Colebrook–White для линейных потерь,
/// пофитинговая сумма местных сопротивлений <c>Σζ</c> (отводы по углу/радиусу, U-калачи,
/// вертикальные 3D-подъёмы на отводах), потери на клапанах/расходомерах (<c>Kv</c>) и балансировка каждого коллектора.
/// Также реализует <see cref="IFloorHeatingPhysicsCalculator"/>.
/// </summary>
public sealed partial class FloorHeatingHydraulicsEngine : IFloorHeatingPhysicsCalculator
{
    private const double RecommendedMaxVelocityMs = 0.8;

    /// <summary>
    /// Извлекает точные длины (по формулам <c>ADSK_Количество</c>) и количества всех фитингов
    /// из одного контура <see cref="FhRevitFloorCircuit"/>.
    /// </summary>
    public static (
        double StraightM,
        double ElbowsM,
        double UTurnsM,
        double PlanSBendsM,
        double VertSBendsM,
        int ElbowCount,
        int UTurnCount,
        int PlanSBendCount,
        int VertSBendCount,
        double SumZeta) MeasureCircuitGeometry(
        FhRevitFloorCircuit circuit,
        double innerDiameterMm,
        double defaultBendRadiusMm)
    {
        var straightMm = 0.0;
        var elbowsMm = 0.0;
        var uTurnsMm = 0.0;
        var elbowCount = 0;
        var uTurnCount = 0;
        var sumZeta = 0.0;

        var dI = System.Math.Max(4.0, innerDiameterMm);
        var targetDualRadiusMm = System.Math.Max(80.0, defaultBendRadiusMm);

        for (var r = 0; r < circuit.Runs.Count; r++)
        {
            var path = circuit.Runs[r].Path;
            var prims = path.Primitives;
            var slotCovered = new bool[prims.Count];

            // 1. U-калачи (формула ADSK: длина дуги = π · B / 2; ζ_180 по отношению R/d_i).
            if (path.UTurnSlots is not null)
            {
                for (var i = 0; i < path.UTurnSlots.Count; i++)
                {
                    var s = path.UTurnSlots[i];
                    uTurnCount++;
                    uTurnsMm += System.Math.PI * s.SpanMm * 0.5;
                    var bendR = s.BendRadiusMm > 1.0 ? s.BendRadiusMm : s.SpanMm * 0.5;
                    sumZeta += ComputeSmoothBendZeta(bendR / dI, 180.0);
                    MarkRange(slotCovered, s.StartPrimitiveIndex, s.EndPrimitiveIndex);
                }
            }

            // 2. Плоские S-смещения: всегда строятся через 2 штатных отвода + прямую трубу (DualElbow).
            if (path.SBendSlots is not null)
            {
                for (var i = 0; i < path.SBendSlots.Count; i++)
                {
                    var s = path.SBendSlots[i];
                    var decomp = FloorHeatingSBendDecomposer.TryDecompose(s.AxialLengthMm, s.LateralOffsetMm, targetDualRadiusMm);
                    if (decomp is not null)
                    {
                        straightMm += 2.0 * decomp.LeadStraightMm + decomp.ClearBridgeLengthMm;
                        elbowsMm += 2.0 * (2.0 * System.Math.PI * decomp.BendRadiusMm * (decomp.TurnAngleDeg / 360.0));
                        elbowCount += 2;
                        sumZeta += 2.0 * ComputeSmoothBendZeta(decomp.BendRadiusMm / dI, decomp.TurnAngleDeg);
                    }
                    else
                    {
                        straightMm += s.AnalyticalLengthMm;
                        var bendR = s.BendRadiusMm > 1.0 ? s.BendRadiusMm : targetDualRadiusMm;
                        sumZeta += 2.0 * ComputeSmoothBendZeta(bendR / dI, s.ArcSweepDeg > 1.0 ? s.ArcSweepDeg : 45.0);
                    }
                    MarkRange(slotCovered, s.StartPrimitiveIndex, s.EndPrimitiveIndex);
                }
            }

            // 3. Оставшиеся прямые и обычные отводы (формула ADSK: 2πR·α/360°).
            for (var p = 0; p < prims.Count; p++)
            {
                if (slotCovered[p]) continue;
                var prim = prims[p];
                if (prim is FhLineSegment)
                {
                    straightMm += prim.LengthMm;
                }
                else if (prim is FhCircularArc arc)
                {
                    var sweepDeg = System.Math.Abs(arc.SweepAngleRad) * (180.0 / System.Math.PI);
                    var bendR = arc.RadiusMm > 1.0 ? arc.RadiusMm : defaultBendRadiusMm;
                    elbowsMm += 2.0 * System.Math.PI * bendR * (sweepDeg / 360.0);
                    if (sweepDeg >= 5.0)
                    {
                        elbowCount++;
                        sumZeta += ComputeSmoothBendZeta(bendR / dI, sweepDeg);
                    }
                }
            }
        }

        // 4. Вертикальные переходы между уровнями ΔZ: при наличии готового 3D-профиля DualElbow3d
        // из ядра v3.2 считаем напрямую по нему (1-в-1 с preview_sanitize.rs), без дублирующего декомпозитора.
        for (var t = 0; t < circuit.Transitions.Count; t++)
        {
            var tr = circuit.Transitions[t];
            if (tr.DualElbow3d is { } de && de.BendRadiusMm > 1.0 && de.ElbowAngleDeg >= 5.0)
            {
                var thetaRad = de.ElbowAngleDeg * (System.Math.PI / 180.0);
                var tangentRunMm = de.BendRadiusMm * System.Math.Tan(thetaRad * 0.5);
                var pad1 = System.Math.Max(0.0, de.FirstApexOffsetMm - tangentRunMm);
                var pad2 = System.Math.Max(0.0, (de.HorizontalRunMm - de.SecondApexOffsetMm) - tangentRunMm);
                straightMm += pad1 + pad2 + de.StraightPipeMm;
                elbowsMm += 2.0 * (2.0 * System.Math.PI * de.BendRadiusMm * (de.ElbowAngleDeg / 360.0));
                elbowCount += 2;
                sumZeta += 2.0 * ComputeSmoothBendZeta(de.BendRadiusMm / dI, de.ElbowAngleDeg);
                continue;
            }

            var s = tr.Slot;
            var decomp = FloorHeatingSBendDecomposer.TryDecompose(s.AxialLengthMm, s.LateralOffsetMm, targetDualRadiusMm);
            if (decomp is not null)
            {
                straightMm += 2.0 * decomp.LeadStraightMm + decomp.ClearBridgeLengthMm;
                elbowsMm += 2.0 * (2.0 * System.Math.PI * decomp.BendRadiusMm * (decomp.TurnAngleDeg / 360.0));
                elbowCount += 2;
                sumZeta += 2.0 * ComputeSmoothBendZeta(decomp.BendRadiusMm / dI, decomp.TurnAngleDeg);
            }
            else
            {
                straightMm += s.AnalyticalLengthMm;
                var bendR = s.BendRadiusMm > 1.0 ? s.BendRadiusMm : targetDualRadiusMm;
                sumZeta += 2.0 * ComputeSmoothBendZeta(bendR / dI, s.ArcSweepDeg > 1.0 ? s.ArcSweepDeg : 60.0);
            }
        }

        return (
            straightMm / 1000.0,
            elbowsMm / 1000.0,
            uTurnsMm / 1000.0,
            0.0,
            0.0,
            elbowCount,
            uTurnCount,
            0,
            0,
            sumZeta);
    }

    /// <summary>
    /// Выполняет полный гидравлический расчёт и балансировку всех контуров этажа
    /// (по данным геометрии <paramref name="plan"/> и теплотехники <paramref name="thermalByRoom"/>).
    /// При передаче <paramref name="layout"/> прокидывает телеметрию рантовых зон (<c>FM-04</c>).
    /// </summary>
    public static List<FhDetailedCircuitHydraulics> EvaluateFloor(
        FhRevitFloorPlan plan,
        FhProjectSettings settings,
        IReadOnlyDictionary<string, FhRoomThermalResult> thermalByRoom,
        FhFloorLayoutResult? layout = null)
    {
        var results = new List<FhDetailedCircuitHydraulics>(plan.Circuits.Count);
        if (plan.Circuits.Count == 0) return results;

        var perimByCircuit = BuildPerimeterIndex(layout);

        var dOuterMm = settings.PipeOuterDiameterMm;
        var dInnerMm = System.Math.Max(4.0, dOuterMm - 2.0 * settings.PipeWallThicknessMm);
        var defaultR = settings.BendMode == FhBendMode.Jig3d ? 3.0 * dOuterMm : 5.0 * dOuterMm;
        var collectorsById = new Dictionary<string, FhCollectorSettings>(StringComparer.OrdinalIgnoreCase);
        for (var ci = 0; ci < settings.Collectors.Count; ci++)
        {
            var cItem = settings.Collectors[ci];
            if (!string.IsNullOrWhiteSpace(cItem.CollectorId) && !collectorsById.ContainsKey(cItem.CollectorId))
                collectorsById[cItem.CollectorId] = cItem;
        }

        // Считаем число контуров на комнату (для пропорционального деления нагрузки комнаты).
        var roomCircuits = plan.Circuits
            .GroupBy(c => c.RoomId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        for (var i = 0; i < plan.Circuits.Count; i++)
        {
            var circuit = plan.Circuits[i];
            collectorsById.TryGetValue(circuit.CollectorId, out var col);
            var tSupply = col?.SupplyTempC ?? 42.0;
            var tReturn = col?.ReturnTempC ?? 35.0;
            var deltaT = System.Math.Max(1.0, tSupply - tReturn);
            var valveKv = col is not null && col.LoopValveKv > 0.05 ? col.LoopValveKv : 1.2;
            var heatCarrier = col?.HeatCarrier ?? FhHeatCarrierType.Water;

            var geom = MeasureCircuitGeometry(circuit, dInnerMm, defaultR);
            var totalLenM = geom.StraightM + geom.ElbowsM + geom.UTurnsM + geom.PlanSBendsM + geom.VertSBendsM;

            double heatWatts;
            if (thermalByRoom.TryGetValue(circuit.RoomId, out var tr))
            {
                var share = 1.0 / System.Math.Max(1, roomCircuits[circuit.RoomId]);
                if (tr.OwnLoopsDesignHeatWatts.HasValue)
                {
                    // Честная нагрузка контура: доля собственного греющего участка (за вычетом вклада транзитов
                    // и с учётом реальной площади под контуром) + потери этого контура в его внешних транзитах.
                    heatWatts = System.Math.Max(50.0, tr.OwnLoopsDesignHeatWatts.Value * share + tr.ExternalTransitLossPerLoopWatts);
                }
                else
                {
                    // Обратная совместимость для упрощённых вызовов без расчёта транзитов.
                    var baseWatts = tr.RequiredHeatWatts > 0 ? tr.RequiredHeatWatts : tr.ActualUpwardWatts;
                    heatWatts = (baseWatts + tr.DownwardLossWatts) * share;
                }
            }
            else
            {
                heatWatts = System.Math.Max(200.0, totalLenM * 10.0);
            }

            var hyd = ComputeSingle(
                circuit.CollectorId,
                circuit.RoomId,
                circuit.CircuitIndex,
                geom.StraightM,
                geom.ElbowsM,
                geom.UTurnsM,
                geom.PlanSBendsM,
                geom.VertSBendsM,
                geom.ElbowCount,
                geom.UTurnCount,
                geom.PlanSBendCount,
                geom.VertSBendCount,
                geom.SumZeta,
                heatWatts,
                0.5 * (tSupply + tReturn),
                deltaT,
                dInnerMm,
                settings.PipeRoughnessMm,
                valveKv,
                heatCarrier);

            results.Add(AttachPerimeterTelemetry(hyd, perimByCircuit));
        }

        // Балансировка по каждому коллектору отдельно: находим диктующий контур (max ΔP) и Kv преднастройки.
        var criticalByCol = results
            .GroupBy(r => r.CollectorId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(x => x.TotalPressureDropKpa), StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            collectorsById.TryGetValue(r.CollectorId, out var colForBal);
            var hc = colForBal?.HeatCarrier ?? FhHeatCarrierType.Water;
            var avgT = colForBal is not null ? 0.5 * (colForBal.SupplyTempC + colForBal.ReturnTempC) : 38.5;
            var densityFactor = hc == FhHeatCarrierType.Water
                ? 1.0
                : FloorHeatingFluidCatalog.GetProperties(hc, avgT).DensityKgM3 / 1000.0;

            var maxDp = criticalByCol[r.CollectorId];
            var extraDp = System.Math.Max(0.0, maxDp - r.TotalPressureDropKpa);
            var isCrit = extraDp < 0.05;
            var targetValveDp = r.ValvePressureDropKpa + extraDp;
            var flowM3H = r.FlowRateLpm * 0.06;
            // ΔP[кПа] = 100 · (ρ / 1000) · (Q[м³/ч] / Kv)²  ⇒  Kv = Q · sqrt((ρ / 1000) / (ΔP / 100))
            var recKv = targetValveDp > 0.01 ? flowM3H * System.Math.Sqrt(densityFactor / (targetValveDp / 100.0)) : 0.0;

            results[i] = r with
            {
                IsCriticalCircuit = isCrit,
                BalancingDropKpa = System.Math.Round(extraDp, 2),
                RecommendedKv = System.Math.Round(recKv, 3)
            };
        }

        return results;
    }

    /// <summary>
    /// Выполняет 100% точный гидравлический расчёт и балансировку контуров этажа по бесплатным
    /// скалярным сводкам <see cref="FhFloorLayoutResult.CircuitSpecSummaries"/> без обращения к <c>RevitFloorPlan</c>.
    /// Позволяет рассчитывать ΔP, расходы, скорости, преднастройку Kv и спецификацию труб/фитингов в бесплатном превью.
    /// </summary>
    public static List<FhDetailedCircuitHydraulics> EvaluateFloorPreview(
        FhFloorLayoutResult layout,
        FhProjectSettings settings,
        IReadOnlyDictionary<string, FhRoomThermalResult> thermalByRoom)
    {
        var summaries = layout.CircuitSpecSummaries;
        if (summaries is null || summaries.Count == 0)
            return new List<FhDetailedCircuitHydraulics>();

        var results = new List<FhDetailedCircuitHydraulics>(summaries.Count);
        var dOuterMm = settings.PipeOuterDiameterMm;
        var dInnerMm = System.Math.Max(4.0, dOuterMm - 2.0 * settings.PipeWallThicknessMm);
        var collectorsById = new Dictionary<string, FhCollectorSettings>(StringComparer.OrdinalIgnoreCase);
        for (var ci = 0; ci < settings.Collectors.Count; ci++)
        {
            var cItem = settings.Collectors[ci];
            if (!string.IsNullOrWhiteSpace(cItem.CollectorId) && !collectorsById.ContainsKey(cItem.CollectorId))
                collectorsById[cItem.CollectorId] = cItem;
        }

        var roomCircuits = summaries
            .GroupBy(c => c.RoomId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        // Индексируем телеметрию рантовых зон (EN 1264-3) из layout.Rooms[r].Circuits[c].
        var perimByCircuit = BuildPerimeterIndex(layout);

        for (var i = 0; i < summaries.Count; i++)
        {
            var s = summaries[i];
            collectorsById.TryGetValue(s.CollectorId, out var col);
            var tSupply = col?.SupplyTempC ?? 42.0;
            var tReturn = col?.ReturnTempC ?? 35.0;
            var deltaT = System.Math.Max(1.0, tSupply - tReturn);
            var valveKv = col is not null && col.LoopValveKv > 0.05 ? col.LoopValveKv : 1.2;
            var heatCarrier = col?.HeatCarrier ?? FhHeatCarrierType.Water;

            // Восстанавливаем точную Σζ по сгруппированным радиусам и угловым множителям из ядра.
            var sumZeta = 0.0;
            if (s.BendTerms is not null)
            {
                for (var b = 0; b < s.BendTerms.Count; b++)
                {
                    var term = s.BendTerms[b];
                    var ratio = System.Math.Max(1.0, term.BendRadiusMm / dInnerMm);
                    var zeta90 = 0.13 + 0.34 / System.Math.Pow(ratio, 0.95);
                    sumZeta += zeta90 * term.AngleFactorSum;
                }
            }

            var straightM = s.StraightLengthMm / 1000.0;
            var elbowsM = s.ElbowsLengthMm / 1000.0;
            var uTurnsM = s.UTurnsLengthMm / 1000.0;
            var totalLenM = straightM + elbowsM + uTurnsM;

            double heatWatts;
            if (thermalByRoom.TryGetValue(s.RoomId, out var tr))
            {
                var share = 1.0 / System.Math.Max(1, roomCircuits[s.RoomId]);
                if (tr.OwnLoopsDesignHeatWatts.HasValue)
                {
                    heatWatts = System.Math.Max(50.0, tr.OwnLoopsDesignHeatWatts.Value * share + tr.ExternalTransitLossPerLoopWatts);
                }
                else
                {
                    var baseWatts = tr.RequiredHeatWatts > 0 ? tr.RequiredHeatWatts : tr.ActualUpwardWatts;
                    heatWatts = (baseWatts + tr.DownwardLossWatts) * share;
                }
            }
            else
            {
                heatWatts = System.Math.Max(200.0, totalLenM * 10.0);
            }

            var hyd = ComputeSingle(
                s.CollectorId,
                s.RoomId,
                s.CircuitIndex,
                straightM,
                elbowsM,
                uTurnsM,
                0.0,
                0.0,
                s.ElbowCount,
                s.UTurnCount,
                0,
                0,
                sumZeta,
                heatWatts,
                0.5 * (tSupply + tReturn),
                deltaT,
                dInnerMm,
                settings.PipeRoughnessMm,
                valveKv,
                heatCarrier);

            results.Add(AttachPerimeterTelemetry(hyd, perimByCircuit));
        }

        // Балансировка по каждому коллектору отдельно: находим диктующий контур (max ΔP) и Kv преднастройки.
        var criticalByCol = results
            .GroupBy(r => r.CollectorId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(x => x.TotalPressureDropKpa), StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            collectorsById.TryGetValue(r.CollectorId, out var colForBal);
            var hc = colForBal?.HeatCarrier ?? FhHeatCarrierType.Water;
            var avgT = colForBal is not null ? 0.5 * (colForBal.SupplyTempC + colForBal.ReturnTempC) : 38.5;
            var densityFactor = hc == FhHeatCarrierType.Water
                ? 1.0
                : FloorHeatingFluidCatalog.GetProperties(hc, avgT).DensityKgM3 / 1000.0;

            var maxDp = criticalByCol[r.CollectorId];
            var extraDp = System.Math.Max(0.0, maxDp - r.TotalPressureDropKpa);
            var isCrit = extraDp < 0.05;
            var targetValveDp = r.ValvePressureDropKpa + extraDp;
            var flowM3H = r.FlowRateLpm * 0.06;
            var recKv = targetValveDp > 0.01 ? flowM3H * System.Math.Sqrt(densityFactor / (targetValveDp / 100.0)) : 0.0;

            results[i] = r with
            {
                IsCriticalCircuit = isCrit,
                BalancingDropKpa = System.Math.Round(extraDp, 2),
                RecommendedKv = System.Math.Round(recKv, 3)
            };
        }

        return results;
    }

    /// <inheritdoc />
    public IReadOnlyList<FhCircuitPhysicsResult> Evaluate(IReadOnlyList<FhCircuitPhysicsInput> circuits)
    {
        var list = new List<FhCircuitPhysicsResult>(circuits.Count);
        for (var i = 0; i < circuits.Count; i++)
        {
            var c = circuits[i];
            var dInnerMm = c.PipeOuterDiameterMm >= 19.0 ? c.PipeOuterDiameterMm - 5.6 : System.Math.Max(8.0, c.PipeOuterDiameterMm - 4.4);
            var bendR = 5.0 * c.PipeOuterDiameterMm;
            var sumZeta =
                c.Elbow90Count * ComputeSmoothBendZeta(bendR / dInnerMm, 90.0) +
                c.UTurnCount * ComputeSmoothBendZeta(bendR / dInnerMm, 180.0) +
                (c.SBendCount + c.VerticalTransitionCount) * 2.0 * ComputeSmoothBendZeta(System.Math.Max(17.5, bendR * 0.5) / dInnerMm, 90.0);

            var d = ComputeSingle(
                c.CollectorId, c.RoomId, c.CircuitIndex,
                c.TotalLengthMm / 1000.0, 0, 0, 0, 0,
                c.Elbow90Count, c.UTurnCount, c.SBendCount, c.VerticalTransitionCount,
                sumZeta, System.Math.Max(100.0, c.RoomHeatLossWatts),
                38.5, 7.0, dInnerMm, 0.007, 1.2);
            list.Add(new FhCircuitPhysicsResult(d.CollectorId, d.RoomId, d.CircuitIndex, d.FlowRateLpm, d.TotalPressureDropKpa, d.VelocityMs, d.RecommendedKv));
        }
        return list;
    }

    private static Dictionary<(string RoomId, int CircuitIndex), FhCircuitLayout> BuildPerimeterIndex(FhFloorLayoutResult? layout)
    {
        var map = new Dictionary<(string RoomId, int CircuitIndex), FhCircuitLayout>();
        if (layout?.Rooms is null) return map;
        for (var r = 0; r < layout.Rooms.Count; r++)
        {
            var rm = layout.Rooms[r];
            for (var c = 0; c < rm.Circuits.Count; c++)
            {
                var cir = rm.Circuits[c];
                map[(rm.RoomId, cir.CircuitIndex)] = cir;
            }
        }
        return map;
    }

    private static FhDetailedCircuitHydraulics AttachPerimeterTelemetry(
        FhDetailedCircuitHydraulics hyd,
        Dictionary<(string RoomId, int CircuitIndex), FhCircuitLayout> perimByCircuit)
    {
        if (!perimByCircuit.TryGetValue((hyd.RoomId, hyd.CircuitIndex), out var cirLayout))
            return hyd;

        var hasPerim = cirLayout.PerimeterZoneLengthMm.HasValue || cirLayout.PerimeterZoneAreaM2.HasValue;
        var eqHydM = cirLayout.EquivalentHydraulicLengthMm > 1e-3
            ? System.Math.Round(cirLayout.EquivalentHydraulicLengthMm / 1000.0, 2)
            : (double?)null;

        if (!hasPerim && !eqHydM.HasValue)
            return hyd;

        return hyd with
        {
            EquivalentHydraulicLengthM = eqHydM,
            PerimeterZoneLengthM = cirLayout.PerimeterZoneLengthMm.HasValue
                ? System.Math.Round(cirLayout.PerimeterZoneLengthMm.Value / 1000.0, 2)
                : null,
            PerimeterZoneAreaM2 = cirLayout.PerimeterZoneAreaM2.HasValue
                ? System.Math.Round(cirLayout.PerimeterZoneAreaM2.Value, 2)
                : null,
            CoreZoneLengthM = cirLayout.CoreZoneLengthMm.HasValue
                ? System.Math.Round(cirLayout.CoreZoneLengthMm.Value / 1000.0, 2)
                : null,
            CoreZoneAreaM2 = cirLayout.CoreZoneAreaM2.HasValue
                ? System.Math.Round(cirLayout.CoreZoneAreaM2.Value, 2)
                : null
        };
    }

    private static FhDetailedCircuitHydraulics ComputeSingle(
        string collectorId,
        string roomId,
        int circuitIndex,
        double straightM,
        double elbowsM,
        double uTurnsM,
        double planSBendsM,
        double vertSBendsM,
        int elbowCount,
        int uTurnCount,
        int planSBendCount,
        int vertSBendCount,
        double sumZeta,
        double heatWatts,
        double avgTempC,
        double deltaTC,
        double dInnerMm,
        double roughnessMm,
        double valveKv,
        FhHeatCarrierType heatCarrier = FhHeatCarrierType.Water)
    {
        var fluid = FloorHeatingFluidCatalog.GetProperties(heatCarrier, avgTempC);
        var rho = fluid.DensityKgM3;
        var cp = fluid.SpecificHeatJPerKgK;
        var nu = fluid.KinematicViscosityM2S;
        var totalLenM = straightM + elbowsM + uTurnsM + planSBendsM + vertSBendsM;
        var massFlowKgS = System.Math.Max(0.0, heatWatts) / (cp * System.Math.Max(0.5, deltaTC));
        var massFlowKgH = massFlowKgS * 3600.0;
        var volFlowM3S = massFlowKgS / rho;
        var volFlowM3H = volFlowM3S * 3600.0;
        var flowLpm = volFlowM3S * 60_000.0;

        var dInnerM = dInnerMm / 1000.0;
        var areaM2 = System.Math.PI * dInnerM * dInnerM * 0.25;
        var velocity = areaM2 > 1e-10 ? volFlowM3S / areaM2 : 0.0;
        var re = velocity * dInnerM / nu;
        var (lambda, regime) = ComputeFrictionFactor(re, roughnessMm, dInnerMm);

        var dynHeadPa = 0.5 * rho * velocity * velocity;
        var rPaPerM = dInnerM > 1e-6 ? lambda * (1.0 / dInnerM) * dynHeadPa : 0.0;
        var linearKpa = (rPaPerM * totalLenM) / 1000.0;
        var localKpa = (sumZeta * dynHeadPa) / 1000.0;
        // ΔP_клап[кПа] = 100 · (ρ / 1000) · (Q[м³/ч] / Kv)² (для воды ρ/1000 ≈ 1.0 сохраняет эталонный расчёт Valtec).
        var densityFactor = heatCarrier == FhHeatCarrierType.Water ? 1.0 : rho / 1000.0;
        var valveKpa = valveKv > 0.01 ? 100.0 * densityFactor * System.Math.Pow(volFlowM3H / valveKv, 2.0) : 0.0;
        var totalKpa = linearKpa + localKpa + valveKpa;

        return new FhDetailedCircuitHydraulics
        {
            CollectorId = collectorId,
            RoomId = roomId,
            CircuitIndex = circuitIndex,
            StraightPipeLengthM = System.Math.Round(straightM, 2),
            ElbowsLengthM = System.Math.Round(elbowsM, 2),
            UTurnsLengthM = System.Math.Round(uTurnsM, 2),
            SBendsLengthM = System.Math.Round(planSBendsM, 2),
            VerticalSBendsLengthM = System.Math.Round(vertSBendsM, 2),
            TotalLengthM = System.Math.Round(totalLenM, 2),
            ElbowCount = elbowCount,
            UTurnCount = uTurnCount,
            PlanSBendCount = planSBendCount,
            VerticalSBendCount = vertSBendCount,
            HeatLoadWatts = System.Math.Round(heatWatts, 1),
            DeltaTC = System.Math.Round(deltaTC, 1),
            MassFlowKgH = System.Math.Round(massFlowKgH, 1),
            FlowRateLpm = System.Math.Round(flowLpm, 2),
            VelocityMs = System.Math.Round(velocity, 3),
            Reynolds = System.Math.Round(re, 0),
            FlowRegime = regime,
            FrictionFactor = System.Math.Round(lambda, 4),
            LinearLossPaPerM = System.Math.Round(rPaPerM, 1),
            LinearPressureDropKpa = System.Math.Round(linearKpa, 2),
            SumZeta = System.Math.Round(sumZeta, 2),
            LocalPressureDropKpa = System.Math.Round(localKpa, 2),
            ValvePressureDropKpa = System.Math.Round(valveKpa, 2),
            TotalPressureDropKpa = System.Math.Round(totalKpa, 2),
            RecommendedKv = System.Math.Round(valveKv, 3),
            VelocityWarning = velocity > RecommendedMaxVelocityMs
        };
    }

    private static void MarkRange(bool[] covered, int start, int end)
    {
        if (start < 0 || end < 0 || covered.Length == 0) return;
        var lo = System.Math.Max(0, start);
        var hi = System.Math.Min(covered.Length - 1, end);
        for (var i = lo; i <= hi; i++) covered[i] = true;
    }
}
