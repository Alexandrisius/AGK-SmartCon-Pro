using System.Globalization;
using Autodesk.Revit.DB;

namespace SmartCon.Revit.Agent;

/// <summary>
/// Единый парсер числовых значений и физических единиц Revit API для инструментов
/// чтения, фильтрации и записи параметров (длины, площади, объёмы, углы и MEP-единицы).
/// Отбрасывает NaN и Infinity на этапе парсинга.
/// </summary>
internal static class AgentUnitParser
{
    /// <summary>Краткий перечень поддерживаемых кодов единиц для сообщений об ошибках.</summary>
    internal const string SupportedUnitsHint =
        "mm, cm, m, ft, in, m2, m3, deg, rad, Pa, kPa, bar, l/s, m3/h, W, kW, A, V or raw";

    /// <summary>
    /// Парсит конечное число с плавающей точкой (разделитель точка или запятая),
    /// отклоняя <see cref="double.NaN"/> и бесконечности.
    /// </summary>
    internal static bool TryParseFiniteDouble(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var normalized = text!.Trim().Replace(',', '.');
        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            return false;

        if (!IsFinite(parsed))
            return false;

        value = parsed;
        return true;
    }

    /// <summary>Проверяет, является ли число конечным (совместимо с net48 и net8).</summary>
    internal static bool IsFinite(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value);

    /// <summary>Проверяет, означает ли строка «raw» или «internal» (внутренние единицы Revit).</summary>
    internal static bool IsRawOrInternal(string? unit)
    {
        var trimmed = unit?.Trim();
        return string.Equals(trimmed, "raw", StringComparison.OrdinalIgnoreCase)
               || string.Equals(trimmed, "internal", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Преобразует текстовый код или символ единицы измерения в <see cref="ForgeTypeId"/> Revit.
    /// </summary>
    internal static bool TryGetUnit(string? unit, out ForgeTypeId? unitTypeId)
    {
        unitTypeId = null;
        if (string.IsNullOrWhiteSpace(unit))
            return false;

        switch (unit!.Trim().ToLowerInvariant())
        {
            // Длина
            case "mm":
            case "мм":
            case "millimeter":
            case "millimeters":
                unitTypeId = UnitTypeId.Millimeters;
                return true;
            case "cm":
            case "см":
            case "centimeter":
            case "centimeters":
                unitTypeId = UnitTypeId.Centimeters;
                return true;
            case "m":
            case "м":
            case "meter":
            case "meters":
                unitTypeId = UnitTypeId.Meters;
                return true;
            case "ft":
            case "foot":
            case "feet":
                unitTypeId = UnitTypeId.Feet;
                return true;
            case "in":
            case "inch":
            case "inches":
                unitTypeId = UnitTypeId.Inches;
                return true;

            // Площадь
            case "mm2":
            case "mm²":
            case "мм2":
            case "мм²":
                unitTypeId = UnitTypeId.SquareMillimeters;
                return true;
            case "m2":
            case "m²":
            case "м2":
            case "м²":
            case "sqm":
            case "squaremeter":
            case "squaremeters":
                unitTypeId = UnitTypeId.SquareMeters;
                return true;
            case "ft2":
            case "ft²":
            case "sqft":
                unitTypeId = UnitTypeId.SquareFeet;
                return true;

            // Объём
            case "m3":
            case "m³":
            case "м3":
            case "м³":
            case "cubicmeter":
            case "cubicmeters":
                unitTypeId = UnitTypeId.CubicMeters;
                return true;
            case "l":
            case "л":
            case "liter":
            case "liters":
            case "litre":
            case "litres":
            case "dm3":
            case "dm³":
                unitTypeId = UnitTypeId.Liters;
                return true;
            case "ft3":
            case "ft³":
            case "cuft":
                unitTypeId = UnitTypeId.CubicFeet;
                return true;

            // Углы
            case "deg":
            case "°":
            case "град":
            case "degree":
            case "degrees":
                unitTypeId = UnitTypeId.Degrees;
                return true;
            case "rad":
            case "рад":
            case "radian":
            case "radians":
                unitTypeId = UnitTypeId.Radians;
                return true;

            // Давление (MEP)
            case "pa":
            case "па":
            case "pascal":
            case "pascals":
                unitTypeId = UnitTypeId.Pascals;
                return true;
            case "kpa":
            case "кпа":
            case "kilopascal":
            case "kilopascals":
                unitTypeId = UnitTypeId.Kilopascals;
                return true;
            case "bar":
            case "bars":
            case "бар":
                unitTypeId = UnitTypeId.Bars;
                return true;

            // Расход (MEP)
            case "l/s":
            case "л/с":
            case "ls":
            case "lps":
                unitTypeId = UnitTypeId.LitersPerSecond;
                return true;
            case "m3/h":
            case "m³/h":
            case "м3/ч":
            case "м³/ч":
            case "m3h":
            case "cmh":
                unitTypeId = UnitTypeId.CubicMetersPerHour;
                return true;
            case "m3/s":
            case "m³/s":
            case "м3/с":
            case "м³/с":
                unitTypeId = UnitTypeId.CubicMetersPerSecond;
                return true;

            // Мощность и электрика (MEP)
            case "w":
            case "вт":
            case "watt":
            case "watts":
                unitTypeId = UnitTypeId.Watts;
                return true;
            case "kw":
            case "квт":
            case "kilowatt":
            case "kilowatts":
                unitTypeId = UnitTypeId.Kilowatts;
                return true;
            case "a":
            case "а":
            case "amp":
            case "ampere":
            case "amperes":
                unitTypeId = UnitTypeId.Amperes;
                return true;
            case "v":
            case "в":
            case "volt":
            case "volts":
                unitTypeId = UnitTypeId.Volts;
                return true;

            default:
                return false;
        }
    }
}
