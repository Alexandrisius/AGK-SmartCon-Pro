using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Потокобезопасная P/Invoke-обёртка над нативным Rust-ядром расчёта тёплого пола (<c>agk_fh_core.dll</c>, C-ABI v2).
/// Совместима с <c>net48</c> (Revit 2019–2024) и <c>net8.0-windows</c> (Revit 2025–2026).
/// Использует единый минимальный диспетчер экспортов <c>agk_fh_exec(op, arg1, arg2)</c> и <c>agk_fh_free(ptr)</c>.
/// Библиотека загружается строго рядом со сборкой <c>SmartCon.Core.dll</c>, независимо от рабочей директории <c>Revit.exe</c>.
/// </summary>
public static partial class NativeFloorHeatingBridge
{
    /// <summary>Имя нативной библиотеки Rust-ядра тёплого пола.</summary>
    public const string LibraryFileName = "agk_fh_core.dll";

    // Коды операций единого C-ABI v2 диспетчера `agk_fh_exec(op, arg1, arg2)`.
    private const uint OpVersion = 0x1001;
    private const uint OpPreviewRoom = 0x2011;
    private const uint OpPreviewFloor = 0x2021;
    private const uint OpPrepareRevitFloor = 0x3031;
    private const uint OpLicRequest = 0x4011;
    private const uint OpLicActivate = 0x4021;
    private const uint OpLicStatus = 0x4031;
    private const uint OpLicClear = 0x4041;
    private const uint OpLicSetPath = 0x4051;

    /// <summary>Делегат единой точки входа <c>agk_fh_exec(op, arg1, arg2)</c>.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ExecDelegate(uint op, IntPtr arg1, IntPtr arg2);

    /// <summary>Делегат освобождения UTF-8 буфера <c>agk_fh_free(ptr)</c>, выделенного аллокатором Rust.</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeBufferDelegate(IntPtr ptr);

    /// <summary>Кэшированные указатели на функции загруженной нативной библиотеки.</summary>
    private sealed class NativeBinding
    {
        /// <summary>Полный путь, с которого реально загружена DLL.</summary>
        public string LibraryPath { get; }

        /// <summary>Строка версии, полученная через <c>OpVersion</c>.</summary>
        public string Version { get; }

        /// <summary>Единый диспетчер операций <c>agk_fh_exec</c>.</summary>
        public ExecDelegate Exec { get; }

        /// <summary>Освободитель буферов <c>agk_fh_free</c>.</summary>
        public FreeBufferDelegate FreeBuffer { get; }

        /// <summary>В C-ABI v2 встроенное лицензирование Ed25519 присутствует всегда.</summary>
        public bool HasLicenseExports => true;

        public NativeBinding(string libraryPath, string version, ExecDelegate exec, FreeBufferDelegate freeBuffer)
        {
            LibraryPath = libraryPath;
            Version = version;
            Exec = exec;
            FreeBuffer = freeBuffer;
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

    /// <summary>Вызывает бесплатное превью комнаты (<c>OpPreviewRoom</c>) с JSON-запросом.</summary>
    public static bool TryGenerateRoomJson(
        string requestJson,
        out string? resultJson,
        out double elapsedMs,
        out string? error) =>
        TryExecJson(OpPreviewRoom, requestJson, null, out resultJson, out elapsedMs, out error);

    /// <summary>Вызывает бесплатное превью этажа (<c>OpPreviewFloor</c>) с JSON-графом этажа <c>FloorGraph</c>.</summary>
    public static bool TryRouteFloorJson(
        string graphJson,
        out string? resultJson,
        out double elapsedMs,
        out string? error) =>
        TryExecJson(OpPreviewFloor, graphJson, null, out resultJson, out elapsedMs, out error);

    /// <summary>Вызывает платную подготовку жёсткого плана Revit (<c>OpPrepareRevitFloor</c>) с JSON <c>FloorGraph</c>.</summary>
    public static bool TryPrepareRevitFloorJson(
        string payloadJson,
        out string? resultJson,
        out double elapsedMs,
        out string? error) =>
        TryExecJson(OpPrepareRevitFloor, payloadJson, null, out resultJson, out elapsedMs, out error);

    /// <summary>Рассчитывает бесплатное превью раскладки одного помещения через Rust-движок.</summary>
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
            var parsed = FloorHeatingJsonSerializer.DeserializeResult(resultJson);
            result = FloorHeatingDiagnosticLocalizer.LocalizeRoomResult(parsed);
            return true;
        }
        catch (Exception ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    /// <summary>Выполняет бесплатное превью маршрутизации этажа через Rust-движок (с точными сводками гидравлики).</summary>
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

    /// <summary>
    /// Выполняет платную маршрутизацию и сборку жёсткого плана Revit из <see cref="FhFloorGraph"/> через Rust-движок.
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
    /// Готовит жёсткий план Revit по исходному <paramref name="graph"/> (игнорируя санитизированный превью-<paramref name="layout"/>).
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

        // Передаём чистый FloorGraph: ядро внутри лицензированного вызова пересчитывает точные CAD-примитивы с нуля.
        return TryPrepareRevitFloor(graph, out plan, out elapsedMs, out error);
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
            var parsed = FloorHeatingJsonSerializer.DeserializeRevitFloorPlan(resultJson);
            plan = FloorHeatingDiagnosticLocalizer.LocalizeRevitFloorPlan(parsed);
            return true;
        }
        catch (Exception ex)
        {
            error = "DESERIALIZE_ERROR: " + ex.Message;
            return false;
        }
    }

