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
public sealed class FloorHeatingHydraulicsEngine : IFloorHeatingPhysicsCalculator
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

        // 4. Вертикальные переходы между уровнями ΔZ: всегда строятся через 2 штатных 3D-отвода + наклонную трубу.
        for (var t = 0; t < circuit.Transitions.Count; t++)
        {
            var s = circuit.Transitions[t].Slot;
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

    /// <summary>
    /// Коэффициент местного сопротивления ζ плавного отвода по отношению <c>R / d_i</c> и углу поворота <c>α</c>
    /// (аппроксимация Идельчика для гладких пластиковых труб PEX без резкого уступа).
    /// </summary>
    public static double ComputeSmoothBendZeta(double rOverDi, double sweepDeg)
    {
        var angleFactor = System.Math.Max(0.0, System.Math.Min(2.5, sweepDeg / 90.0));
        var ratio = System.Math.Max(1.0, rOverDi);
        // Для PEX 16×2.2 (d_i = 11.6): при R=80 (R/d_i≈6.9) ζ_90 ≈ 0.16; при R=50 (R/d_i≈4.3) ζ_90 ≈ 0.21; при R=17.5 (R/d_i≈1.5) ζ_90 ≈ 0.36.
        var zeta90 = 0.13 + 0.34 / System.Math.Pow(ratio, 0.95);
        return zeta90 * angleFactor;
    }

    /// <summary>Расчёт физических свойств воды при средней температуре 5…90 °C (ρ [кг/м³], c_p [Дж/(кг·К)], ν [м²/с]).</summary>
    public static (double DensityKgM3, double SpecificHeatJPerKgK, double KinematicViscosityM2S) GetWaterProperties(double tempC)
    {
        var t = System.Math.Max(5.0, System.Math.Min(90.0, tempC));
        var rho = 1000.0 - 0.0178 * System.Math.Pow(t - 4.0, 1.7);
        var cp = 4187.0 - 0.55 * (t - 20.0) + 0.008 * System.Math.Pow(t - 20.0, 2.0);
        // Формула Пуазейля для динамической вязкости воды (точность ~1% в диапазоне 5..90 °C).
        var mu = 0.00178 / (1.0 + 0.0337 * t + 0.000221 * t * t);
        var nu = mu / rho;
        return (rho, cp, nu);
    }

    /// <summary>Коэффициент трения Дарси λ по режиму течения (ламинарный / переходный / Colebrook–White).</summary>
    public static (double Lambda, string Regime) ComputeFrictionFactor(double re, double roughnessMm, double innerDiaMm)
    {
        if (re <= 1.0) return (0.0, "Нет потока");
        if (re < 2320.0) return (64.0 / re, "Ламинарный");

        var relRough = System.Math.Max(0.0, roughnessMm / System.Math.Max(1.0, innerDiaMm));
        var lamTurb = SolveColebrookWhite(re, relRough);
        if (re >= 4000.0) return (lamTurb, "Турбулентный");

        // Плавная линейная сшивка в переходной зоне Re ∈ [2320; 4000].
        var lamLam = 64.0 / 2320.0;
        var lam4000 = SolveColebrookWhite(4000.0, relRough);
        var w = (re - 2320.0) / (4000.0 - 2320.0);
        return (lamLam + (lam4000 - lamLam) * w, "Переходный");
    }

    private static double SolveColebrookWhite(double re, double relRough)
    {
        // Начальное приближение Swamee–Jain.
        var logArg = relRough / 3.7 + 5.74 / System.Math.Pow(re, 0.9);
        var denom = -2.0 * System.Math.Log10(logArg);
        var lam = 1.0 / (denom * denom);
        for (var i = 0; i < 6; i++)
        {
            var invSqrt = -2.0 * System.Math.Log10(relRough / 3.7 + 2.51 / (re * System.Math.Sqrt(lam)));
            lam = 1.0 / (invSqrt * invSqrt);
        }
        return lam;
    }

    /// <summary>
    /// Оценивает максимальную допустимую полную длину одной петли (мм), при которой потери давления
    /// (линейные по полной длине + типовые местные <c>Σζ ≈ 7</c> + клапан <c>Kv</c>) не превышают <paramref name="maxDropKpa"/>.
    /// Если задан <paramref name="estimatedTransitLengthM"/>, тепловая нагрузка считается только по греющей части
    /// внутри помещения (<c>L_полная − L_транзит</c>), а гидравлические потери — по полной длине трубы.
    /// </summary>
    public static double EstimateMaxLoopLengthMmByPressureDrop(
        double maxDropKpa,
        double specificHeatLoadWPerM2,
        double pitchMm,
        double pipeOuterDiameterMm,
        double pipeWallThicknessMm,
        double roughnessMm,
        double supplyTempC,
        double returnTempC,
        double valveKv,
        double downwardLossFactor = 1.05,
        double minLengthMm = 40_000.0,
        double maxLengthMm = 200_000.0,
        double estimatedTransitLengthM = 0.0,
        FhHeatCarrierType heatCarrier = FhHeatCarrierType.Water)
    {
        if (maxDropKpa <= 1.0 || specificHeatLoadWPerM2 <= 1.0 || pitchMm <= 20.0)
            return maxLengthMm;

        var dInnerMm = System.Math.Max(4.0, pipeOuterDiameterMm - 2.0 * pipeWallThicknessMm);
        var avgTempC = 0.5 * (supplyTempC + returnTempC);
        var deltaTC = System.Math.Max(1.0, supplyTempC - returnTempC);
        var pitchM = pitchMm / 1000.0;
        var kv = valveKv > 0.05 ? valveKv : 1.2;
        var transitM = System.Math.Max(0.0, estimatedTransitLengthM);

        // Бинарный поиск L ∈ [minLengthMm, maxLengthMm] по тому же ComputeSingle (единый источник формул).
        var loM = minLengthMm / 1000.0;
        var hiM = maxLengthMm / 1000.0;
        for (var iter = 0; iter < 28; iter++)
        {
            var midM = 0.5 * (loM + hiM);
            // Греющий участок внутри помещения — без холодных/транзитных подводок от коллектора.
            var heatedM = System.Math.Max(System.Math.Min(midM, 10.0), midM - transitM);
            var loopWatts = heatedM * pitchM * specificHeatLoadWPerM2 * downwardLossFactor;
            var res = ComputeSingle(
                "C1", string.Empty, 0,
                midM, 0.0, 0.0, 0.0, 0.0,
                0, 0, 0, 0,
                sumZeta: 7.0,
                heatWatts: loopWatts,
                avgTempC: avgTempC,
                deltaTC: deltaTC,
                dInnerMm: dInnerMm,
                roughnessMm: roughnessMm,
                valveKv: kv,
                heatCarrier: heatCarrier);
            if (res.TotalPressureDropKpa <= maxDropKpa)
                loM = midM;
            else
                hiM = midM;
        }
        return System.Math.Round(loM * 1000.0, 0);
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
        if (!perimByCircuit.TryGetValue((hyd.RoomId, hyd.CircuitIndex), out var cirLayout) ||
            (!cirLayout.PerimeterZoneLengthMm.HasValue && !cirLayout.PerimeterZoneAreaM2.HasValue))
            return hyd;

        return hyd with
        {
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

    /// <summary>
    /// Вычисляет готовые эквивалентные длины отводов (45° / 90°) и U-калача (180°) в миллиметрах (<c>Q8</c>)
    /// по единой формуле Идельчика и Colebrook–White для текущего диаметра трубы, режима гибки
    /// и индивидуального теплоносителя коллектора (включая водные растворы гликолей 30–50 %).
    /// Ориентиры для воды 38.5 °C при <c>v = 0.40 м/с</c>:
    /// PEX 16×2.2 Manual5d → 30 / 61 / 122 мм, Jig3d → 36 / 72 / 144 мм;
    /// PEX 20×2.8 Manual5d → 40 / 80 / 160 мм, Jig3d → 47 / 95 / 190 мм.
    /// </summary>
    public static (double Elbow45Mm, double Elbow90Mm, double UTurn180Mm) ComputeFittingEquivalentLengthsMm(
        double pipeOuterDiameterMm,
        double pipeWallThicknessMm,
        double roughnessMm,
        FhBendMode bendMode,
        double? customMinBendRadiusMm = null,
        FhHeatCarrierType heatCarrier = FhHeatCarrierType.Water,
        double avgTempC = 38.5,
        double typicalVelocityMs = 0.40)
    {
        var dOuterMm = System.Math.Max(8.0, pipeOuterDiameterMm);
        var dInnerMm = System.Math.Max(4.0, dOuterMm - 2.0 * pipeWallThicknessMm);
        var bendRadiusMm = bendMode switch
        {
            FhBendMode.Jig3d => 3.0 * dOuterMm,
            FhBendMode.Custom when customMinBendRadiusMm is > 1.0 => customMinBendRadiusMm.Value,
            _ => 5.0 * dOuterMm
        };

        var fluid = FloorHeatingFluidCatalog.GetProperties(heatCarrier, avgTempC);
        var v = System.Math.Max(0.05, typicalVelocityMs);
        var dInnerM = dInnerMm / 1000.0;
        var re = v * dInnerM / fluid.KinematicViscosityM2S;
        var (lambda, _) = ComputeFrictionFactor(re, roughnessMm, dInnerMm);
        if (lambda <= 1e-6)
            lambda = 0.035;

        var dOverLambdaMm = dInnerMm / lambda;
        var rOverDi = bendRadiusMm / dInnerMm;
        var eq45 = System.Math.Round(ComputeSmoothBendZeta(rOverDi, 45.0) * dOverLambdaMm, 1);
        var eq90 = System.Math.Round(ComputeSmoothBendZeta(rOverDi, 90.0) * dOverLambdaMm, 1);
        var eq180 = System.Math.Round(ComputeSmoothBendZeta(rOverDi, 180.0) * dOverLambdaMm, 1);
        return (eq45, eq90, eq180);
    }

    private static void MarkRange(bool[] covered, int start, int end)
    {
        if (start < 0 || end < 0 || covered.Length == 0) return;
        var lo = System.Math.Max(0, start);
        var hi = System.Math.Min(covered.Length - 1, end);
        for (var i = lo; i <= hi; i++) covered[i] = true;
    }
}
