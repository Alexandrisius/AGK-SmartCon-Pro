using System.Globalization;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using SmartCon.Core.Compatibility;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services;
using SmartCon.Core.Services.FloorHeating;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Revit.FloorHeating;
using SmartCon.UI.FloorHeating;

namespace SmartCon.App.Commands;

/// <summary>
/// Посредник между немодальным окном <see cref="FloorHeatingWindow"/> (<c>WebView2</c>)
/// и контекстом Revit API (через <see cref="ExternalEvent"/> для всех операций чтения/записи документа).
/// Привязан к конкретному <see cref="Document"/> — операции отклоняются, если пользователь переключил вкладку.
/// </summary>
internal sealed partial class FloorHeatingWindowHost : IFloorHeatingWindowHost, IDisposable
{
    private const string ActiveGenerationTag = "SC.FH.Active";

    private readonly object _stateLock = new();
    private readonly Document _targetDoc;
    private readonly ITransactionService _txService;
    private readonly IFloorHeatingCoreAdapter _adapter;

    /// <summary>Персистентная сессия инкрементального кэша этажа (<c>FM-07</c>) на время жизни окна.</summary>
    private readonly IFloorPreviewSession? _previewSession;
    private readonly IFloorHeatingFamilyProvider _familyProvider;
    private readonly IFloorHeatingLayoutBuilder _builder;
    private readonly ActionExternalEventHandler _eventHandler;
    private readonly ExternalEvent? _externalEvent;

    private List<FhUiRoomSnapshot> _rooms = new();
    private List<FhDoorPortal> _doors = new();
    private FhSpatialKind _spatialKind = FhSpatialKind.Room;
    private List<long> _elementIds = new();
    private FhProjectSettings _settings = new();
    private FhRevitSpecSummary? _lastRevitSpec;
    private Dictionary<string, double>? _lastResolvedPitches;
    private IReadOnlyList<string> _pipeTypes = Array.Empty<string>();
    private IReadOnlyList<string> _systemTypes = Array.Empty<string>();
    private IReadOnlyList<FhUiPipeTypeInfo> _pipeTypeInfos = Array.Empty<FhUiPipeTypeInfo>();
    private IReadOnlyList<FhUiSystemTypeInfo> _systemTypeInfos = Array.Empty<FhUiSystemTypeInfo>();
    private string? _suggestedSupplySystemName;
    private string? _suggestedReturnSystemName;
    private string _documentTitle = string.Empty;
    private string? _activeLevelName;
    private CancellationTokenSource? _activeComputeCts;
    private bool _disposed;

