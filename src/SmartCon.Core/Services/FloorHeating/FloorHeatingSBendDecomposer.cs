using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Результат аналитического разложения S-образного смещения (<see cref="FhSBendSlot"/> или вертикального
/// перехода <see cref="FhRevitFloorTransition"/>) на два штатных отвода и прямую наклонную трубу между ними.
/// </summary>
/// <param name="Apex1AxialMm">Смещение 1-го апекса от <c>PortIn</c> вдоль <c>ForwardDir</c>, мм.</param>
/// <param name="Apex2AxialMm">Смещение 2-го апекса от <c>PortIn</c> вдоль <c>ForwardDir</c>, мм.</param>
/// <param name="BendRadiusMm">Целевой осевой радиус гиба каждого из двух отводов, мм.</param>
/// <param name="TurnAngleDeg">Угол каждого из двух отводов, градусы (строго в <c>[12°, 88°]</c>).</param>
/// <param name="ClearBridgeLengthMm">Чистая длина прямой наклонной трубы между торцами отводов, мм.</param>
/// <param name="ApexBridgeLengthMm">Межапексная длина наклонной трубы (<c>|Q2 - Q1|</c>), мм.</param>
/// <param name="TangentCutbackMm">Вынос отвода от апекса до торца (<c>R · tan(θ / 2)</c>), мм.</param>
/// <param name="LeadStraightMm">Длина прямых подходных участков до/после связки при зажиме малого угла, мм.</param>
public sealed record FhDualElbowDecomposition(
    double Apex1AxialMm,
    double Apex2AxialMm,
    double BendRadiusMm,
    double TurnAngleDeg,
    double ClearBridgeLengthMm,
    double ApexBridgeLengthMm,
    double TangentCutbackMm,
    double LeadStraightMm);

/// <summary>
/// Чистый геометрический решатель, заменяющий S-утку (<c>ADSK_Пресс-фитинг ПЭ_S-утка.rfa</c>)
/// на жёсткую сборку <c>Pipe → Elbow(θ, R) → Pipe(d) → Elbow(θ, R) → Pipe</c>
/// с сохранением точных входного и выходного портов (<c>PortIn</c> / <c>PortOut</c>).
/// Применим одинаково для горизонтальных (в плане XY) и вертикальных (в плоскости <c>Forward × Z</c>) смещений.
/// </summary>
public static class FloorHeatingSBendDecomposer
{
    /// <summary>
    /// Минимально допустимый угол отвода для стабильной работы <c>NewElbowFitting</c> и ADSK-отвода в Revit (градусы).
    /// Подтверждено интеграционным тестом Revit 2025: на углах &lt; 5° Revit отклоняет <c>NewElbowFitting</c>.
    /// </summary>
    public const double MinElbowAngleDeg = 12.0;

    /// <summary>Целевой минимальный угол при укорочении длинного прогона (градусы).</summary>
    public const double ClampedSmallAngleDeg = 15.0;

    /// <summary>Максимально допустимый угол отвода в S-связке (градусы; с запасом от предела Revit 95°).</summary>
    public const double MaxElbowAngleDeg = 88.0;

    /// <summary>Минимально допустимый радиус гиба отвода при компактном смещении (мм).</summary>
    public const double MinBendRadiusMm = 22.0;

    /// <summary>Абсолютный минимум чистой прямой трубы между торцами двух отводов (мм; тех. предел Revit 2.54 мм).</summary>
    public const double HardMinBridgeLengthMm = 6.0;

    /// <summary>
    /// Вычисляет целевой радиус гиба трубы PEX по её наружному диаметру (<c>5 · D_н</c>, не менее 80 мм).
    /// </summary>
    public static double ResolveTargetRadiusMm(FhBuildOptions options)
    {
        if (options is null) throw new ArgumentNullException(nameof(options));
        if (options.DualElbowTargetRadiusMm > 10.0)
            return options.DualElbowTargetRadiusMm;
        return System.Math.Max(80.0, options.PipeDiameterMm * 5.0);
    }

    /// <summary>
    /// Раскладывает параллельное смещение длиной <paramref name="axialLengthMm"/> вдоль оси и
    /// поперечным сдвигом <paramref name="lateralOffsetMm"/> на два штатных отвода и прямую трубу между ними.
    /// </summary>
    /// <param name="axialLengthMm">Продольная длина слота <c>L</c> между <c>PortIn</c> и <c>PortOut</c>, мм.</param>
    /// <param name="lateralOffsetMm">Поперечное смещение <c>H</c> (или <c>B</c>) между осями, мм.</param>
    /// <param name="targetRadiusMm">Предпочтительный радиус гиба отводов <c>R_target</c> (обычно 80 мм для Ø16, 100 мм для Ø20).</param>
    /// <param name="preferredBridgeMm">Предпочтительная минимальная чистая длина прямой вставки между отводами (обычно 20 мм).</param>
    /// <returns>Точные параметры разложения либо <c>null</c>, если вписать два отвода в габарит невозможно.</returns>
    public static FhDualElbowDecomposition? TryDecompose(
        double axialLengthMm,
        double lateralOffsetMm,
        double targetRadiusMm = 80.0,
        double preferredBridgeMm = 20.0)
    {
        if (!(axialLengthMm > 1.0) || !(lateralOffsetMm > 1.0) || !(targetRadiusMm > 10.0))
            return null;

        var prefD = System.Math.Max(preferredBridgeMm, HardMinBridgeLengthMm);

        // Ветка 1: в габарит (L, H) помещается целевой радиус R_target с чистой прямой вставкой d >= prefD.
        // Из геометрии касательных: L = 2*R*sin(θ) + d*cos(θ), H = 2*R*(1 - cos(θ)) + d*sin(θ)
        // ⇒ L² + H² = 4*R*H + d² ⇒ d = sqrt(L² + H² - 4*R*H), tan(θ/2) = H / (L + d).
        var disc = axialLengthMm * axialLengthMm + lateralOffsetMm * lateralOffsetMm - 4.0 * targetRadiusMm * lateralOffsetMm;
        if (disc >= prefD * prefD)
        {
            var d = System.Math.Sqrt(disc);
            var thetaRad = 2.0 * System.Math.Atan2(lateralOffsetMm, axialLengthMm + d);
            var thetaDeg = thetaRad * (180.0 / System.Math.PI);
            var leadMm = 0.0;

            // Защита от малого угла (< MinElbowAngleDeg, на котором Revit/ADSK NewElbowFitting отказывает):
            // сжимаем активную длину L_eff внутри L до безопасного угла (15° или 12°) и добавляем симметричные прямые подходы leadMm.
            if (thetaDeg < MinElbowAngleDeg)
            {
                var clampAngles = new[] { ClampedSmallAngleDeg, MinElbowAngleDeg };
                var minClampBridge = System.Math.Min(prefD, 12.0);
                for (var ca = 0; ca < clampAngles.Length; ca++)
                {
                    var deg = clampAngles[ca];
                    var clampedRad = deg * (System.Math.PI / 180.0);
                    var sinC = System.Math.Sin(clampedRad);
                    var cosC = System.Math.Cos(clampedRad);
                    var dClamped = (lateralOffsetMm - 2.0 * targetRadiusMm * (1.0 - cosC)) / sinC;
                    if (dClamped >= minClampBridge)
                    {
                        var effL = 2.0 * targetRadiusMm * sinC + dClamped * cosC;
                        if (effL > 1.0 && effL <= axialLengthMm + 1e-6)
                        {
                            leadMm = System.Math.Max(0.0, (axialLengthMm - effL) * 0.5);
                            d = dClamped;
                            thetaRad = clampedRad;
                            thetaDeg = deg;
                            break;
                        }
                    }
                }
            }

            if (TryBuildResult(axialLengthMm, lateralOffsetMm, targetRadiusMm, thetaRad, d, leadMm, out var resTarget))
                return resTarget;
        }

        // Ветка 2: компактный слот (например, SmoothMinRadius L = sqrt(4*R*H - H²), где disc ≈ 0).
        // Фиксируем чистую прямую вставку d (20 → 15 → 12 → 8 → 6 мм) и решаем точный радиус:
        // R = (L² - d² + H²) / (4*H), tan(θ/2) = H / (L + d).
        var bridgeCandidates = new[]
        {
            prefD,
            System.Math.Min(prefD, 15.0),
            System.Math.Min(prefD, 12.0),
            8.0,
            HardMinBridgeLengthMm
        };

        for (var i = 0; i < bridgeCandidates.Length; i++)
        {
            var d = bridgeCandidates[i];
            if (d < HardMinBridgeLengthMm)
                continue;
            if (i > 0 && System.Math.Abs(d - bridgeCandidates[i - 1]) < 0.1)
                continue;

            var r = (axialLengthMm * axialLengthMm - d * d + lateralOffsetMm * lateralOffsetMm) / (4.0 * lateralOffsetMm);
            if (r < MinBendRadiusMm)
                continue;

            var thetaRad = 2.0 * System.Math.Atan2(lateralOffsetMm, axialLengthMm + d);
            if (TryBuildResult(axialLengthMm, lateralOffsetMm, r, thetaRad, d, leadMm: 0.0, out var resCompact))
                return resCompact;
        }

        return null;
    }

    /// <summary>
    /// Валидирует вычисленные параметры (радиус, угол, вынос касательных и остаток прямой трубы)
    /// и собирает итоговый объект <see cref="FhDualElbowDecomposition"/>.
    /// </summary>
    private static bool TryBuildResult(
        double axialLengthMm,
        double lateralOffsetMm,
        double radiusMm,
        double thetaRad,
        double clearBridgeMm,
        double leadMm,
        out FhDualElbowDecomposition result)
    {
        result = null!;
        if (double.IsNaN(radiusMm) || double.IsInfinity(radiusMm) || radiusMm < MinBendRadiusMm)
            return false;

        var thetaDeg = thetaRad * (180.0 / System.Math.PI);
        if (thetaDeg < MinElbowAngleDeg || thetaDeg > MaxElbowAngleDeg)
            return false;

        var cutbackMm = radiusMm * System.Math.Tan(thetaRad * 0.5);
        if (!(cutbackMm > 0.5))
            return false;

        var apex1AxialMm = leadMm + cutbackMm;
        var apex2AxialMm = axialLengthMm - leadMm - cutbackMm;
        var dxApex = apex2AxialMm - apex1AxialMm;
        if (dxApex < -1e-3)
            return false;

        var apexBridgeMm = System.Math.Sqrt(dxApex * dxApex + lateralOffsetMm * lateralOffsetMm);
        var actualClearBridgeMm = apexBridgeMm - 2.0 * cutbackMm;
        if (actualClearBridgeMm < HardMinBridgeLengthMm - 0.1)
            return false;

        result = new FhDualElbowDecomposition(
            Apex1AxialMm: apex1AxialMm,
            Apex2AxialMm: apex2AxialMm,
            BendRadiusMm: radiusMm,
            TurnAngleDeg: thetaDeg,
            ClearBridgeLengthMm: clearBridgeMm,
            ApexBridgeLengthMm: apexBridgeMm,
            TangentCutbackMm: cutbackMm,
            LeadStraightMm: leadMm);
        return true;
    }
}
