using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Единый JSON-сериализатор контрактов раскладки тёплого пола (комната, этаж, жёсткий план Revit).
/// Настройки 1-в-1 совпадают с <c>AGK.FloorHeating.Web/Program.cs</c>
/// (camelCase, нечувствительность к регистру, строковые enum, дискриминатор примитивов <c>"kind": "line" | "arc"</c>).
/// Вынесен в <c>SmartCon.Core</c>, чтобы модули и тесты не ссылались на <c>System.Text.Json</c> напрямую (ADR-051).
/// </summary>
public static class FloorHeatingJsonSerializer
{
    /// <summary>Общие потокобезопасные настройки сериализации контракта v2.6.</summary>
    public static readonly JsonSerializerOptions DefaultOptions = CreateOptions();

    /// <summary>Десериализует результат работы ядра для одного помещения из JSON-строки.</summary>
    public static FhRoomLayoutResult DeserializeResult(string json) =>
        DeserializeCore<FhRoomLayoutResult>(json, "FhRoomLayoutResult");

    /// <summary>Сериализует результат работы ядра для одного помещения в JSON-строку.</summary>
    public static string SerializeResult(FhRoomLayoutResult result, bool indented = false) =>
        SerializeCore(result, indented);

    /// <summary>Десериализует запрос на раскладку помещения из JSON-строки.</summary>
    public static FhRoomLayoutRequest DeserializeRequest(string json) =>
        DeserializeCore<FhRoomLayoutRequest>(json, "FhRoomLayoutRequest");

    /// <summary>Сериализует запрос на раскладку помещения в JSON-строку.</summary>
    public static string SerializeRequest(FhRoomLayoutRequest request, bool indented = false) =>
        SerializeCore(request, indented);

    /// <summary>Десериализует входной граф этажа (с поддержкой 1…N коллекторов) из JSON-строки.</summary>
    public static FhFloorGraph DeserializeFloorGraph(string json) =>
        DeserializeCore<FhFloorGraph>(json, "FhFloorGraph");

    /// <summary>Сериализует входной граф этажа в JSON-строку (в т.ч. для выгрузки дампа на стенд).</summary>
    public static string SerializeFloorGraph(FhFloorGraph graph, bool indented = false) =>
        SerializeCore(graph, indented);

    /// <summary>Десериализует результат маршрутизации этажа из JSON-строки.</summary>
    public static FhFloorLayoutResult DeserializeFloorResult(string json) =>
        DeserializeCore<FhFloorLayoutResult>(json, "FhFloorLayoutResult");

    /// <summary>Сериализует результат маршрутизации этажа в JSON-строку.</summary>
    public static string SerializeFloorResult(FhFloorLayoutResult result, bool indented = false) =>
        SerializeCore(result, indented);

    /// <summary>Десериализует план жёсткой сборки этажа <see cref="FhRevitFloorPlan"/> из JSON-строки.</summary>
    public static FhRevitFloorPlan DeserializeRevitFloorPlan(string json) =>
        DeserializeCore<FhRevitFloorPlan>(json, "FhRevitFloorPlan");

    /// <summary>Сериализует план жёсткой сборки этажа <see cref="FhRevitFloorPlan"/> в JSON-строку.</summary>
    public static string SerializeRevitFloorPlan(FhRevitFloorPlan plan, bool indented = false) =>
        SerializeCore(plan, indented);

    /// <summary>Сериализует настройки проекта <see cref="FhProjectSettings"/> для хранения в <c>ExtensibleStorage</c>.</summary>
    public static string SerializeProjectSettings(FhProjectSettings settings, bool indented = false) =>
        SerializeCore(settings, indented);

