using System.Runtime.InteropServices;
using System.Text.Json;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Часть <see cref="NativeFloorHeatingBridge"/>, отвечающая за встроенное оффлайн-лицензирование Ed25519
/// внутри <c>agk_fh_core.dll</c> (<c>agk_fh_license_*</c>).
/// Привязывается опционально, чтобы мост сохранял совместимость и со старой DLL без лицензионных экспортов.
/// </summary>
public static partial class NativeFloorHeatingBridge
{
    private static readonly JsonSerializerOptions LicenseJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Набор указателей на функции лицензирования из <c>agk_fh_core.dll</c>.</summary>
    private sealed class LicenseExports
    {
        public JsonCallDelegate Request { get; }
        public JsonCallDelegate Activate { get; }
        public NoArgCallDelegate Status { get; }
        public NoArgCallDelegate Clear { get; }
        public TwoArgCallDelegate? ActivateAt { get; }
        public JsonCallDelegate? StatusAt { get; }
        public JsonCallDelegate? ClearAt { get; }
        public JsonCallDelegate? SetPath { get; }

        public LicenseExports(
            JsonCallDelegate request,
            JsonCallDelegate activate,
            NoArgCallDelegate status,
            NoArgCallDelegate clear,
            TwoArgCallDelegate? activateAt,
            JsonCallDelegate? statusAt,
            JsonCallDelegate? clearAt,
            JsonCallDelegate? setPath)
        {
            Request = request;
            Activate = activate;
            Status = status;
            Clear = clear;
            ActivateAt = activateAt;
            StatusAt = statusAt;
            ClearAt = clearAt;
            SetPath = setPath;
        }
    }

    /// <summary>Поддерживает ли загруженная библиотека встроенные экспорты лицензирования <c>agk_fh_license_*</c>.</summary>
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
        if (!TryGetLicenseExports(out var binding, out var lic, out error))
            return false;