    /// <summary>Создаёт хост окна тёплого пола с DI-сервисами и начальным выбором помещений/пространств.</summary>
    public FloorHeatingWindowHost(
        UIApplication uiApp,
        ITransactionService txService,
        IFloorHeatingCoreAdapter adapter,
        IFloorHeatingFamilyProvider familyProvider,
        IFloorHeatingLayoutBuilder layoutBuilder,
        List<SpatialElement> initialElements,
        FhSpatialKind initialKind)
    {
        _txService = txService ?? throw new ArgumentNullException(nameof(txService));
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _familyProvider = familyProvider ?? throw new ArgumentNullException(nameof(familyProvider));
        _builder = layoutBuilder ?? throw new ArgumentNullException(nameof(layoutBuilder));
        _eventHandler = new ActionExternalEventHandler();

        try
        {
            _externalEvent = ExternalEvent.Create(_eventHandler);
            _previewSession = _adapter.CreatePreviewSession();
            _targetDoc = uiApp.ActiveUIDocument.Document;
            _documentTitle = _targetDoc.Title;
            _activeLevelName = uiApp.ActiveUIDocument.ActiveView?.GenLevel?.Name;
            _settings = FloorHeatingProjectStorage.Load(_targetDoc);
            RefreshDocumentPipingInfo(_targetDoc);
            CaptureSpatialSnapshot(_targetDoc, initialElements, initialKind);
            _lastRevitSpec = TryReadExistingSpec(_targetDoc);
        }
        catch
        {
            // Гарантируем освобождение нативной сессии кэша и ExternalEvent при любом сбое инициализации.
            Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public Task<FhUiInitPayload> GetInitPayloadAsync()
    {
        lock (_stateLock)
            return Task.FromResult(BuildInitPayloadLocked());
    }

    /// <inheritdoc />
    public Task<FhUiComputeResponse> ComputeAsync(FhProjectSettings settings)
    {
        List<FhUiRoomSnapshot> roomsSnap;
        List<FhDoorPortal> doorsSnap;
        FhRevitSpecSummary? revitSpecSnap;
        CancellationToken ct;
        CancellationTokenSource? prev;
        lock (_stateLock)
        {
            if (_disposed)
                return Task.FromCanceled<FhUiComputeResponse>(new CancellationToken(canceled: true));

            _settings = settings;
            roomsSnap = new List<FhUiRoomSnapshot>(_rooms);
            doorsSnap = new List<FhDoorPortal>(_doors);
            revitSpecSnap = _lastRevitSpec;
            prev = _activeComputeCts;
            var cts = new CancellationTokenSource();
            ct = cts.Token;
            _activeComputeCts = cts;
        }
        try { prev?.Cancel(); prev?.Dispose(); } catch { /* старый расчёт мог уже завершиться */ }

        return Task.Run(() => ComputeInternal(settings, roomsSnap, doorsSnap, revitSpecSnap, prepareRevitPlan: false, ct).Response, ct);
    }

    /// <inheritdoc />
    public async Task<string> SaveSettingsAsync(FhProjectSettings settings)
    {
        FhProjectSettings toSave;
        lock (_stateLock)
        {
            toSave = settings with
            {
                SpatialKind = _spatialKind,
                SelectedElementIds = new List<long>(_elementIds)
            };
            _settings = toSave;
        }

        return await RunInRevitAsync(doc =>
        {
            FloorHeatingProjectStorage.Save(doc, _txService, toSave);
            return "Настройки сохранены в проекте Revit (" + toSave.Rooms.Count.ToString(CultureInfo.InvariantCulture) + " комн.).";
        });
    }

    /// <inheritdoc />
    public async Task<FhUiInitPayload> RepickElementsAsync()
    {
        return await RunInRevitUiAsync(uiDoc =>
        {
            var (elems, kind, cancelled) = FloorHeatingSelectionHelper.PickOrUseSelected(uiDoc, forceRepick: true);
            CancellationTokenSource? prevCts = null;
            var needClearSession = false;
            FhUiInitPayload payload;
            lock (_stateLock)
            {
                if (!cancelled && elems.Count > 0)
                {
                    prevCts = _activeComputeCts;
                    _activeComputeCts = null;
                    RefreshDocumentPipingInfo(uiDoc.Document);
                    CaptureSpatialSnapshot(uiDoc.Document, elems, kind);
                    _activeLevelName = uiDoc.ActiveView?.GenLevel?.Name ?? _activeLevelName;
                    _lastRevitSpec = TryReadExistingSpec(uiDoc.Document);
                    needClearSession = true;
                }
                payload = BuildInitPayloadLocked();
            }
            // Отменяем старый фоновый расчёт и сбрасываем сессию кэша вне _stateLock (без блокировки UI Revit).
            try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { /* старый расчёт мог уже завершиться */ }
            if (needClearSession)
                _previewSession?.Clear();
            return payload;
        });
    }

    /// <inheritdoc />
    public async Task<FhCollectorSettings?> PickCollectorAsync()
    {
        List<(string RoomId, IReadOnlyList<FhPoint> Boundary)> roomBounds;
        lock (_stateLock)
        {
            roomBounds = _rooms.Select(r => (r.RoomId, r.Boundary)).ToList();
        }

        return await RunInRevitUiAsync(uiDoc =>
            FloorHeatingCollectorConnector.PickAndAnalyze(uiDoc, roomBounds));
    }

    /// <inheritdoc />
    public async Task<FhUiComputeResponse> BuildInRevitAsync(FhProjectSettings settings)
    {
        // Быстрая проверка лицензии до запуска расчёта и любых транзакций Revit.
        var initialLicense = ReadCurrentLicenseStatus();
        if (initialLicense.SupportsLicensing && !initialLicense.Active)
        {
            SmartConLogger.Info(
                "FloorHeating build blocked by license: " + (initialLicense.Error ?? FhLicenseErrorCodes.Required));
            return new FhUiComputeResponse
            {
                LicenseStatus = initialLicense,
                LicenseErrorCode = initialLicense.Error ?? FhLicenseErrorCodes.Required,
                StatusMessage = initialLicense.Detail ?? "Для построения 3D-модели в Revit требуется активированная лицензия."
            };
        }

        FhProjectSettings toBuild;
        List<FhUiRoomSnapshot> roomsSnap;
        List<FhDoorPortal> doorsSnap;
        string? levelName;
        lock (_stateLock)
        {
            toBuild = settings with
            {
                SpatialKind = _spatialKind,
                SelectedElementIds = new List<long>(_elementIds)
            };
            _settings = toBuild;
            roomsSnap = new List<FhUiRoomSnapshot>(_rooms);
            doorsSnap = new List<FhDoorPortal>(_doors);
            levelName = _activeLevelName;
        }

        var (computed, output) = await Task.Run(() => ComputeInternal(toBuild, roomsSnap, doorsSnap, revitSpec: null, prepareRevitPlan: true));
        if (output is null)
            return computed with { StatusMessage = "Нет геометрии для построения." };

        // Не откатываемся молча на старый BuildFromFloorLayout без вертикальных переходов:
        // это приводит к разрывам между транзитами и контурами и ошибкам сети в Revit.
        if (output.RevitPlan is null || output.RevitPlan.Circuits.Count == 0)
        {
            if (FhLicenseErrorCodes.IsLicenseError(output.RevitPrepareError))
            {
                var freshLicense = ReadCurrentLicenseStatus();
                var licCode = FhLicenseErrorCodes.ExtractCode(output.RevitPrepareError) ?? freshLicense.Error ?? FhLicenseErrorCodes.Required;
                var licDetail = FhLicenseErrorCodes.ExtractDetail(output.RevitPrepareError) ?? freshLicense.Detail ?? "Требуется активированная лицензия.";
                return computed with
                {
                    LicenseStatus = freshLicense,
                    LicenseErrorCode = licCode,
                    StatusMessage = licDetail
                };
            }

            var reason = output.RevitPrepareError;
            if (string.IsNullOrWhiteSpace(reason))
            {
                var errDiag = output.Layout.Diagnostics.FirstOrDefault(d => d.Severity == FhDiagnosticSeverity.Error)
                              ?? (output.Layout.Diagnostics.Count > 0 ? output.Layout.Diagnostics[0] : null);
                reason = errDiag is not null
                    ? DescribeBuildBlockReason(errDiag)
                    : "алгоритм не смог подготовить безопасную схему труб и вертикальных переходов.";
            }
            SmartConLogger.Warn(
                "Построение в Revit отменено: нет валидного RevitFloorPlan (" + reason +
                ") [Action: проверьте замечания в окне тёплого пола и повторите построение]");
            return computed with
            {
                StatusMessage = "Построение отменено — " + reason
            };
        }

        var (statusMsg, revitSpec) = await RunInRevitAsync(doc =>
        {
            var savedSettings = toBuild with { RevitPipingConfigured = true };
            FloorHeatingProjectStorage.Save(doc, _txService, savedSettings);
            _builder.ClearGenerated(doc, ActiveGenerationTag);
            if (_familyProvider is RevitFloorHeatingFamilyProvider concreteProvider)
                FloorHeatingEmbeddedFamilies.EnsureAllLoaded(doc, concreteProvider, savedSettings.PipeTypeName);

            var buildOpts = new FhBuildOptions
            {
                PipeDiameterMm = savedSettings.PipeOuterDiameterMm,
                ElevationOffsetMm = savedSettings.ElevationOffsetMm,
                PipeTypeName = savedSettings.PipeTypeName,
                PipingSystemTypeName = savedSettings.PipingSystemTypeName,
                ReturnPipingSystemTypeName = savedSettings.ReturnPipingSystemTypeName,
                LevelName = levelName,
                UTurnFamilyName = FloorHeatingEmbeddedFamilies.UTurnFamilyName,
                CreateElbows = true,
                RequireFullyRigidBuild = false,
                SpecialBendMode = FhSpecialBendMode.UTurnFamily,
                GenerationTag = ActiveGenerationTag,
                WriteLegacyCommentTag = false
            };

            SmartConLogger.Info(
                "FloorHeating build start (BuildFloorPlan): circuits=" + output.RevitPlan.Circuits.Count +
                ", vTransitions=" + output.RevitPlan.Circuits.Sum(c => c.Transitions.Count) +
                ", rigid=" + output.RevitPlan.IsFullyRigidRevitBuild +
                ", pipeType='" + (string.IsNullOrWhiteSpace(savedSettings.PipeTypeName) ? FloorHeatingPipeTypeManager.DefaultPipeTypeName : savedSettings.PipeTypeName) +
                "', sysSup='" + (string.IsNullOrWhiteSpace(savedSettings.PipingSystemTypeName) ? "AUTO" : savedSettings.PipingSystemTypeName) +
                "', sysRet='" + (string.IsNullOrWhiteSpace(savedSettings.ReturnPipingSystemTypeName) ? "AUTO" : savedSettings.ReturnPipingSystemTypeName) + "'");
            var res = _builder.BuildFloorPlan(doc, output.RevitPlan, buildOpts);

            // Автоматически вставляем в каждый контур маркер AGK_Тёплый пол (расход для коллектора + граница Подача/Обратка + паспорт).
            var markerData = new List<FhLoopMarkerData>(res.Circuits.Count);
            for (var ci = 0; ci < res.Circuits.Count; ci++)
            {
                var cr = res.Circuits[ci];
                if (cr.CreatedElementIds.Count == 0) continue;
                var hyd = computed.Hydraulics.FirstOrDefault(h =>
                    string.Equals(h.CollectorId, cr.CollectorId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(h.RoomId, cr.ZoneId, StringComparison.Ordinal) &&
                    h.CircuitIndex == cr.CircuitIndex);
                var th = computed.ThermalResults.FirstOrDefault(t =>
                    string.Equals(t.RoomId, cr.ZoneId, StringComparison.Ordinal));
                var pitch = th is not null && th.SelectedPitchMm > 0
                    ? th.SelectedPitchMm
                    : (savedSettings.Rooms.TryGetValue(cr.ZoneId, out var rSet) ? rSet.PitchMm : 250.0);

                markerData.Add(new FhLoopMarkerData(
                    cr.CollectorId,
                    cr.ZoneId,
                    cr.CircuitIndex,
                    cr.CreatedElementIds,
                    savedSettings.PipeOuterDiameterMm,
                    pitch,
                    hyd?.TotalLengthM ?? (cr.ActualRevitLengthMm / 1000.0),
                    hyd?.FlowRateLpm ?? 0.0,
                    hyd?.TotalPressureDropKpa ?? 0.0,
                    th?.FloorMaxTempC ?? 29.0,
                    th?.FloorAvgTempC ?? 26.0,
                    cr.MarkerSupplyPipeId,
                    cr.MarkerReturnPipeId));
            }
            var markersPlaced = FloorHeatingLoopMarkerPlacer.PlaceAll(
                doc, _txService, _familyProvider, markerData, ActiveGenerationTag);

            // Если какой-либо коллектор привязан к реальному элементу модели — подключаем контуры к его коннекторам.
            var connectedCircuits = 0;
            var hasLinkedCollectors = savedSettings.Collectors.Any(c => c.LinkedElementId.HasValue || !string.IsNullOrWhiteSpace(c.LinkedUniqueId));
            if (hasLinkedCollectors)
            {
                var pipeTypeId = FloorHeatingPipeTypeManager.ResolveOrEnsurePipeTypeId(
                    doc, _txService, _familyProvider, savedSettings.PipeTypeName, savedSettings.PipeOuterDiameterMm,
                    suppressCompatibilityWarnings: true);
                var (supSysTypeId, retSysTypeId) = FloorHeatingPipeTypeManager.ResolveOrEnsureSystemTypeIds(
                    doc, _txService, savedSettings.PipingSystemTypeName, savedSettings.ReturnPipingSystemTypeName);
                var levelId = !string.IsNullOrWhiteSpace(levelName) ? FindElementIdByName<Level>(doc, levelName!) : null;
                if (pipeTypeId is not null && supSysTypeId is not null && levelId is not null)
                {
                    for (var ci = 0; ci < savedSettings.Collectors.Count; ci++)
                    {
                        var colSet = savedSettings.Collectors[ci];
                        FamilyInstance? colInst = null;
                        if (colSet.LinkedElementId.HasValue)
                            colInst = doc.GetElement(ElementIdCompat.Create(colSet.LinkedElementId.Value)) as FamilyInstance;
                        if (colInst is null && !string.IsNullOrWhiteSpace(colSet.LinkedUniqueId))
                            colInst = doc.GetElement(colSet.LinkedUniqueId) as FamilyInstance;
                        if (colInst is null) continue;

                        var targets = res.Circuits
                            .Where(c => string.Equals(c.CollectorId, colSet.CollectorId, StringComparison.OrdinalIgnoreCase) && c.CreatedElementIds.Count > 0)
                            .Select(c => new FhCollectorConnectionTarget(c.CollectorId, c.CircuitIndex, c.CreatedElementIds))
                            .ToList();
                        connectedCircuits += FloorHeatingCollectorConnector.ConnectCircuitsToCollector(
                            doc, _txService, colInst, targets, pipeTypeId, supSysTypeId, levelId,
                            savedSettings.PipeOuterDiameterMm, ActiveGenerationTag, retSysTypeId);
                    }
                }
            }

            lock (_stateLock)
            {
                _settings = savedSettings;
                RefreshDocumentPipingInfo(doc);
            }

            var spec = FloorHeatingRevitQuantityReader.ReadSummary(
                doc,
                ActiveGenerationTag,
                computed.SpecTotals.ElbowsM,
                computed.SpecTotals.UTurnsM);
            var msg = "Построено: " + res.TotalPipesCreated + " труб, " + res.TotalElbowsCreated +
                      " отводов, " + res.TotalUTurnsCreated + " калачей" +
                      (markersPlaced > 0 ? ", " + markersPlaced + " маркеров расхода" : string.Empty) +
                      (connectedCircuits > 0 ? ", подключено " + connectedCircuits + " конт. к коллектору" : string.Empty) + ".";
            return (msg, spec);
        });

        IReadOnlyList<FhUiPipeTypeInfo> freshPipeInfos;
        IReadOnlyList<FhUiSystemTypeInfo> freshSysInfos;
        string? freshSup;
        string? freshRet;
        lock (_stateLock)
        {
            _lastRevitSpec = revitSpec;
            freshPipeInfos = _pipeTypeInfos;
            freshSysInfos = _systemTypeInfos;
            freshSup = _suggestedSupplySystemName;
            freshRet = _suggestedReturnSystemName;
        }
        return computed with
        {
            RevitSpec = revitSpec,
            StatusMessage = statusMsg,
            PipeTypeInfos = freshPipeInfos,
            SystemTypeInfos = freshSysInfos,
            SuggestedSupplySystemName = freshSup,
            SuggestedReturnSystemName = freshRet
        };
    }

    /// <inheritdoc />
    public async Task<string> ClearGeneratedAsync()
    {
        return await RunInRevitAsync(doc =>
        {
            var deleted = _builder.ClearGenerated(doc, ActiveGenerationTag);
            lock (_stateLock) _lastRevitSpec = null;
            return "Удалено элементов ТП: " + deleted.ToString(CultureInfo.InvariantCulture);
        });
    }

    private static readonly string DumpDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AGK", "SmartCon", "FloorHeatingDumps");

    /// <inheritdoc />
    public Task<string> ExportJsonDumpAsync(FhProjectSettings settings)
    {
        List<FhUiRoomSnapshot> roomsSnap;
        List<FhDoorPortal> doorsSnap;
        Dictionary<string, double>? cachedPitches;
        lock (_stateLock)
        {
            roomsSnap = new List<FhUiRoomSnapshot>(_rooms);
            doorsSnap = new List<FhDoorPortal>(_doors);
            cachedPitches = _lastResolvedPitches is not null
                ? new Dictionary<string, double>(_lastResolvedPitches, StringComparer.Ordinal)
                : null;
        }

        if (roomsSnap.Count == 0)
            throw new InvalidOperationException("Нет выбранных помещений для выгрузки JSON-дампа.");

        var roomAreas = new List<(string RoomId, double AreaM2)>(roomsSnap.Count);
        for (var i = 0; i < roomsSnap.Count; i++)
            roomAreas.Add((roomsSnap[i].RoomId, roomsSnap[i].AreaM2));
        var pitchOverrides = cachedPitches ?? FloorHeatingAutoPitchEngine.SelectInitialPitches(settings, roomAreas);

        var graph = BuildFloorGraph(settings, roomsSnap, doorsSnap, pitchOverrides: pitchOverrides);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var path = FloorHeatingJsonSerializer.SaveFloorDump(DumpDirectory, "ui_run_" + stamp, graph);
        return Task.FromResult(path);
    }

    /// <inheritdoc />
    public Task<FhLicenseStatus> GetLicenseStatusAsync() => Task.FromResult(ReadCurrentLicenseStatus());

    /// <inheritdoc />
    public Task<FhLicenseRequestResult> CreateLicenseRequestAsync()
    {
        var pluginVersion = typeof(FloorHeatingWindowHost).Assembly.GetName().Version?.ToString(3) ?? "2.1.0";
        if (NativeFloorHeatingBridge.TryGetLicenseRequest(pluginVersion, out var result, out var error) && result is not null)
            return Task.FromResult(result);

        return Task.FromResult(new FhLicenseRequestResult
        {
            Success = false,
            Error = FhLicenseErrorCodes.ExtractCode(error) ?? "LICENSE_REQUEST_ERROR",
            Detail = FhLicenseErrorCodes.ExtractDetail(error) ?? error ?? "Не удалось сформировать код запроса лицензии."
        });
    }

    /// <inheritdoc />
    public Task<FhLicenseStatus> ActivateLicenseAsync(string licenseCode)
    {
        if (NativeFloorHeatingBridge.TryActivateLicense(licenseCode, out var status, out var error) && status is not null)
        {
            SmartConLogger.Info("FloorHeating license activated: customer=" + (status.Customer ?? "?") + ", expires=" + (status.ExpiresUtc ?? "?"));
            return Task.FromResult(status);
        }

        var code = FhLicenseErrorCodes.ExtractCode(error) ?? status?.Error ?? FhLicenseErrorCodes.InvalidFormat;
        var detail = FhLicenseErrorCodes.ExtractDetail(error) ?? status?.Detail ?? error ?? "Не удалось активировать ключ лицензии.";
        SmartConLogger.Warn("FloorHeating license activation failed: " + code + " — " + detail + " [Action: проверьте ключ SC-LIC- и дату системы]");
        return Task.FromResult(new FhLicenseStatus
        {
            Success = false,
            Active = false,
            SupportsLicensing = NativeFloorHeatingBridge.SupportsLicensing,
            Error = code,
            Detail = detail,
            Hwid = ReadCurrentLicenseStatus().Hwid
        });
    }

    private static FhLicenseStatus ReadCurrentLicenseStatus()
    {
        if (NativeFloorHeatingBridge.TryGetLicenseStatus(out var status, out var error) && status is not null)
            return status;

        return new FhLicenseStatus
        {
            Success = false,
            Active = false,
            SupportsLicensing = NativeFloorHeatingBridge.SupportsLicensing,
            Error = FhLicenseErrorCodes.ExtractCode(error) ?? FhLicenseErrorCodes.Required,
            Detail = FhLicenseErrorCodes.ExtractDetail(error) ?? error ?? "Не удалось проверить статус лицензии."
        };
    }

    /// <summary>Освобождает <see cref="ExternalEvent"/>, сессию инкрементального кэша <see cref="_previewSession"/> и отменяет ожидающие операции.</summary>
    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _activeComputeCts;
            _activeComputeCts = null;
            _eventHandler.CancelPending();
        }
        try { cts?.Cancel(); cts?.Dispose(); } catch { /* безопасно при закрытии окна */ }
        try { _previewSession?.Dispose(); } catch { /* освобождение нативной сессии кэша FM-07 */ }
        _externalEvent?.Dispose();
    }

    /// <summary>Формирует понятное пользователю объяснение причины отмены построения в Revit.</summary>
    private static string DescribeBuildBlockReason(FhDiagnostic diag) => diag.Code switch
    {
        "CORRIDOR_CHOKE_OVERFLOW" => "не хватает места на выходе из коллектора для всех труб — перенесите коллектор на более широкую стену, добавьте второй коллектор или включите проход сквозь стену.",
        "PORTAL_SPAN_TOO_NARROW" => "дверной проём слишком узкий для пучка труб — проверьте «Проход сквозь стену», лимит «Учитывать ΔP», шаг трубы или добавьте второй коллектор.",
        "COLLECTOR_CAPACITY_EXCEEDED" => "превышено максимальное число контуров на коллекторе — увеличьте «Макс. контуров» или добавьте второй коллектор.",
        "INVALID_FLOOR_PORTAL" => "коллектор расположен некорректно относительно стены — перетащите его на ровный участок стены подальше от углов и дверей.",
        "CORRIDOR_HEAT_DISCONNECTED" => "в режиме «1 слой» транзиты разделили проходное помещение на несвязанные части — переключитесь на «2 слоя» или переместите коллектор.",
        "CORRIDOR_HEAT_INSUFFICIENT" => "транзитных труб недостаточно для обогрева проходного помещения — включите для него собственный контур.",
        "FLOOR_VERIFICATION_FAILED" => "обнаружены геометрические нарушения при проверке трассы (подробности в блоке «Диагностика ядра»).",
        "FLOOR_BALANCE_CYCLE" => "расчёт попал в цикл при подборе длин подводок — сдвиньте коллектор вдоль стены, измените шаг или передайте разработчику ядра файл FloorHeatingDumps\\last_failure.json.",
        "FLOOR_BALANCE_LIMIT" => "не удалось сойтись за отведённое число попыток — измените шаг, положение коллектора или разделите помещения между двумя коллекторами.",
        "FLOOR_DISCONNECTED" => "не найден проход к части помещений — проверьте, что между комнатами есть дверь, проём или разделитель помещений и выбраны все проходные зоны.",
        _ => diag.Message
    };

    private static ElementId? FindElementIdByName<T>(Document doc, string? name) where T : Element
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        using var col = new FilteredElementCollector(doc).OfClass(typeof(T));
        foreach (var e in col)
        {
            if (string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
                return e.Id;
        }
        return null;
    }

    private Task<T> RunInRevitAsync<T>(Func<Document, T> func) =>
        RunInRevitUiAsync(uiDoc => func(uiDoc.Document));

    private Task<T> RunInRevitUiAsync<T>(Func<UIDocument, T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock)
        {
            if (_disposed)
                return Task.FromException<T>(new ObjectDisposedException(nameof(FloorHeatingWindowHost)));

            _eventHandler.Enqueue(
                app =>
                {
                    try
                    {
                        var uiDoc = app.ActiveUIDocument;
                        if (uiDoc is null || !_targetDoc.IsValidObject || !uiDoc.Document.Equals(_targetDoc))
                            throw new InvalidOperationException(
                                "Окно открыто для проекта «" + _documentTitle + "». Переключитесь на этот проект перед выполнением операции.");

                        tcs.TrySetResult(func(uiDoc));
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                },
                () => tcs.TrySetCanceled());

            try
            {
                _externalEvent?.Raise();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }
        return tcs.Task;
    }
}
