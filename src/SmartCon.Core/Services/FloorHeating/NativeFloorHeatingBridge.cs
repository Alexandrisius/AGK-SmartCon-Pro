using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Потокобезопасная P/Invoke-обёртка над нативным Rust-ядром расчёта тёплого пола (<c>agk_fh_core.dll</c>).
/// Совместима с <c>net48</c> (Revit 2019–2024) и <c>net8.0-windows</c> (Revit 2025–2026).
/// Библиотека загружается строго рядом со сборкой <c>SmartCon.Core.dll</c>, независимо от рабочей директории <c>Revit.exe</c>.
/// </summary>
public static partial class NativeFloorHeatingBridge
{
    /// <summary>Имя нативной библиотеки Rust-ядра тёплого пола.</summary>
    public const string LibraryFileName = "agk_fh_core.dll";

    /// <summary>Делегат <c>agk_fh_version</c>: возвращает статическую UTF-8 строку версии (не освобождать).</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr VersionDelegate();

    /// <summary>Делегат <c>agk_fh_free_buffer</c>: освобождает UTF-8 буфер, выделенный аллокатором Rust.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeBufferDelegate(IntPtr ptr);

    /// <summary>Делегат JSON-вызова FFI (UTF-8 нуль-терминированный вход и выход).</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr JsonCallDelegate(IntPtr utf8Json);

    /// <summary>Делегат FFI-вызова без аргументов, возвращающий UTF-8 JSON-буфер (освобождать через <c>agk_fh_free_buffer</c>).</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NoArgCallDelegate();

    /// <summary>Делегат FFI-вызова с двумя нуль-терминированными UTF-8 строками.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr TwoArgCallDelegate(IntPtr arg1, IntPtr arg2);

    /// <summary>Кэшированные указатели на функции загруженной нативной библиотеки.</summary>
    private sealed class NativeBinding
    {
        /// <summary>Полный путь, с которого реально загружена DLL.</summary>
        public string LibraryPath { get; }

        /// <summary>Строка версии из <c>agk_fh_version()</c>.</summary>
        public string Version { get; }

        /// <summary>Освободитель буферов <c>agk_fh_free_buffer</c>.</summary>
        public FreeBufferDelegate FreeBuffer { get; }

        /// <summary>Функция генерации раскладки одного помещения <c>agk_fh_generate_room</c>.</summary>
        public JsonCallDelegate GenerateRoom { get; }

        /// <summary>Функция маршрутизации этажа <c>agk_fh_route_floor</c>.</summary>
        public JsonCallDelegate RouteFloor { get; }

        /// <summary>Функция сборки жёсткого плана Revit <c>agk_fh_prepare_revit_floor</c>.</summary>
        public JsonCallDelegate PrepareRevitFloor { get; }

        /// <summary>Опциональные экспорты встроенного оффлайн-лицензирования Ed25519.</summary>
        public LicenseExports? License { get; }

        /// <summary>Поддерживает ли загруженная DLL проверку лицензии.</summary>
        public bool HasLicenseExports => License is not null;

        public NativeBinding(
            string libraryPath,
            string version,
            FreeBufferDelegate freeBuffer,
            JsonCallDelegate generateRoom,
            JsonCallDelegate routeFloor,
            JsonCallDelegate prepareRevitFloor,
            LicenseExports? license)
        {
            LibraryPath = libraryPath;
            Version = version;
            FreeBuffer = freeBuffer;
            GenerateRoom = generateRoom;
            RouteFloor = routeFloor;
            PrepareRevitFloor = prepareRevitFloor;
            License = license;
        }
    }

