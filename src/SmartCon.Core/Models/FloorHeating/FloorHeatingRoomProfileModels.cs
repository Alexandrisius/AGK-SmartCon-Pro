namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Категория режима пребывания людей и микроклимата помещения по СП 60.13330.2020 (п. 14.18) и ГОСТ 30494-2011.
/// Определяет нормативную температуру воздуха <c>t_в</c>, предел средней температуры поверхности пола <c>t_п.ср</c>
/// и стартовые удельные теплопотери при первичном открытии проекта.
/// </summary>
public enum FhRoomOccupancyKind
{
    /// <summary>Постоянное пребывание (жилые, спальни, гостиные, кухни): t_в = 20 °C, t_п.ср ≤ 29 °C, 80 Вт/м².</summary>
    Permanent = 0,

    /// <summary>Временное пребывание (коридор, холл, прихожая, гардеробная, кладовая): t_в = 20 °C, t_п.ср ≤ 31 °C, 60 Вт/м².</summary>
    Temporary = 1,

    /// <summary>Временное пребывание, влажное помещение (санузел, ванная, душевая): t_в = 24 °C, t_п.ср ≤ 31 °C, 100 Вт/м².</summary>
    TemporaryWet = 2,

    /// <summary>Временное пребывание, входная зона (тамбур, вестибюль): t_в = 18 °C, t_п.ср ≤ 31 °C, 100 Вт/м².</summary>
    TemporaryEntry = 3,

    /// <summary>Техническое помещение (котельная, топочная, бойлерная): t_в = 18 °C, t_п.ср ≤ 31 °C, контур по умолчанию выкл.</summary>
    Technical = 4
}

/// <summary>
/// Классификатор помещений по наименованию для автоматического заполнения инженерных параметров
/// в соответствии с СП 60.13330.2020 (п. 14.18) и ГОСТ 30494-2011 (таблица 1).
/// </summary>
public static class FhRoomProfileClassifier
{
    /// <summary>Определяет нормативную категорию пребывания помещения по его названию в Revit.</summary>
    public static FhRoomOccupancyKind Classify(string? roomName)
    {
        if (string.IsNullOrWhiteSpace(roomName))
            return FhRoomOccupancyKind.Permanent;

        var n = roomName!.Trim();

        // 1. Технические помещения (котельная / топочная / бойлерная): обычно греются коллектором и транзитами.
        if (ContainsAny(n, "котельн", "топочн", "бойлерн", "теплопункт", "щитов", "венткам", "boiler", "utility", "mech"))
            return FhRoomOccupancyKind.Technical;

        // 2. Влажные помещения временного пребывания (санузел, ванная, душевая).
        if (ContainsAny(n, "санузел", "ванн", "душев", "с/у", "с.у", "туалет", "постироч", "баня", "саун", "bathroom", "bath", "shower", "toilet", "laundry")
            || ContainsAsciiToken(n, "wc"))
            return FhRoomOccupancyKind.TemporaryWet;

        // 3. Входные зоны с повышенными теплопотерями (тамбур, вестибюль).
        if (ContainsAny(n, "тамбур", "вестибюл", "vestibule", "mudroom", "airlock"))
            return FhRoomOccupancyKind.TemporaryEntry;

        // 4. Прочие помещения временного пребывания (коридор, холл, прихожая, гардероб, кладовая).
        if (ContainsAny(n, "коридор", "холл", "прихож", "гардероб", "кладов", "лестниц", "corridor", "hall", "foyer", "closet", "pantry", "stair"))
            return FhRoomOccupancyKind.Temporary;

        // 5. Помещения с постоянным пребыванием (спальня, жилая, гостиная, кухня, детская, кабинет).
        return FhRoomOccupancyKind.Permanent;
    }

