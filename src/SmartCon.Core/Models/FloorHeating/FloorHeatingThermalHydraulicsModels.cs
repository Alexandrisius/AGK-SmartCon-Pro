namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Результат теплотехнического расчёта одного помещения (по Valtec 6.2 / 6.3 и EN 1264-3).
/// </summary>
public sealed record FhRoomThermalResult
{
    /// <summary>Ключ помещения.</summary>
    public string RoomId { get; init; } = string.Empty;

    /// <summary>Отапливаемая площадь помещения, м².</summary>
    public double AreaM2 { get; init; }

    /// <summary>Требуемые полные теплопотери помещения Q_тр, Вт.</summary>
    public double RequiredHeatWatts { get; init; }

    /// <summary>Требуемый удельный тепловой поток вверх q⁺_тр, Вт/м².</summary>
    public double RequiredSpecificWPerM2 { get; init; }

    /// <summary>Фактический удельный тепловой поток вверх q⁺ при текущей температуре коллектора, Вт/м².</summary>
    public double ActualUpwardWPerM2 { get; init; }

    /// <summary>Удельный тепловой поток вниз (потери под трубой) q⁻, Вт/м².</summary>
    public double DownwardLossWPerM2 { get; init; }

    /// <summary>Суммарная мощность вверх Q⁺ = q⁺ · A, Вт.</summary>
    public double ActualUpwardWatts { get; init; }

    /// <summary>Суммарные потери вниз Q⁻ = q⁻ · A, Вт.</summary>
    public double DownwardLossWatts { get; init; }

    /// <summary>Требуемая средняя температура теплоносителя t₀ для покрытия теплопотерь, °C.</summary>
    public double RequiredFluidAvgTempC { get; init; }

    /// <summary>Принятая средняя температура теплоносителя коллектора t_m, °C.</summary>
    public double CollectorFluidAvgTempC { get; init; }

    /// <summary>Температура стенки трубы t_c, °C.</summary>
    public double PipeWallTempC { get; init; }

    /// <summary>Температура поверхности пола над трубой (максимальная) t_п.max, °C.</summary>
    public double FloorMaxTempC { get; init; }

    /// <summary>Средняя температура поверхности пола t_п.ср, °C.</summary>
    public double FloorAvgTempC { get; init; }

    /// <summary>Температура поверхности пола между соседними трубами (минимальная) t_п.min, °C.</summary>
    public double FloorMinTempC { get; init; }

    /// <summary>Термическое сопротивление слоёв над трубой R⁺, м²·°C/Вт.</summary>
    public double ResistanceUp { get; init; }

    /// <summary>Термическое сопротивление слоёв под трубой R⁻, м²·°C/Вт.</summary>
    public double ResistanceDown { get; init; }

    /// <summary>Покрывает ли пол требуемые теплопотери при текущей температуре коллектора.</summary>
    public bool CoversHeatLoss { get; init; }

    /// <summary>Превышает ли максимальная/средняя температура пола заданный предел t_п.max.</summary>
    public bool ExceedsMaxSurfaceTemp { get; init; }

    /// <summary>Превышает ли температура поверхности пола по оси трубы предел 35 °C (СП 60.13330.2020, п. 14.18).</summary>
    public bool ExceedsPipeAxisTemp { get; init; }

    /// <summary>Фактический шаг укладки трубы, применённый в расчёте (подобранный автоматически или заданный вручную), мм.</summary>
    public double SelectedPitchMm { get; init; }

    /// <summary>Предупреждение о необходимости краевой зоны (Valtec 6.4) или выходе за область применимости.</summary>
    public string? Note { get; init; }

    /// <summary>Имеет ли помещение собственный греющий контур (<c>false</c> для проходных коридоров, греемых только транзитами).</summary>
    public bool IsHeated { get; init; } = true;

    /// <summary>Площадь пола комнаты, занятая пучками транзитов в однослойной разводке, м².</summary>
    public double TransitAreaM2 { get; init; }

