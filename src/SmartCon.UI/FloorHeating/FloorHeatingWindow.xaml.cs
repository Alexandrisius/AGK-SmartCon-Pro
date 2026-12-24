using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using SmartCon.Core.Logging;
using SmartCon.Core.Services.FloorHeating;

namespace SmartCon.UI.FloorHeating;

/// <summary>
/// Тонкое WPF-окно-хост с полноэкранным <c>WebView2</c> для расчёта, SVG-превью с анимацией
/// и генерации водяного тёплого пола. Весь интерфейс загружается автономно из встроенных ресурсов
/// сборки через виртуальный хост <c>https://smartcon.local/</c> (без локального HTTP-сервера).
/// На время холодного старта <c>msedgewebview2.exe</c> отображается нативный WPF-экран загрузки.
/// </summary>
public partial class FloorHeatingWindow : Window
{
    private const string VirtualHostName = "smartcon.local";
    private const string ResourcePrefix = "SmartCon.UI.FloorHeating.Web.";
    private const string SupportTelegramUrl = "https://t.me/KlimovichAlexandr";
    private static readonly string[] WebFiles = { "index.html", "styles.css", "svg-viewer.js", "pie-editor.js", "app.js" };

    // Общая среда WebView2 на сессию Revit — повторное открытие окна происходит заметно быстрее.
    private static readonly object EnvLock = new();
    private static Task<CoreWebView2Environment>? _sharedEnvTask;
    private static bool _assetsExtractedForProcess;

    // Win32-вызовы для гарантированного возврата фокуса окну Revit при закрытии немодального окна с WebView2.
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private readonly IFloorHeatingWindowHost _host;
    private DispatcherTimer? _revealFallbackTimer;
    private IntPtr _ownerHandle;
    private bool _initialized;
    private bool _isClosed;
    private bool _browserRevealed;