        if (!TryInvokeLicenseCall("agk_fh_license_request", ptr => lic.Request(ptr), binding.FreeBuffer, pluginVersion ?? string.Empty, out var json, out error) || json is null)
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
            error = FhLicenseErrorCodes.InvalidFormat + ": Ключ лицензии пуст.";
            return false;
        }

        if (!TryGetLicenseExports(out var binding, out var lic, out error))
            return false;

        string? json;
        bool ok;
        if (!string.IsNullOrWhiteSpace(licensePath) && lic.ActivateAt is not null)
        {
            ok = TryInvokeLicenseTwoArgCall(
                "agk_fh_license_activate_at",
                lic.ActivateAt,
                binding.FreeBuffer,
                licenseCode.Trim(),
                licensePath!.Trim(),
                out json,
                out error);
        }
        else
        {
            var payload = string.IsNullOrWhiteSpace(licensePath)
                ? licenseCode.Trim()
                : JsonSerializer.Serialize(new { licenseCode = licenseCode.Trim(), licensePath = licensePath!.Trim() });
            ok = TryInvokeLicenseCall(
                "agk_fh_license_activate",
                ptr => lic.Activate(ptr),
                binding.FreeBuffer,
                payload,
                out json,
                out error);
        }

        if (!ok || json is null)
            return false;

        return TryParseLicenseStatus(json, out status, out error);
    }

    /// <summary>
    /// Возвращает подробный статус лицензии с диска (или по явному пути <paramref name="licensePath"/>).
    /// Если загружена старая DLL без экспортов лицензирования — возвращает <see cref="FhLicenseStatus.LegacyUnmanagedDll"/>.
    /// </summary>
    public static bool TryGetLicenseStatus(
        out FhLicenseStatus? status,
        out string? error,
        string? licensePath = null)
    {
        status = null;
        error = null;
        var binding = BindingLazy.Value;
        if (binding is null || binding.License is null)
        {
            status = FhLicenseStatus.LegacyUnmanagedDll();
            return true;
        }

        var lic = binding.License;
        string? json;
        bool ok;
        if (!string.IsNullOrWhiteSpace(licensePath) && lic.StatusAt is not null)
        {
            ok = TryInvokeLicenseCall(
                "agk_fh_license_status_at",
                ptr => lic.StatusAt(ptr),
                binding.FreeBuffer,
                licensePath!.Trim(),
                out json,
                out error);
        }
        else
        {
            ok = TryInvokeLicenseNoArgCall(
                "agk_fh_license_status",
                lic.Status,
                binding.FreeBuffer,
                out json,
                out error);
        }

        if (!ok || json is null)
            return false;

        return TryParseLicenseStatus(json, out status, out error);
    }

    /// <summary>
    /// Удаляет локально сохранённый файл лицензии (не стирая <c>fh_clock.dat</c>).
    /// </summary>
    public static bool TryClearLicense(out string? error, string? licensePath = null)
    {
        if (!TryGetLicenseExports(out var binding, out var lic, out error))
            return false;

        string? json;
        bool ok;
        if (!string.IsNullOrWhiteSpace(licensePath) && lic.ClearAt is not null)
        {
            ok = TryInvokeLicenseCall(
                "agk_fh_license_clear_at",
                ptr => lic.ClearAt(ptr),
                binding.FreeBuffer,
                licensePath!.Trim(),
                out json,
                out error);
        }
        else
        {
            ok = TryInvokeLicenseNoArgCall(
                "agk_fh_license_clear",
                lic.Clear,
                binding.FreeBuffer,
                out json,
                out error);
        }

        if (!ok || json is null)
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
        if (!TryGetLicenseExports(out var binding, out var lic, out error))
            return false;

        if (lic.SetPath is null)
        {
            error = "EXPORT_NOT_FOUND: agk_fh_license_set_path";
            return false;
        }

        if (!TryInvokeLicenseCall(
                "agk_fh_license_set_path",
                ptr => lic.SetPath(ptr),
                binding.FreeBuffer,
                licensePath ?? string.Empty,
                out var json,
                out error) || json is null)
            return false;

        var nativeErr = TryExtractNativeError(json);
        if (nativeErr is not null)
        {
            error = nativeErr;
            return false;
        }
        return true;
    }

    private static LicenseExports? TryBindLicenseExports(IntPtr handle)
    {
        var req = TryBindExport<JsonCallDelegate>(handle, "agk_fh_license_request");
        var act = TryBindExport<JsonCallDelegate>(handle, "agk_fh_license_activate");
        var st = TryBindExport<NoArgCallDelegate>(handle, "agk_fh_license_status");
        var clr = TryBindExport<NoArgCallDelegate>(handle, "agk_fh_license_clear");
        if (req is null || act is null || st is null || clr is null)
            return null;

        var actAt = TryBindExport<TwoArgCallDelegate>(handle, "agk_fh_license_activate_at");
        var stAt = TryBindExport<JsonCallDelegate>(handle, "agk_fh_license_status_at");
        var clrAt = TryBindExport<JsonCallDelegate>(handle, "agk_fh_license_clear_at");
        var setPath = TryBindExport<JsonCallDelegate>(handle, "agk_fh_license_set_path");
        return new LicenseExports(req, act, st, clr, actAt, stAt, clrAt, setPath);
    }

    private static bool TryGetLicenseExports(
        out NativeBinding binding,
        out LicenseExports exports,
        out string? error)
    {
        var loaded = BindingLazy.Value;
        if (loaded is null)
        {
            binding = null!;
            exports = null!;
            error = "NATIVE_UNAVAILABLE";
            return false;
        }

        if (loaded.License is null)
        {
            binding = null!;
            exports = null!;
            error = "LICENSING_UNSUPPORTED: Текущая agk_fh_core.dll собрана без экспортов лицензирования.";
            return false;
        }

        binding = loaded;
        exports = loaded.License;
        error = null;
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
            status = new FhLicenseStatus
            {
                Success = false,
                Active = false,
                SupportsLicensing = true,
                Error = FhLicenseErrorCodes.ExtractCode(nativeErr),
                Detail = FhLicenseErrorCodes.ExtractDetail(nativeErr)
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
            status = status with { SupportsLicensing = true };
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    private static bool TryInvokeLicenseNoArgCall(
        string exportName,
        NoArgCallDelegate fn,
        FreeBufferDelegate freeFn,
        out string? resultJson,
        out string? error)
    {
        resultJson = null;
        error = null;
        var resultPtr = IntPtr.Zero;
        try
        {
            resultPtr = fn();
            if (resultPtr == IntPtr.Zero)
            {
                error = exportName + " вернула нулевой указатель";
                return false;
            }
            resultJson = ReadUtf8NullTerminated(resultPtr);
            return true;
        }
        catch (Exception ex)
        {
            error = exportName + " исключение: " + ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            if (resultPtr != IntPtr.Zero)
                freeFn(resultPtr);
        }
    }

    private static bool TryInvokeLicenseCall(
        string exportName,
        Func<IntPtr, IntPtr> fn,
        FreeBufferDelegate freeFn,
        string arg,
        out string? resultJson,
        out string? error)
    {
        resultJson = null;
        error = null;
        var argPtr = IntPtr.Zero;
        var resultPtr = IntPtr.Zero;
        try
        {
            argPtr = AllocateUtf8NullTerminated(arg);
            resultPtr = fn(argPtr);
            if (resultPtr == IntPtr.Zero)
            {
                error = exportName + " вернула нулевой указатель";
                return false;
            }
            resultJson = ReadUtf8NullTerminated(resultPtr);
            return true;
        }
        catch (Exception ex)
        {
            error = exportName + " исключение: " + ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            if (resultPtr != IntPtr.Zero)
                freeFn(resultPtr);
            if (argPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(argPtr);
        }
    }

    private static bool TryInvokeLicenseTwoArgCall(
        string exportName,
        TwoArgCallDelegate fn,
        FreeBufferDelegate freeFn,
        string arg1,
        string arg2,
        out string? resultJson,
        out string? error)
    {
        resultJson = null;
        error = null;
        var arg1Ptr = IntPtr.Zero;
        var arg2Ptr = IntPtr.Zero;
        var resultPtr = IntPtr.Zero;
        try
        {
            arg1Ptr = AllocateUtf8NullTerminated(arg1);
            arg2Ptr = AllocateUtf8NullTerminated(arg2);
            resultPtr = fn(arg1Ptr, arg2Ptr);
            if (resultPtr == IntPtr.Zero)
            {
                error = exportName + " вернула нулевой указатель";
                return false;
            }
            resultJson = ReadUtf8NullTerminated(resultPtr);
            return true;
        }
        catch (Exception ex)
        {
            error = exportName + " исключение: " + ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            if (resultPtr != IntPtr.Zero)
                freeFn(resultPtr);
            if (arg2Ptr != IntPtr.Zero)
                Marshal.FreeHGlobal(arg2Ptr);
            if (arg1Ptr != IntPtr.Zero)
                Marshal.FreeHGlobal(arg1Ptr);
        }
    }
}
