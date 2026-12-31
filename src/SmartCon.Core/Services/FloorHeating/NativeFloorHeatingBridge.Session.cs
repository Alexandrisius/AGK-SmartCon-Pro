using System.Globalization;
using System.Text.Json;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Расширение <see cref="NativeFloorHeatingBridge"/> для управления сессиями инкрементального кэша
/// этажа (<c>FM-07</c>: <c>OP_FLOOR_SESSION_CREATE</c>, <c>OP_FLOOR_SESSION_CLOSE</c>, <c>OP_FLOOR_SESSION_CLEAR</c>)
/// и кэшированного превью этажа (<c>OP_PREVIEW_FLOOR</c> с <c>arg2 = sessionId</c>).
/// </summary>
public static partial class NativeFloorHeatingBridge
{
    // Коды операций сессии инкрементального кэша этажа (FM-07, бесплатные).
    private const uint OpFloorSessionCreate = 0x2031;
    private const uint OpFloorSessionClose = 0x2032;
    private const uint OpFloorSessionClear = 0x2033;

    /// <summary>
    /// Вызывает бесплатное превью этажа (<c>OpPreviewFloor</c>) с опциональным идентификатором
    /// активной сессии инкрементального кэша <paramref name="sessionId"/> (<c>FM-07</c>).
    /// При <paramref name="sessionId"/> равном <c>null</c> выполняется классический stateless-расчёт.
    /// </summary>
    public static bool TryRouteFloorJson(
        string graphJson,
        ulong? sessionId,
        out string? resultJson,
        out double elapsedMs,
        out string? error)
    {
        var sessionArg = sessionId.HasValue && sessionId.Value > 0
            ? sessionId.Value.ToString(CultureInfo.InvariantCulture)
            : null;
        return TryExecJson(OpPreviewFloor, graphJson, sessionArg, out resultJson, out elapsedMs, out error);
    }

    /// <summary>
    /// Выполняет бесплатное превью маршрутизации этажа через Rust-движок с опциональным инкрементальным
    /// кэшем <paramref name="sessionId"/> (<c>FM-07</c>), валидацией конечности чисел и локализацией диагностик.
    /// </summary>
    public static bool TryRouteFloor(
        FhFloorGraph graph,
        ulong? sessionId,
        out FhFloorLayoutResult? result,
        out double elapsedMs,
        out string? error)
    {
        if (graph is null)
            throw new ArgumentNullException(nameof(graph));

        result = null;
        elapsedMs = 0.0;

        if (!FloorHeatingInputValidator.TryValidateFloorGraph(graph, out var validationError))
        {
            error = validationError;
            return false;
        }

        string graphJson;
        try
        {
            graphJson = FloorHeatingJsonSerializer.SerializeFloorGraph(graph);
        }
        catch (Exception ex)
        {
            error = "SERIALIZE_ERROR: " + ex.Message;
            return false;
        }

        if (!TryRouteFloorJson(graphJson, sessionId, out var resultJson, out elapsedMs, out error) || resultJson is null)
            return false;

        try
        {
            var parsed = FloorHeatingJsonSerializer.DeserializeFloorResult(resultJson);
            result = FloorHeatingDiagnosticLocalizer.LocalizeFloorResult(parsed);
            return true;
        }
        catch (Exception ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    /// <summary>Создаёт новую сессию инкрементального кэша этажа (<c>0x2031</c>).</summary>
    public static bool TryCreateFloorSession(out ulong sessionId, out string? error)
    {
        sessionId = 0;
        if (!TryExecJson(OpFloorSessionCreate, null, null, out var json, out _, out error) || json is null)
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("sessionId", out var prop) && prop.TryGetUInt64(out var id) && id > 0)
            {
                sessionId = id;
                error = null;
                return true;
            }
            error = "INVALID_SESSION_RESPONSE";
            return false;
        }
        catch (JsonException ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    /// <summary>Очищает накопленные записи и счётчики статистики активной сессии кэша (<c>0x2033</c>).</summary>
    public static bool TryClearFloorSession(ulong sessionId, out string? error)
    {
        var arg = sessionId.ToString(CultureInfo.InvariantCulture);
        if (!TryExecJson(OpFloorSessionClear, arg, null, out var json, out _, out error) || json is null)
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("cleared", out var prop) && prop.ValueKind == JsonValueKind.True;
        }
        catch (JsonException ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Закрывает указанную сессию кэша (<c>0x2032</c>) либо все активные сессии при <paramref name="sessionId"/> равном <c>null</c>.
    /// Передача <c>0</c> безопасна и возвращает <c>false</c> без сброса чужих сессий.
    /// </summary>
    public static bool TryCloseFloorSession(ulong? sessionId, out string? error)
    {
        if (sessionId.HasValue && sessionId.Value == 0)
        {
            error = null;
            return false;
        }

        var arg = sessionId.HasValue
            ? sessionId.Value.ToString(CultureInfo.InvariantCulture)
            : "*";
        if (!TryExecJson(OpFloorSessionClose, arg, null, out var json, out _, out error) || json is null)
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("closed", out var prop) && prop.ValueKind == JsonValueKind.True;
        }
        catch (JsonException ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }
}