    /// <summary>Эффективная площадь пола под собственными греющими контурами (<c>AreaM2 − TransitAreaM2</c>), м².</summary>
    public double EffectiveHeatedAreaM2 { get; init; }

    /// <summary>Теплоотдача проходящих через помещение транзитов вверх в это помещение, Вт.</summary>
    public double TransitHeatGainUpWatts { get; init; }

    /// <summary>Суммарная длина транзитных труб, проходящих через данное помещение, м.</summary>
    public double TransitPipeLengthInRoomM { get; init; }

    /// <summary>Расчётная температура поверхности пола над пучком транзитов, °C (0 — если транзитов нет).</summary>
    public double TransitFloorMaxTempC { get; init; }

    /// <summary>Остывание теплоносителя в подающем транзите до входа в помещение Δt_под, °C.</summary>
    public double TransitSupplyCoolingC { get; init; }

    /// <summary>Фактическая температура подачи на входе в греющий контур помещения (t₁ − Δt_под), °C.</summary>
    public double EffectiveSupplyTempC { get; init; }

    /// <summary>Суммарная фактическая теплоотдача вверх (собственный контур + проходящие транзиты), Вт.</summary>
    public double TotalActualUpwardWatts { get; init; }

    /// <summary>
    /// Расчётная тепловая нагрузка собственных контуров помещения для гидравлики (вверх + вниз), Вт.
    /// <c>null</c> — результат получен без транзитного движка (обратная совместимость упрощённых расчётов).
    /// </summary>
    public double? OwnLoopsDesignHeatWatts { get; init; }

    /// <summary>Теплопотери одного контура в его собственных внешних транзитах (подача + обратка), Вт.</summary>
    public double ExternalTransitLossPerLoopWatts { get; init; }

    /// <summary>Признак локального перегрева над пучком транзитов или перетопа помещения транзитами.</summary>
    public bool TransitOverheatWarning { get; init; }

    /// <summary>Площадь рантовой (краевой) зоны помещения A_R, м² (EN 1264-3).</summary>
    public double? PerimeterZoneAreaM2 { get; init; }

    /// <summary>Площадь основной зоны помещения A_A, м² (EN 1264-3).</summary>
    public double? CoreZoneAreaM2 { get; init; }

    /// <summary>Фактический шаг укладки трубы в рантовой зоне, мм.</summary>
    public double? PerimeterZonePitchMm { get; init; }

    /// <summary>Средняя температура поверхности пола в рантовой зоне, °C (допуск EN 1264-3 ≤ 35 °C).</summary>
    public double? PerimeterZoneFloorAvgTempC { get; init; }

    /// <summary>Удельная теплоотдача вверх в рантовой зоне q_R⁺, Вт/м².</summary>
    public double? PerimeterZoneUpwardWPerM2 { get; init; }
}

/// <summary>
/// Детализированный гидравлический расчёт одного контура (линейные + все местные сопротивления + клапан).
/// </summary>
public sealed record FhDetailedCircuitHydraulics
{
    /// <summary>Идентификатор коллектора.</summary>
    public string CollectorId { get; init; } = "C1";

    /// <summary>Ключ помещения.</summary>
    public string RoomId { get; init; } = string.Empty;

    /// <summary>Номер контура в помещении.</summary>
    public int CircuitIndex { get; init; }

    /// <summary>Длина прямых участков труб, м.</summary>
    public double StraightPipeLengthM { get; init; }

    /// <summary>Длина дуг отводов (по формуле ADSK: 2πR·α/360°), м.</summary>
    public double ElbowsLengthM { get; init; }

    /// <summary>Длина U-калачей (по формуле ADSK: π·B/2), м.</summary>
    public double UTurnsLengthM { get; init; }

    /// <summary>Длина плоских S-уток (0 в целевом режиме DualElbow), м.</summary>
    public double SBendsLengthM { get; init; }

    /// <summary>Длина вертикальных S-уток переходов ΔZ (0 в целевом режиме DualElbow), м.</summary>
    public double VerticalSBendsLengthM { get; init; }