    // Ленивая потокобезопасная загрузка: выполняется один раз за жизнь процесса Revit.
    private static readonly Lazy<NativeBinding?> BindingLazy = new(TryLoadBinding, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Доступна ли и успешно ли загружена библиотека <c>agk_fh_core.dll</c>.</summary>
    public static bool IsAvailable => BindingLazy.Value is not null;

    /// <summary>Версия загруженной нативной библиотеки либо <c>null</c>, если DLL недоступна.</summary>
    public static string? Version => BindingLazy.Value?.Version;

    /// <summary>Полный путь, с которого загружена DLL, либо <c>null</c>, если DLL недоступна.</summary>
    public static string? LoadedPath => BindingLazy.Value?.LibraryPath;

    /// <summary>
    /// Находит путь к <c>agk_fh_core.dll</c> рядом с <c>SmartCon.Core.dll</c>
    /// (с резервной проверкой <see cref="AppContext.BaseDirectory"/>), игнорируя текущую рабочую директорию процесса.
    /// </summary>
    public static string? ResolveLibraryPath()
    {
        var assemblyLocation = typeof(NativeFloorHeatingBridge).Assembly.Location;
        if (!string.IsNullOrWhiteSpace(assemblyLocation))
        {
            var assemblyDir = Path.GetDirectoryName(assemblyLocation);
            if (!string.IsNullOrWhiteSpace(assemblyDir))
            {
                var candidate = Path.Combine(assemblyDir, LibraryFileName);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            var candidate = Path.Combine(baseDir, LibraryFileName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>Вызывает <c>agk_fh_generate_room</c> с готовой JSON-строкой запроса или конверта.</summary>
    public static bool TryGenerateRoomJson(
        string requestJson,
        out string? resultJson,
        out double elapsedMs,
        out string? error) =>
        TryInvokeJson(
            "agk_fh_generate_room",
            static b => b.GenerateRoom,
            requestJson,
            out resultJson,
            out elapsedMs,
            out error);

    /// <summary>Вызывает <c>agk_fh_route_floor</c> с JSON-графом этажа <c>FloorGraph</c>.</summary>
    public static bool TryRouteFloorJson(
        string graphJson,
        out string? resultJson,
        out double elapsedMs,
        out string? error) =>
        TryInvokeJson(
            "agk_fh_route_floor",
            static b => b.RouteFloor,
            graphJson,
            out resultJson,
            out elapsedMs,
            out error);

    /// <summary>Вызывает <c>agk_fh_prepare_revit_floor</c> с JSON (<c>FloorGraph</c> или <c>{ graph, layout }</c>).</summary>
    public static bool TryPrepareRevitFloorJson(
        string payloadJson,
        out string? resultJson,
        out double elapsedMs,
        out string? error) =>
        TryInvokeJson(
            "agk_fh_prepare_revit_floor",
            static b => b.PrepareRevitFloor,
            payloadJson,
            out resultJson,
            out elapsedMs,
            out error);

    /// <summary>Рассчитывает раскладку одного помещения через Rust-движок.</summary>
    public static bool TryGenerateRoom(
        FhRoomLayoutRequest request,
        bool runFullVerification,
        out FhRoomLayoutResult? result,
        out double elapsedMs,
        out string? error)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));

        result = null;
        elapsedMs = 0.0;

        string payloadJson;
        try
        {
            var reqJson = FloorHeatingJsonSerializer.SerializeRequest(request);
            payloadJson = "{\"request\":" + reqJson + ",\"runFullVerification\":" + (runFullVerification ? "true" : "false") + "}";
        }
        catch (Exception ex)
        {
            error = "SERIALIZE_ERROR: " + ex.Message;
            return false;
        }

        if (!TryGenerateRoomJson(payloadJson, out var resultJson, out elapsedMs, out error) || resultJson is null)
            return false;

        try
        {
            result = FloorHeatingJsonSerializer.DeserializeResult(resultJson);
            return true;
        }
        catch (Exception ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    /// <summary>Выполняет маршрутизацию этажа через Rust-движок.</summary>
    public static bool TryRouteFloor(
        FhFloorGraph graph,
        out FhFloorLayoutResult? result,
        out double elapsedMs,
        out string? error)
    {
        if (graph is null)
            throw new ArgumentNullException(nameof(graph));

        result = null;
        elapsedMs = 0.0;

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

        if (!TryRouteFloorJson(graphJson, out var resultJson, out elapsedMs, out error) || resultJson is null)
            return false;

        try
        {
            result = FloorHeatingJsonSerializer.DeserializeFloorResult(resultJson);
            return true;
        }
        catch (Exception ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Выполняет маршрутизацию и сборку жёсткого плана Revit из одного <see cref="FhFloorGraph"/> через Rust-движок.
    /// </summary>
    public static bool TryPrepareRevitFloor(
        FhFloorGraph graph,
        out FhRevitFloorPlan? plan,
        out double elapsedMs,
        out string? error)
    {
        if (graph is null)
            throw new ArgumentNullException(nameof(graph));

        plan = null;
        elapsedMs = 0.0;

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

        return TryPrepareRevitFloorFromJson(graphJson, out plan, out elapsedMs, out error);
    }

    /// <summary>
    /// Готовит жёсткий план Revit из пары <paramref name="graph"/> + <paramref name="layout"/> через Rust-движок.
    /// </summary>
    public static bool TryPrepareRevitFloor(
        FhFloorGraph graph,
        FhFloorLayoutResult layout,
        out FhRevitFloorPlan? plan,
        out double elapsedMs,
        out string? error)
    {
        if (graph is null)
            throw new ArgumentNullException(nameof(graph));
        if (layout is null)
            throw new ArgumentNullException(nameof(layout));

        plan = null;
        elapsedMs = 0.0;

        string payloadJson;
        try
        {
            var graphJson = FloorHeatingJsonSerializer.SerializeFloorGraph(graph);
            var layoutJson = FloorHeatingJsonSerializer.SerializeFloorResult(layout);
            payloadJson = "{\"graph\":" + graphJson + ",\"layout\":" + layoutJson + "}";
        }
        catch (Exception ex)
        {
            error = "SERIALIZE_ERROR: " + ex.Message;
            return false;
        }

        return TryPrepareRevitFloorFromJson(payloadJson, out plan, out elapsedMs, out error);
    }

    private static bool TryPrepareRevitFloorFromJson(
        string payloadJson,
        out FhRevitFloorPlan? plan,
        out double elapsedMs,
        out string? error)
    {
        plan = null;
        if (!TryPrepareRevitFloorJson(payloadJson, out var resultJson, out elapsedMs, out error) || resultJson is null)
            return false;

        try
        {
            plan = FloorHeatingJsonSerializer.DeserializeRevitFloorPlan(resultJson);
            return true;
        }
        catch (Exception ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    private static bool TryInvokeJson(
        string exportName,
        Func<NativeBinding, JsonCallDelegate> selector,
        string inputJson,
        out string? resultJson,
        out double elapsedMs,
        out string? error)
    {
        resultJson = null;
        elapsedMs = 0.0;
        error = null;

        if (inputJson is null)
        {
            error = "NULL_INPUT";
            return false;
        }

        var binding = BindingLazy.Value;
        if (binding is null)
        {
            error = "NATIVE_UNAVAILABLE";
            return false;
        }

        var inputPtr = IntPtr.Zero;
        var resultPtr = IntPtr.Zero;
        var startTicks = DateTime.UtcNow.Ticks;
        try
        {
            inputPtr = AllocateUtf8NullTerminated(inputJson);
            var fn = selector(binding);
            resultPtr = fn(inputPtr);
            if (resultPtr == IntPtr.Zero)
            {
                error = exportName + " вернула нулевой указатель";
                return false;
            }

            resultJson = ReadUtf8NullTerminated(resultPtr);
        }
        catch (Exception ex)
        {
            error = exportName + " исключение: " + ex.GetType().Name + ": " + ex.Message;
            resultJson = null;
            return false;
        }
        finally
        {
            if (resultPtr != IntPtr.Zero)
                binding.FreeBuffer(resultPtr);
            if (inputPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(inputPtr);
            elapsedMs = (DateTime.UtcNow.Ticks - startTicks) / (double)TimeSpan.TicksPerMillisecond;
        }

        var nativeError = TryExtractNativeError(resultJson);
        if (nativeError is not null)
        {
            error = nativeError;
            resultJson = null;
            return false;
        }

        return true;
    }

    /// <summary>Проверяет, не вернул ли FFI-фасад конверт ошибки вида <c>{"success":false,"error":"...","detail":"..."}</c>.</summary>
    private static string? TryExtractNativeError(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "EMPTY_NATIVE_RESPONSE";

        // Быстрая проверка подстроки позволяет не парсить крупный успешный JSON дважды.
        if (json.IndexOf("\"error\"", StringComparison.Ordinal) < 0)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (!root.TryGetProperty("success", out var successProp) || successProp.ValueKind != JsonValueKind.False)
                return null;
            if (!root.TryGetProperty("error", out var errorProp) || errorProp.ValueKind != JsonValueKind.String)
                return null;

            var code = errorProp.GetString() ?? "NATIVE_ERROR";
            var detail = root.TryGetProperty("detail", out var detailProp) && detailProp.ValueKind == JsonValueKind.String
                ? detailProp.GetString()
                : null;
            return string.IsNullOrWhiteSpace(detail) ? code : code + ": " + detail;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static NativeBinding? TryLoadBinding()
    {
        var libraryPath = ResolveLibraryPath();
        if (libraryPath is null)
        {
            SmartConLogger.Warn(
                "FloorHeating native engine: " + LibraryFileName +
                " не найдена рядом со сборкой [Action: проверьте наличие agk_fh_core.dll в папке плагина]");
            return null;
        }

        try
        {
            var handle = LoadNativeLibrary(libraryPath);
            if (handle == IntPtr.Zero)
            {
                SmartConLogger.Warn(
                    "FloorHeating native engine: не удалось загрузить " + Path.GetFileName(libraryPath) +
                    " [Action: проверьте разрядность x64 и целостность agk_fh_core.dll]");
                return null;
            }

            var versionFn = BindExport<VersionDelegate>(handle, "agk_fh_version");
            var freeFn = BindExport<FreeBufferDelegate>(handle, "agk_fh_free_buffer");
            var generateFn = BindExport<JsonCallDelegate>(handle, "agk_fh_generate_room");
            var routeFn = BindExport<JsonCallDelegate>(handle, "agk_fh_route_floor");
            var prepareFn = BindExport<JsonCallDelegate>(handle, "agk_fh_prepare_revit_floor");
            var licenseExports = TryBindLicenseExports(handle);

            var versionPtr = versionFn();
            var version = versionPtr != IntPtr.Zero ? ReadUtf8NullTerminated(versionPtr) : "unknown";

            SmartConLogger.Info(
                "FloorHeating native engine loaded: " + version + " (" + Path.GetFileName(libraryPath) +
                ", licensing=" + (licenseExports is not null ? "yes" : "legacy") + ")");
            return new NativeBinding(libraryPath, version, freeFn, generateFn, routeFn, prepareFn, licenseExports);
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "FloorHeating native engine: ошибка инициализации " + Path.GetFileName(libraryPath) + ": " +
                ex.GetType().Name + ": " + ex.Message +
                " [Action: пересоберите или обновите agk_fh_core.dll]");
            return null;
        }
    }

    private static TDelegate BindExport<TDelegate>(IntPtr handle, string exportName) where TDelegate : Delegate
    {
        var proc = GetExportAddress(handle, exportName);
        if (proc == IntPtr.Zero)
            throw new EntryPointNotFoundException("Экспорт '" + exportName + "' не найден в " + LibraryFileName + ".");
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(proc);
    }

    private static TDelegate? TryBindExport<TDelegate>(IntPtr handle, string exportName) where TDelegate : Delegate
    {
        var proc = GetExportAddress(handle, exportName);
        return proc == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<TDelegate>(proc);
    }

    /// <summary>Выделяет неуправляемый буфер с нуль-терминированной UTF-8 строкой (освобождать через <see cref="Marshal.FreeHGlobal"/>).</summary>
    private static IntPtr AllocateUtf8NullTerminated(string text)
    {
        var byteCount = Encoding.UTF8.GetByteCount(text);
        var buffer = Marshal.AllocHGlobal(byteCount + 1);
        var bytes = new byte[byteCount];
        Encoding.UTF8.GetBytes(text, 0, text.Length, bytes, 0);
        if (byteCount > 0)
            Marshal.Copy(bytes, 0, buffer, byteCount);
        Marshal.WriteByte(buffer, byteCount, 0);
        return buffer;
    }

    /// <summary>Читает нуль-терминированную UTF-8 строку из неуправляемого указателя (совместимо с <c>net48</c>).</summary>
    private static string ReadUtf8NullTerminated(IntPtr ptr)
    {
        var length = 0;
        while (Marshal.ReadByte(ptr, length) != 0)
            length++;

        if (length == 0)
            return string.Empty;

        var bytes = new byte[length];
        Marshal.Copy(ptr, bytes, 0, length);
        return Encoding.UTF8.GetString(bytes);
    }

#if NET8_0_OR_GREATER
    private static IntPtr LoadNativeLibrary(string fullPath) =>
        NativeLibrary.TryLoad(fullPath, out var handle) ? handle : IntPtr.Zero;

    private static IntPtr GetExportAddress(IntPtr handle, string exportName) =>
        NativeLibrary.TryGetExport(handle, exportName, out var proc) ? proc : IntPtr.Zero;
#else
    // Для net48 используем Win32 API напрямую (без NativeLibrary), с явным путём рядом со сборкой.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    private static IntPtr LoadNativeLibrary(string fullPath) => LoadLibraryW(fullPath);

    private static IntPtr GetExportAddress(IntPtr handle, string exportName) => GetProcAddress(handle, exportName);
#endif
}