    private static bool TryExecJson(
        uint op,
        string? arg1,
        string? arg2,
        out string? resultJson,
        out double elapsedMs,
        out string? error)
    {
        resultJson = null;
        elapsedMs = 0.0;
        error = null;

        var binding = BindingLazy.Value;
        if (binding is null)
        {
            error = "NATIVE_UNAVAILABLE";
            return false;
        }

        if (!TryExecRaw(binding, op, arg1, arg2, out var rawJson, out elapsedMs, out error) || rawJson is null)
            return false;

        var nativeError = TryExtractNativeError(rawJson);
        if (nativeError is not null)
        {
            error = nativeError;
            resultJson = null;
            return false;
        }

        resultJson = rawJson;
        return true;
    }

    private static bool TryExecRaw(
        NativeBinding binding,
        uint op,
        string? arg1,
        string? arg2,
        out string? resultJson,
        out double elapsedMs,
        out string? error)
    {
        resultJson = null;
        elapsedMs = 0.0;
        error = null;

        var ptr1 = IntPtr.Zero;
        var ptr2 = IntPtr.Zero;
        var resultPtr = IntPtr.Zero;
        var startTicks = DateTime.UtcNow.Ticks;
        try
        {
            if (arg1 is not null)
                ptr1 = AllocateUtf8NullTerminated(arg1);
            if (arg2 is not null)
                ptr2 = AllocateUtf8NullTerminated(arg2);

            resultPtr = binding.Exec(op, ptr1, ptr2);
            if (resultPtr == IntPtr.Zero)
            {
                error = "agk_fh_exec вернула нулевой указатель";
                return false;
            }

            resultJson = ReadUtf8NullTerminated(resultPtr);
            return true;
        }
        catch (Exception ex)
        {
            error = "agk_fh_exec исключение: " + ex.GetType().Name + ": " + ex.Message;
            resultJson = null;
            return false;
        }
        finally
        {
            if (resultPtr != IntPtr.Zero)
                binding.FreeBuffer(resultPtr);
            if (ptr2 != IntPtr.Zero)
                Marshal.FreeHGlobal(ptr2);
            if (ptr1 != IntPtr.Zero)
                Marshal.FreeHGlobal(ptr1);
            elapsedMs = (DateTime.UtcNow.Ticks - startTicks) / (double)TimeSpan.TicksPerMillisecond;
        }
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
            var rawDetail = root.TryGetProperty("detail", out var detailProp) && detailProp.ValueKind == JsonValueKind.String
                ? detailProp.GetString()
                : null;

            // В релизной stealth-DLL `detail` может быть пустым либо содержать код `PREPARE_*` — восстанавливаем русский текст.
            var detail = string.Equals(code, "PREPARE_ERROR", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(rawDetail)
                ? FloorHeatingDiagnosticLocalizer.LocalizeErrorCode(rawDetail)
                : FloorHeatingDiagnosticLocalizer.LocalizeErrorCode(code, rawDetail);

            return string.IsNullOrWhiteSpace(detail) || string.Equals(detail, code, StringComparison.Ordinal)
                ? code
                : code + ": " + detail;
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

            var execFn = BindExport<ExecDelegate>(handle, "agk_fh_exec");
            var freeFn = BindExport<FreeBufferDelegate>(handle, "agk_fh_free");

            var tempBinding = new NativeBinding(libraryPath, "unknown", execFn, freeFn);
            var version = "unknown";
            if (TryExecRaw(tempBinding, OpVersion, null, null, out var verJson, out _, out _) && !string.IsNullOrWhiteSpace(verJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(verJson!);
                    if (doc.RootElement.TryGetProperty("version", out var vProp) && vProp.ValueKind == JsonValueKind.String)
                        version = vProp.GetString() ?? "unknown";
                }
                catch (JsonException) { /* оставляем unknown */ }
            }

            SmartConLogger.Info(
                "FloorHeating native engine loaded: " + version + " (" + Path.GetFileName(libraryPath) + ", abi=v2)");
            return new NativeBinding(libraryPath, version, execFn, freeFn);
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn(
                "FloorHeating native engine: ошибка инициализации " + Path.GetFileName(libraryPath) + ": " +
                ex.GetType().Name + ": " + ex.Message +
                " [Action: пересоберите или обновите agk_fh_core.dll до ABI v2]");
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