    /// <summary>Полная расчётная длина контура (с учётом всех фитингов), м.</summary>
    public double TotalLengthM { get; init; }

    /// <summary>Эквивалентная гидравлическая длина контура с учётом местных сопротивлений <c>L_hyd</c>, м (<c>Q8</c>).</summary>
    public double? EquivalentHydraulicLengthM { get; init; }

    /// <summary>Количество стандартных отводов.</summary>
    public int ElbowCount { get; init; }

    /// <summary>Количество U-калачей 180°.</summary>
    public int UTurnCount { get; init; }

    /// <summary>Количество плоских S-уток (0 в целевом режиме DualElbow).</summary>
    public int PlanSBendCount { get; init; }

    /// <summary>Количество вертикальных S-уток ΔZ (0 в целевом режиме DualElbow).</summary>
    public int VerticalSBendCount { get; init; }

    /// <summary>Тепловая нагрузка контура (вверх + вниз), Вт.</summary>
    public double HeatLoadWatts { get; init; }

    /// <summary>Перепад температур подача−обратка ΔT, °C.</summary>
    public double DeltaTC { get; init; }

    /// <summary>Массовый расход теплоносителя, кг/ч.</summary>
    public double MassFlowKgH { get; init; }

    /// <summary>Объёмный расход теплоносителя, л/мин.</summary>
    public double FlowRateLpm { get; init; }

    /// <summary>Скорость воды во внутреннем сечении трубы, м/с.</summary>
    public double VelocityMs { get; init; }

    /// <summary>Число Рейнольдса Re.</summary>
    public double Reynolds { get; init; }

    /// <summary>Режим течения (Ламинарный / Переходный / Турбулентный).</summary>
    public string FlowRegime { get; init; } = string.Empty;

    /// <summary>Коэффициент трения Дарси λ.</summary>
    public double FrictionFactor { get; init; }

    /// <summary>Удельные линейные потери давления R, Па/м.</summary>
    public double LinearLossPaPerM { get; init; }

    /// <summary>Суммарные линейные потери по длине контура ΔP_лин, кПа.</summary>
    public double LinearPressureDropKpa { get; init; }

    /// <summary>Суммарный коэффициент местных сопротивлений Σζ всех фитингов контура.</summary>
    public double SumZeta { get; init; }

    /// <summary>Местные потери давления на отводах и калачах ΔP_мест, кПа.</summary>
    public double LocalPressureDropKpa { get; init; }

    /// <summary>Потери давления на открытом клапане/расходомере коллектора ΔP_клап, кПа.</summary>
    public double ValvePressureDropKpa { get; init; }

    /// <summary>Полные потери давления контура ΔP_общ, кПа.</summary>
    public double TotalPressureDropKpa { get; init; }

    /// <summary>Признак самого нагруженного (диктующего) контура своего коллектора.</summary>
    public bool IsCriticalCircuit { get; init; }

    /// <summary>Дополнительное дросселирование для балансировки до диктующего контура, кПа.</summary>
    public double BalancingDropKpa { get; init; }

    /// <summary>Требуемый коэффициент пропускной способности Kv преднастройки для балансировки, м³/ч.</summary>
    public double RecommendedKv { get; init; }

    /// <summary>Признак превышения рекомендуемой скорости воды (&gt; 0.8 м/с).</summary>
    public bool VelocityWarning { get; init; }

    /// <summary>Длина участка контура в рантовой (краевой) зоне, м (EN 1264-3).</summary>
    public double? PerimeterZoneLengthM { get; init; }

    /// <summary>Площадь рантовой (краевой) зоны, обслуживаемая контуром, м² (EN 1264-3).</summary>
    public double? PerimeterZoneAreaM2 { get; init; }

    /// <summary>Длина участка контура в основной зоне, м (EN 1264-3).</summary>
    public double? CoreZoneLengthM { get; init; }

    /// <summary>Площадь основной зоны, обслуживаемая контуром, м² (EN 1264-3).</summary>
    public double? CoreZoneAreaM2 { get; init; }
}
