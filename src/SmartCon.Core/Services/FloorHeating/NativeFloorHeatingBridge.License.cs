using System.Text.Json;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Часть <see cref="NativeFloorHeatingBridge"/>, отвечающая за встроенное оффлайн-лицензирование Ed25519
/// внутри <c>agk_fh_core.dll</c> через единый диспетчер C-ABI v2 (<c>agk_fh_exec</c>).
/// </summary>
public static partial class NativeFloorHeatingBridge
{
    private static readonly JsonSerializerOptions LicenseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Поддерживает ли загруженная библиотека встроенное лицензирование Ed25519.</summary>
    public static bool SupportsLicensing => BindingLazy.Value?.HasLicenseExports ?? false;

    /// <summary>
    /// Генерирует код запроса лицензии <c>SC-REQ-...</c> для текущей машины через Rust-ядро.
    /// </summary>
    public static bool TryGetLicenseRequest(
        string pluginVersion,
        out FhLicenseRequestResult? result,
        out string? error)
    {
        result = null;
        var binding = BindingLazy.Value;
        if (binding is null)
        {
            error = "NATIVE_UNAVAILABLE";
            return false;
        }

        if (!TryExecRaw(binding, OpLicRequest, pluginVersion ?? string.Empty, null, out var json, out _, out error) || json is null)
            return false;

        var nativeErr = TryExtractNativeError(json);
        if (nativeErr is not null)
        {
            error = nativeErr;
            return false;
        }

        try
        {
            result = JsonSerializer.Deserialize<FhLicenseRequestResult>(json, LicenseJsonOptions);
            if (result is null || !result.Success || string.IsNullOrWhiteSpace(result.RequestCode))
            {
                error = result?.Error ?? "INVALID_LICENSE_REQUEST_RESPONSE";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Проверяет и активирует ключ лицензии <c>SC-LIC-...</c> (опционально по явному пути файла).
    /// При любой ошибке файл на диске не перезаписывается.
    /// </summary>
    public static bool TryActivateLicense(
        string licenseCode,
        out FhLicenseStatus? status,
        out string? error,
        string? licensePath = null)
    {
        status = null;
        if (string.IsNullOrWhiteSpace(licenseCode))
        {
            error = FhLicenseErrorCodes.InvalidFormat + ": " +
                    FloorHeatingDiagnosticLocalizer.LocalizeErrorCode(FhLicenseErrorCodes.InvalidFormat);
            return false;
        }

        var binding = BindingLazy.Value;
        if (binding is null)
        {
            error = "NATIVE_UNAVAILABLE";
            return false;
        }

        var trimmedPath = string.IsNullOrWhiteSpace(licensePath) ? null : licensePath!.Trim();
        if (!TryExecRaw(binding, OpLicActivate, licenseCode.Trim(), trimmedPath, out var json, out _, out error) || json is null)
            return false;

        return TryParseLicenseStatus(json, out status, out error);
    }

    /// <summary>
    /// Возвращает подробный статус лицензии с диска (или по явному пути <paramref name="licensePath"/>).
    /// </summary>
    public static bool TryGetLicenseStatus(
        out FhLicenseStatus? status,
        out string? error,
        string? licensePath = null)
    {
        status = null;
        error = null;
        var binding = BindingLazy.Value;
        if (binding is null)
        {
            status = FhLicenseStatus.LegacyUnmanagedDll();
            return true;
        }

        var trimmedPath = string.IsNullOrWhiteSpace(licensePath) ? null : licensePath!.Trim();
        if (!TryExecRaw(binding, OpLicStatus, trimmedPath, null, out var json, out _, out error) || json is null)
            return false;

        return TryParseLicenseStatus(json, out status, out error);
    }

    /// <summary>
    /// Удаляет локально сохранённый файл лицензии (не стирая <c>fh_clock.dat</c>).
    /// </summary>
    public static bool TryClearLicense(out string? error, string? licensePath = null)
    {
        var binding = BindingLazy.Value;
        if (binding is null)
        {
            error = "NATIVE_UNAVAILABLE";
            return false;
        }

        var trimmedPath = string.IsNullOrWhiteSpace(licensePath) ? null : licensePath!.Trim();
        if (!TryExecRaw(binding, OpLicClear, trimmedPath, null, out var json, out _, out error) || json is null)
            return false;

        var nativeErr = TryExtractNativeError(json);
        if (nativeErr is not null)
        {
            error = nativeErr;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Переопределяет путь к файлу лицензии для всех последующих вызовов в текущем процессе.
    /// </summary>
    public static bool TrySetLicensePath(string? licensePath, out string? error)
    {
        var binding = BindingLazy.Value;
        if (binding is null)
        {
            error = "NATIVE_UNAVAILABLE";
            return false;
        }

        if (!TryExecRaw(binding, OpLicSetPath, licensePath ?? string.Empty, null, out var json, out _, out error) || json is null)
            return false;

        var nativeErr = TryExtractNativeError(json);
        if (nativeErr is not null)
        {
            error = nativeErr;
            return false;
        }
        return true;
    }

    private static bool TryParseLicenseStatus(
        string json,
        out FhLicenseStatus? status,
        out string? error)
    {
        status = null;
        var nativeErr = TryExtractNativeError(json);
        if (nativeErr is not null)
        {
            error = nativeErr;
            var code = FhLicenseErrorCodes.ExtractCode(nativeErr);
            status = new FhLicenseStatus
            {
                Success = false,
                Active = false,
                SupportsLicensing = true,
                Error = code,
                Detail = FloorHeatingDiagnosticLocalizer.LocalizeErrorCode(code, FhLicenseErrorCodes.ExtractDetail(nativeErr))
            };
            return false;
        }

        try
        {
            status = JsonSerializer.Deserialize<FhLicenseStatus>(json, LicenseJsonOptions);
            if (status is null)
            {
                error = "INVALID_LICENSE_STATUS_RESPONSE";
                return false;
            }
            var detail = !status.Active
                ? FloorHeatingDiagnosticLocalizer.LocalizeErrorCode(status.Error, status.Detail)
                : status.Detail;
            status = status with { SupportsLicensing = true, Detail = detail };
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }
}