    /// <summary>
    /// Десериализует настройки проекта <see cref="FhProjectSettings"/> из JSON-строки.
    /// Для старых проектов (без поля <c>schemaVersion</c>, со значением &lt; <see cref="FhProjectSettings.CurrentSchemaVersion"/>
    /// или устаревшими профилями <see cref="FhSBendProfile.AdskEqualLength90"/> / <see cref="FhSBendProfile.SmoothMinRadius"/>)
    /// гарантирует целевой профиль <see cref="FhSBendProfile.DualElbow"/> без горизонтальных S-уток.
    /// </summary>
    public static FhProjectSettings DeserializeProjectSettings(string json)
    {
        var loaded = DeserializeCore<FhProjectSettings>(json, "FhProjectSettings");
        var explicitVersion = TryReadSchemaVersion(json);
        if (!explicitVersion.HasValue ||
            explicitVersion.Value < FhProjectSettings.CurrentSchemaVersion ||
            loaded.SBendProfile != FhSBendProfile.DualElbow)
        {
            loaded = loaded with
            {
                SchemaVersion = FhProjectSettings.CurrentSchemaVersion,
                SBendProfile = FhSBendProfile.DualElbow
            };
        }
        return loaded;
    }

    /// <summary>Извлекает явное значение поля <c>schemaVersion</c> из корня JSON (или <c>null</c>, если ключ отсутствует).</summary>
    private static int? TryReadSchemaVersion(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(prop.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Number &&
                prop.Value.TryGetInt32(out var ver))
            {
                return ver;
            }
        }
        return null;
    }

    /// <summary>Универсальная сериализация DTO модуля FloorHeating в JSON (для моста WebView2 без прямой ссылки на STJ).</summary>
    public static string SerializeAny<T>(T value, bool indented = false) where T : class =>
        SerializeCore(value, indented);

    /// <summary>Универсальная десериализация DTO модуля FloorHeating из JSON.</summary>
    public static T DeserializeAny<T>(string json) where T : class =>
        DeserializeCore<T>(json, typeof(T).Name);

    /// <summary>
    /// Сохраняет JSON-дамп проблемной комнаты или этажа на диск для последующего открытия на веб-стенде.
    /// </summary>
    public static string SaveFloorDump(string directoryPath, string fileStem, FhFloorGraph graph)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new ArgumentException("Путь каталога дампа пуст.", nameof(directoryPath));
        if (string.IsNullOrWhiteSpace(fileStem))
            throw new ArgumentException("Имя файла дампа пусто.", nameof(fileStem));

        Directory.CreateDirectory(directoryPath);
        var filePath = Path.Combine(directoryPath, fileStem + ".json");
        var json = SerializeFloorGraph(graph, indented: true);
        File.WriteAllText(filePath, json);
        return filePath;
    }

    /// <summary>
    /// Сохраняет JSON-дамп запроса одного помещения на диск для диагностики на веб-стенде.
    /// </summary>
    public static string SaveRoomDump(string directoryPath, string fileStem, FhRoomLayoutRequest request)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            throw new ArgumentException("Путь каталога дампа пуст.", nameof(directoryPath));
        if (string.IsNullOrWhiteSpace(fileStem))
            throw new ArgumentException("Имя файла дампа пусто.", nameof(fileStem));

        Directory.CreateDirectory(directoryPath);
        var filePath = Path.Combine(directoryPath, fileStem + ".json");
        var json = SerializeRequest(request, indented: true);
        File.WriteAllText(filePath, json);
        return filePath;
    }

    private static T DeserializeCore<T>(string json, string typeLabel) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ArgumentException("JSON для " + typeLabel + " пуст.", nameof(json));

        return JsonSerializer.Deserialize<T>(json, DefaultOptions)
            ?? throw new InvalidOperationException("Не удалось десериализовать " + typeLabel + " из JSON.");
    }

    private static string SerializeCore<T>(T value, bool indented) where T : class
    {
        if (value is null)
            throw new ArgumentNullException(nameof(value));

        var opts = indented ? CreateOptions(writeIndented: true) : DefaultOptions;
        return JsonSerializer.Serialize(value, opts);
    }

    private static JsonSerializerOptions CreateOptions(bool writeIndented = false)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            WriteIndented = writeIndented
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}
