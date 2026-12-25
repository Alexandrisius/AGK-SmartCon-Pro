using System.Text.Json.Serialization;

namespace SmartCon.Core.Models.FloorHeating;

/// <summary>
/// Канонические коды ошибок оффлайн-лицензирования Ed25519 (контракт с <c>agk_fh_core.dll</c>).
/// </summary>
public static class FhLicenseErrorCodes
{
    /// <summary>Файл лицензии отсутствует или пуст.</summary>
    public const string Required = "LICENSE_REQUIRED";

    /// <summary>Нарушен формат строки, Base64Url, JSON, версии или дат.</summary>
    public const string InvalidFormat = "LICENSE_INVALID_FORMAT";

    /// <summary>Цифровая подпись Ed25519 не прошла проверку.</summary>
    public const string InvalidSignature = "LICENSE_INVALID_SIGNATURE";

    /// <summary>Лицензия выдана для другого компьютера (не совпадает HWID).</summary>
    public const string InvalidHwid = "LICENSE_INVALID_HWID";

    /// <summary>В лицензии указан другой продукт.</summary>
    public const string InvalidProduct = "LICENSE_INVALID_PRODUCT";

    /// <summary>Срок действия лицензии истёк.</summary>
    public const string Expired = "LICENSE_EXPIRED";

    /// <summary>Обнаружен откат системных часов &gt; 24 ч или повреждён файл штампа времени.</summary>
    public const string ClockRollback = "LICENSE_CLOCK_ROLLBACK";

    /// <summary>Обнаружено нарушение целостности модуля <c>agk_fh_core.dll</c>.</summary>
    public const string IntegrityError = "LICENSE_INTEGRITY_ERROR";

    /// <summary>Возвращает <c>true</c>, если строка ошибки относится к запрету по лицензии (C#-fallback запрещён).</summary>
    public static bool IsLicenseError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return false;

        var code = ExtractCode(error);
        return code is not null && code.StartsWith("LICENSE_", StringComparison.Ordinal);
    }

    /// <summary>Извлекает машиночитаемый код ошибки из строки вида <c>"LICENSE_REQUIRED: пояснение"</c>.</summary>
    public static string? ExtractCode(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return null;

        var trimmed = error!.Trim();
        var sepIdx = trimmed.IndexOf(':');
        return sepIdx > 0 ? trimmed.Substring(0, sepIdx).Trim() : trimmed;
    }

    /// <summary>Извлекает человекочитаемое описание после кода ошибки.</summary>
    public static string? ExtractDetail(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return null;

        var trimmed = error!.Trim();
        var sepIdx = trimmed.IndexOf(':');
        if (sepIdx < 0 || sepIdx + 1 >= trimmed.Length)
            return null;

        return trimmed.Substring(sepIdx + 1).Trim();
    }
}

/// <summary>
/// Результат генерации кода запроса лицензии (<c>agk_fh_license_request</c>).
/// </summary>
public sealed record FhLicenseRequestResult
{
    /// <summary>Признак успешного формирования кода запроса.</summary>
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    /// <summary>Код запроса в формате <c>SC-REQ-...</c>.</summary>
    [JsonPropertyName("requestCode")]
    public string RequestCode { get; init; } = string.Empty;

    /// <summary>Аппаратный идентификатор текущей машины (64 lowercase hex).</summary>
    [JsonPropertyName("hwid")]
    public string Hwid { get; init; } = string.Empty;

    /// <summary>Код ошибки (если операция завершилась неуспешно).</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>Пояснение ошибки на русском языке.</summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; init; }
}

/// <summary>
/// Подробный статус оффлайн-лицензии SmartCon FloorHeating (из <c>agk_fh_license_status</c> / <c>activate</c>).
/// </summary>
public sealed record FhLicenseStatus
{
    /// <summary>Признак успешного выполнения операции проверки/активации.</summary>
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    /// <summary>Доступна ли и активна ли лицензия для построения в Revit.</summary>
    [JsonPropertyName("active")]
    public bool Active { get; init; }

    /// <summary>Поддерживает ли загруженная <c>agk_fh_core.dll</c> встроенную проверку лицензии.</summary>
    [JsonPropertyName("supportsLicensing")]
    public bool SupportsLicensing { get; init; } = true;

    /// <summary>Код ошибки лицензии (<c>null</c>, если активна).</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>Описание ошибки на русском языке (<c>null</c>, если активна).</summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; init; }

    /// <summary>Аппаратный идентификатор текущей машины (64 lowercase hex).</summary>
    [JsonPropertyName("hwid")]
    public string Hwid { get; init; } = string.Empty;

    /// <summary>Имя клиента / Telegram из полезной нагрузки лицензии.</summary>
    [JsonPropertyName("customer")]
    public string? Customer { get; init; }

    /// <summary>Уникальный UUID лицензии.</summary>
    [JsonPropertyName("licenseId")]
    public string? LicenseId { get; init; }

    /// <summary>Дата и время окончания действия лицензии (ISO-8601 UTC).</summary>
    [JsonPropertyName("expiresUtc")]
    public string? ExpiresUtc { get; init; }

    /// <summary>Количество оставшихся дней действия лицензии.</summary>
    [JsonPropertyName("daysLeft")]
    public long DaysLeft { get; init; }

    /// <summary>Формирует статус для переходного случая, когда DLL ещё не содержит экспортов лицензирования.</summary>
    public static FhLicenseStatus LegacyUnmanagedDll() => new()
    {
        Success = true,
        Active = true,
        SupportsLicensing = false,
        Error = null,
        Detail = null,
        Hwid = string.Empty,
        DaysLeft = 0
    };
}