    /// <summary>Возвращает нормативную температуру воздуха в помещении t_в, °C (ГОСТ 30494-2011, табл. 1).</summary>
    public static double GetDefaultIndoorTempC(FhRoomOccupancyKind kind) => kind switch
    {
        FhRoomOccupancyKind.TemporaryWet => 24.0,
        FhRoomOccupancyKind.TemporaryEntry => 18.0,
        FhRoomOccupancyKind.Technical => 18.0,
        _ => 20.0
    };

    /// <summary>
    /// Возвращает предельную среднюю температуру поверхности пола t_п.ср, °C (СП 60.13330.2020, п. 14.18):
    /// 29 °C для постоянного пребывания, 31 °C для временного пребывания.
    /// </summary>
    public static double GetDefaultMaxSurfaceTempC(FhRoomOccupancyKind kind) =>
        kind == FhRoomOccupancyKind.Permanent ? 29.0 : 31.0;

    /// <summary>Возвращает ориентировочные удельные теплопотери помещения q_тр, Вт/м² (для первичного авторасчёта).</summary>
    public static double GetDefaultSpecificHeatLossWPerM2(FhRoomOccupancyKind kind) => kind switch
    {
        FhRoomOccupancyKind.TemporaryWet => 100.0,
        FhRoomOccupancyKind.TemporaryEntry => 100.0,
        FhRoomOccupancyKind.Temporary => 60.0,
        FhRoomOccupancyKind.Technical => 0.0,
        _ => 80.0
    };

    /// <summary>
    /// Формирует полные стартовые настройки помещения по его имени и (опционально) расчётной нагрузке <c>MEPSpace</c> из Revit.
    /// Включает автоматический подбор шага трубы (<see cref="FhRoomDesignSettings.AutoPitch"/>).
    /// </summary>
    public static FhRoomDesignSettings BuildDefaultSettings(string? roomName, double? revitSpaceLoadWatts = null)
    {
        var kind = Classify(roomName);
        var hasDesignLoad = revitSpaceLoadWatts.HasValue && revitSpaceLoadWatts.Value > 0.5;
        var isHeated = hasDesignLoad || kind != FhRoomOccupancyKind.Technical;

        return new FhRoomDesignSettings
        {
            OccupancyKind = kind,
            IsHeated = isHeated,
            HeatLossMode = hasDesignLoad ? FhHeatLossMode.TotalWatts : FhHeatLossMode.SpecificWPerM2,
            HeatLossValue = hasDesignLoad ? revitSpaceLoadWatts!.Value : GetDefaultSpecificHeatLossWPerM2(kind),
            IndoorTempC = GetDefaultIndoorTempC(kind),
            CoveringPresetId = "ceramic_tile",
            MaxSurfaceTempC = GetDefaultMaxSurfaceTempC(kind),
            PitchMm = 250.0,
            AutoPitch = true
        };
    }

    /// <summary>Проверяет наличие хотя бы одной из подстрок без учёта регистра.</summary>
    private static bool ContainsAny(string source, params string[] patterns)
    {
        for (var i = 0; i < patterns.Length; i++)
        {
            if (source.IndexOf(patterns[i], StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Проверяет вхождение короткого латинского токена (например, <c>wc</c>) с границами не-латинских символов:
    /// совпадает для <c>"WC"</c>, <c>"WC1"</c>, <c>"WC-2"</c>, но не для <c>"Showcase"</c> / <c>"Newcomer"</c>.
    /// </summary>
    private static bool ContainsAsciiToken(string source, string token)
    {
        var idx = 0;
        while ((idx = source.IndexOf(token, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var leftOk = idx == 0 || !IsAsciiLetter(source[idx - 1]);
            var end = idx + token.Length;
            var rightOk = end >= source.Length || !IsAsciiLetter(source[end]);
            if (leftOk && rightOk) return true;
            idx = end;
        }
        return false;
    }

    /// <summary>Проверяет, является ли символ латинской буквой ASCII (A–Z / a–z).</summary>
    private static bool IsAsciiLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
}