    /// <summary>Создаёт окно тёплого пола с привязанным провайдером Revit-операций.</summary>
    public FloorHeatingWindow(IFloorHeatingWindowHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        InitializeComponent();
        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Сбрасываем Owner до уничтожения окна и WebView2 (SO #19156373, Jeremy Tammik tbc/a/1591):
        // предотвращает сворачивание Revit или его уход за другие окна при закрытии дочернего HwndHost.
        try
        {
            var helper = new WindowInteropHelper(this);
            if (helper.Owner != IntPtr.Zero)
            {
                _ownerHandle = helper.Owner;
                helper.Owner = IntPtr.Zero;
            }
            RestoreOwnerForeground();
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("FloorHeatingWindow OnClosing focus warning: " + ex.Message);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _revealFallbackTimer?.Stop();
        _revealFallbackTimer = null;
        try
        {
            if (Browser.CoreWebView2 is not null)
            {
                Browser.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
                Browser.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
            }
            Browser.Dispose();
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("WebView2 dispose warning: " + ex.Message);
        }
        // Повторно возвращаем фокус Revit на случай, если Dispose дочернего HWND msedgewebview2 сдвинул Z-order.
        RestoreOwnerForeground();
    }

    /// <summary>Возвращает передний план окну-владельцу (Revit), не разворачивая его, если пользователь сам его свернул.</summary>
    private void RestoreOwnerForeground()
    {
        try
        {
            if (_ownerHandle == IntPtr.Zero || IsIconic(_ownerHandle)) return;
            if (GetForegroundWindow() == _ownerHandle) return;
            SetForegroundWindow(_ownerHandle);
            BringWindowToTop(_ownerHandle);
        }
        catch (Exception ex)
        {
            SmartConLogger.Debug("RestoreOwnerForeground warning: " + ex.Message);
        }
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        _ownerHandle = new WindowInteropHelper(this).Owner;
        CenterOnWorkArea();
        StartSpinnerAnimation();

        try
        {
            var localRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AGK", "SmartCon");
            var userDataFolder = Path.Combine(localRoot, "WebView2");
#if NET8_0_OR_GREATER
            var processId = Environment.ProcessId;
#else
            var processId = System.Diagnostics.Process.GetCurrentProcess().Id;
#endif
            var webFolder = Path.Combine(localRoot, "FloorHeatingWeb", "p_" + processId);
            Directory.CreateDirectory(userDataFolder);
            EnsureWebAssetsExtracted(webFolder);

            SetLoadingText("Запуск графического движка…");
            var env = await GetOrCreateEnvironmentAsync(userDataFolder);
            if (_isClosed) return;

            Browser.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 18, 22, 29);
            await Browser.EnsureCoreWebView2Async(env);
            if (_isClosed) return;

            SetLoadingText("Загрузка интерфейса…");
            var core = Browser.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = true;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += OnNavigationCompleted;
            core.SetVirtualHostNameToFolderMapping(
                VirtualHostName,
                webFolder,
                CoreWebView2HostResourceAccessKind.Allow);

            core.Navigate("https://" + VirtualHostName + "/index.html");
        }
        catch (Exception ex)
        {
            SmartConLogger.Error("WebView2 init FAILED: " + ex.Message + " [Action: установите WebView2 Runtime]");
            if (_isClosed) return;
            StopSpinnerAndHideOverlay();
            Browser.Visibility = Visibility.Collapsed;
            FallbackPanel.Visibility = Visibility.Visible;
            FallbackMessage.Text = ex.GetType().Name + ": " + ex.Message;
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_isClosed || _browserRevealed) return;
        SetLoadingText("Подготовка плана этажа…");
        // Страховка: если JS не пришлёт 'ready' за 3.5 секунды, всё равно раскрываем WebView2.
        _revealFallbackTimer?.Stop();
        _revealFallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3500) };
        _revealFallbackTimer.Tick += (_, _) => RevealBrowser();
        _revealFallbackTimer.Start();
    }

    private void CenterOnWorkArea()
    {
        // Гарантируем открытие строго по центру экрана (в Revit при Owner окно иногда уходит в левый верхний угол).
        var wa = SystemParameters.WorkArea;
        if (Width > wa.Width) Width = wa.Width * 0.94;
        if (Height > wa.Height) Height = wa.Height * 0.94;
        Left = wa.Left + (wa.Width - Width) * 0.5;
        Top = wa.Top + (wa.Height - Height) * 0.5;
    }

    private void StartSpinnerAnimation()
    {
        var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(950))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    private void SetLoadingText(string text)
    {
        if (_isClosed || _browserRevealed) return;
        LoadingStatusText.Text = text;
    }

    private void RevealBrowser()
    {
        if (_isClosed || _browserRevealed) return;
        _browserRevealed = true;
        _revealFallbackTimer?.Stop();
        _revealFallbackTimer = null;
        Browser.Visibility = Visibility.Visible;
        StopSpinnerAndHideOverlay();
    }

    private void StopSpinnerAndHideOverlay()
    {
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        LoadingOverlay.Visibility = Visibility.Collapsed;
    }

    private static Task<CoreWebView2Environment> GetOrCreateEnvironmentAsync(string userDataFolder)
    {
        lock (EnvLock)
        {
            if (_sharedEnvTask is null || _sharedEnvTask.IsFaulted || _sharedEnvTask.IsCanceled)
                _sharedEnvTask = CoreWebView2Environment.CreateAsync(browserExecutableFolder: null, userDataFolder: userDataFolder);
            return _sharedEnvTask;
        }
    }

    private static void EnsureWebAssetsExtracted(string targetDir)
    {
        lock (EnvLock)
        {
            if (_assetsExtractedForProcess && Directory.Exists(targetDir))
            {
                var allExist = true;
                for (var i = 0; i < WebFiles.Length; i++)
                {
                    if (!File.Exists(Path.Combine(targetDir, WebFiles[i])))
                    {
                        allExist = false;
                        break;
                    }
                }
                if (allExist) return;
            }
            ExtractEmbeddedWebAssets(targetDir);
            _assetsExtractedForProcess = true;
        }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        FhUiBridgeRequest? req = null;
        try
        {
            var rawJson = e.TryGetWebMessageAsString();
            if (string.IsNullOrWhiteSpace(rawJson)) return;
            req = FloorHeatingJsonSerializer.DeserializeAny<FhUiBridgeRequest>(rawJson);

            var resp = await DispatchAsync(req);
            if (!_isClosed) PostJson(resp);
        }
        catch (OperationCanceledException)
        {
            // Предыдущий расчёт штатно отменён новым действием пользователя — не засоряем лог.
            if (!_isClosed)
            {
                PostJson(new FhUiBridgeResponse
                {
                    RequestId = req?.RequestId ?? string.Empty,
                    Action = req?.Action ?? string.Empty,
                    Ok = false,
                    Error = "CANCELLED"
                });
            }
        }
        catch (Exception ex)
        {
            SmartConLogger.Warn("FloorHeating WebView2 bridge error: " + ex.Message + " [Action: проверьте параметры и повторите действие]");
            if (!_isClosed)
            {
                PostJson(new FhUiBridgeResponse
                {
                    RequestId = req?.RequestId ?? string.Empty,
                    Action = req?.Action ?? string.Empty,
                    Ok = false,
                    Error = ex.Message
                });
            }
        }
    }

    private async Task<FhUiBridgeResponse> DispatchAsync(FhUiBridgeRequest req)
    {
        var rawAction = req.Action ?? string.Empty;
        var action = rawAction.Trim().ToLowerInvariant();
        switch (action)
        {
            case "ready":
            {
                RevealBrowser();
                return new FhUiBridgeResponse { RequestId = req.RequestId, Action = rawAction, Ok = true };
            }
            case "init":
            {
                var init = await _host.GetInitPayloadAsync();
                return new FhUiBridgeResponse { RequestId = req.RequestId, Action = rawAction, Ok = true, InitPayload = init };
            }
            case "compute":
            {
                var settings = req.Settings ?? throw new InvalidOperationException("Отсутствуют настройки проекта.");
                var compute = await _host.ComputeAsync(settings);
                return new FhUiBridgeResponse { RequestId = req.RequestId, Action = rawAction, Ok = true, ComputePayload = compute };
            }
            case "save":
            {
                var settings = req.Settings ?? throw new InvalidOperationException("Отсутствуют настройки проекта.");
                var msg = await _host.SaveSettingsAsync(settings);
                return new FhUiBridgeResponse { RequestId = req.RequestId, Action = rawAction, Ok = true, Message = msg };
            }
            case "repick":
            {
                var init = await _host.RepickElementsAsync();
                return new FhUiBridgeResponse { RequestId = req.RequestId, Action = rawAction, Ok = true, InitPayload = init };
            }
            case "pickcollector":
            {
                // Временно скрываем окно WebView2, чтобы пользователь свободно кликнул коллектор в модели Revit.
                if (!_isClosed) Hide();
                try
                {
                    var col = await _host.PickCollectorAsync();
                    return new FhUiBridgeResponse
                    {
                        RequestId = req.RequestId,
                        Action = rawAction,
                        Ok = true,
                        CollectorPayload = col,
                        Message = col is not null
                            ? "Выбран коллектор «" + col.DisplayName + "» (" + (col.MaxCircuits ?? 12) + " конт.)."
                            : "Выбор коллектора отменён."
                    };
                }
                finally
                {
                    if (!_isClosed)
                    {
                        Show();
                        Activate();
                    }
                }
            }
            case "build":
            {
                var settings = req.Settings ?? throw new InvalidOperationException("Отсутствуют настройки проекта.");
                var compute = await _host.BuildInRevitAsync(settings);
                if (!string.IsNullOrEmpty(compute.LicenseErrorCode))
                {
                    return new FhUiBridgeResponse
                    {
                        RequestId = req.RequestId,
                        Action = rawAction,
                        Ok = false,
                        ErrorCode = compute.LicenseErrorCode,
                        Error = compute.StatusMessage ?? compute.LicenseStatus?.Detail ?? compute.LicenseErrorCode,
                        LicenseStatus = compute.LicenseStatus,
                        ComputePayload = compute
                    };
                }
                return new FhUiBridgeResponse
                {
                    RequestId = req.RequestId,
                    Action = rawAction,
                    Ok = true,
                    ComputePayload = compute,
                    LicenseStatus = compute.LicenseStatus,
                    Message = compute.StatusMessage
                };
            }
            case "licensestatus":
            {
                var status = await _host.GetLicenseStatusAsync();
                return new FhUiBridgeResponse
                {
                    RequestId = req.RequestId,
                    Action = rawAction,
                    Ok = true,
                    LicenseStatus = status
                };
            }
            case "licenserequest":
            {
                var requestResult = await _host.CreateLicenseRequestAsync();
                return new FhUiBridgeResponse
                {
                    RequestId = req.RequestId,
                    Action = rawAction,
                    Ok = requestResult.Success,
                    ErrorCode = requestResult.Error,
                    Error = requestResult.Detail ?? requestResult.Error,
                    LicenseRequestPayload = requestResult
                };
            }
            case "licenseactivate":
            {
                var status = await _host.ActivateLicenseAsync(req.LicenseCode ?? string.Empty);
                return new FhUiBridgeResponse
                {
                    RequestId = req.RequestId,
                    Action = rawAction,
                    Ok = status.Active,
                    ErrorCode = status.Active ? null : status.Error,
                    Error = status.Active ? null : (status.Detail ?? status.Error),
                    LicenseStatus = status,
                    Message = status.Active ? "Лицензия активирована!" : null
                };
            }
            case "opentelegram":
            {
                // Открываем только жёстко зафиксированную ссылку поддержки в системном браузере/Telegram.
                Process.Start(new ProcessStartInfo
                {
                    FileName = SupportTelegramUrl,
                    UseShellExecute = true
                });
                return new FhUiBridgeResponse { RequestId = req.RequestId, Action = rawAction, Ok = true };
            }
            case "clear":
            {
                var msg = await _host.ClearGeneratedAsync();
                return new FhUiBridgeResponse { RequestId = req.RequestId, Action = rawAction, Ok = true, Message = msg };
            }
            case "exportjson":
            {
                var settings = req.Settings ?? throw new InvalidOperationException("Отсутствуют настройки проекта.");
                var path = await _host.ExportJsonDumpAsync(settings);
                return new FhUiBridgeResponse { RequestId = req.RequestId, Action = rawAction, Ok = true, Message = path };
            }
            default:
                throw new InvalidOperationException("Неизвестное действие моста WebView2: " + rawAction);
        }
    }

    private void PostJson(FhUiBridgeResponse response)
    {
        if (_isClosed) return;
        try
        {
            var core = Browser.CoreWebView2;
            if (core is null) return;
            var json = FloorHeatingJsonSerializer.SerializeAny(response, indented: false);
            core.PostWebMessageAsString(json);
        }
        catch (ObjectDisposedException)
        {
            // Окно уже закрывается — безопасно игнорируем отправку ответа.
        }
        catch (InvalidOperationException)
        {
            // Контрол WebView2 уже отвязан от визуального дерева.
        }
    }

    private static void ExtractEmbeddedWebAssets(string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        var asm = Assembly.GetExecutingAssembly();
        for (var i = 0; i < WebFiles.Length; i++)
        {
            var fileName = WebFiles[i];
            using var stream = asm.GetManifestResourceStream(ResourcePrefix + fileName);
            if (stream is null)
                throw new InvalidOperationException("Не найден встроенный ресурс WebView2: " + ResourcePrefix + fileName);

            var destPath = Path.Combine(targetDir, fileName);
            using var fs = File.Create(destPath);
            stream.CopyTo(fs);
        }
    }
}
