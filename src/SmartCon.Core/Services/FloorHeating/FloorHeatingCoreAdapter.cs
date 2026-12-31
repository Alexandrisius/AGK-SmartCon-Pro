using System.Globalization;
using SmartCon.Core.Logging;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.Core.Services.Interfaces;

namespace SmartCon.Core.Services.FloorHeating;

/// <summary>
/// Реализация антикоррупционного адаптера над нативным Rust-ядром расчёта тёплого пола (<c>agk_fh_core.dll</c>).
/// Работает исключительно через <see cref="NativeFloorHeatingBridge"/> без C#-ядра и без обходного fallback.
/// </summary>
public sealed class FloorHeatingCoreAdapter : IFloorHeatingCoreAdapter
{
    /// <inheritdoc />
    public FhRoomLayoutResult GenerateRoom(
        FhRoomLayoutRequest request,
        bool runFullVerification = true,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));

        cancellationToken.ThrowIfCancellationRequested();

        if (NativeFloorHeatingBridge.TryGenerateRoom(request, runFullVerification, out var nativeResult, out var nativeMs, out var nativeError)
            && nativeResult is not null)
        {
            SmartConLogger.Info(
                "FloorHeating engine [GenerateRoom]: Rust (" + (NativeFloorHeatingBridge.Version ?? "unknown") +
                "), room=" + request.RoomId +
                ", ok=" + nativeResult.Success +
                ", elapsedMs=" + nativeMs.ToString("F2", CultureInfo.InvariantCulture));
            return nativeResult;
        }

        SmartConLogger.Warn(
            "FloorHeating [GenerateRoom]: ошибка нативного Rust-движка (" + (nativeError ?? "unknown") +
            ") [Action: проверьте наличие и актуальность agk_fh_core.dll рядом со сборкой]");
        return new FhRoomLayoutResult
        {
            Success = false,
            Diagnostics =
            [
                new FhDiagnostic(
                    FhDiagnosticSeverity.Error,
                    FhLicenseErrorCodes.ExtractCode(nativeError) ?? "NATIVE_ENGINE_ERROR",
                    nativeError ?? "Нативное ядро расчёта тёплого пола недоступно.")
            ]
        };
    }

    /// <inheritdoc />
    public IFloorPreviewSession CreatePreviewSession() => new NativeFloorPreviewSession();

    /// <inheritdoc />
    public FhFloorRoutingOutput RouteFloor(
        FhFloorGraph graph,
        bool prepareRevitPlan = true,
        CancellationToken cancellationToken = default) =>
        RouteFloor(graph, previewSession: null, prepareRevitPlan, cancellationToken);

    /// <inheritdoc />
    public FhFloorRoutingOutput RouteFloor(
        FhFloorGraph graph,
        IFloorPreviewSession? previewSession,
        bool prepareRevitPlan = true,
        CancellationToken cancellationToken = default)
    {
        if (graph is null)
            throw new ArgumentNullException(nameof(graph));

        cancellationToken.ThrowIfCancellationRequested();

        // Инкрементальный кэш FM-07 используется для бесплатного превью; при prepareRevitPlan=true
        // OP_PREPARE_REVIT_FLOOR всегда пересчитывает план с нуля из первоисточника FloorGraph под лицензией.
        FhFloorLayoutResult? nativeLayout;
        double routeMs;
        string? routeError;
        bool routedOk;

        if (!prepareRevitPlan && previewSession is NativeFloorPreviewSession nativeSession)
        {
            var acquired = nativeSession.TryBeginCall(cancellationToken, out var sessionId);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                routedOk = NativeFloorHeatingBridge.TryRouteFloor(graph, sessionId, out nativeLayout, out routeMs, out routeError);
            }
            finally
            {
                if (acquired)
                    nativeSession.EndCall();
            }
        }
        else
        {
            var sessionId = !prepareRevitPlan ? previewSession?.SessionId : null;
            routedOk = NativeFloorHeatingBridge.TryRouteFloor(graph, sessionId, out nativeLayout, out routeMs, out routeError);
        }

        if (!routedOk || nativeLayout is null)
        {
            SmartConLogger.Warn(
                "FloorHeating [RouteFloor]: ошибка нативного Rust-движка (" + (routeError ?? "unknown") +
                ") [Action: проверьте наличие и актуальность agk_fh_core.dll рядом со сборкой]");
            var emptyLayout = new FhFloorLayoutResult(
                Success: false,
                Rooms: [],
                Transits: [],
                Iterations: 0,
                Metrics: null,
                Diagnostics:
                [
                    new FhDiagnostic(
                        FhDiagnosticSeverity.Error,
                        FhLicenseErrorCodes.ExtractCode(routeError) ?? "NATIVE_ENGINE_ERROR",
                        routeError ?? "Нативное ядро расчёта тёплого пола недоступно.")
                ],
                UnservedRoomIds: []);
            return new FhFloorRoutingOutput(emptyLayout, RevitPlan: null, CalcTimeMs: routeMs, RevitPrepareError: routeError);
        }

        if (!prepareRevitPlan)
        {
            var cacheNote = nativeLayout.CacheStats is { } cs
                ? ", cacheHits=" + cs.TotalHits.ToString(CultureInfo.InvariantCulture) +
                  ", cacheMisses=" + cs.TotalMisses.ToString(CultureInfo.InvariantCulture)
                : string.Empty;
            SmartConLogger.Info(
                "FloorHeating engine [RouteFloor]: Rust (" + (NativeFloorHeatingBridge.Version ?? "unknown") +
                "), ok=" + nativeLayout.Success +
                ", elapsedMs=" + routeMs.ToString("F2", CultureInfo.InvariantCulture) + cacheNote);
            return new FhFloorRoutingOutput(nativeLayout, RevitPlan: null, CalcTimeMs: routeMs);
        }

        if (!nativeLayout.Success)
        {
            SmartConLogger.Info(
                "FloorHeating engine [RouteFloor]: Rust (" + (NativeFloorHeatingBridge.Version ?? "unknown") +
                "), ok=False, elapsedMs=" + routeMs.ToString("F2", CultureInfo.InvariantCulture));
            return new FhFloorRoutingOutput(
                nativeLayout,
                RevitPlan: null,
                CalcTimeMs: routeMs,
                RevitPrepareError: "Маршрутизация этажа завершилась неуспешно — подготовка жёсткого плана Revit пропущена.");
        }

        if (NativeFloorHeatingBridge.TryPrepareRevitFloor(graph, nativeLayout, out var nativePlan, out var prepMs, out var prepError)
            && nativePlan is not null)
        {
            var totalMs = routeMs + prepMs;
            SmartConLogger.Info(
                "FloorHeating engine [RouteFloor+Prepare]: Rust (" + (NativeFloorHeatingBridge.Version ?? "unknown") +
                "), ok=" + nativeLayout.Success +
                ", circuits=" + nativePlan.Circuits.Count +
                ", routeMs=" + routeMs.ToString("F2", CultureInfo.InvariantCulture) +
                ", prepareMs=" + prepMs.ToString("F2", CultureInfo.InvariantCulture) +
                ", totalMs=" + totalMs.ToString("F2", CultureInfo.InvariantCulture));
            return new FhFloorRoutingOutput(nativeLayout, nativePlan, totalMs);
        }

        if (FhLicenseErrorCodes.IsLicenseError(prepError))
        {
            SmartConLogger.Info("FloorHeating [RouteFloor.Prepare]: blocked by license (" + prepError + ").");
        }
        else
        {
            SmartConLogger.Warn(
                "FloorHeating [RouteFloor.Prepare]: ошибка нативного Rust-движка (" + (prepError ?? "unknown") +
                ") [Action: проверьте совместимость версий agk_fh_core.dll и smartcon.log]");
        }

        return new FhFloorRoutingOutput(nativeLayout, RevitPlan: null, CalcTimeMs: routeMs, RevitPrepareError: prepError);
    }

    /// <inheritdoc />
    public FhRevitFloorPlan? TryPrepareRevitFloorPlan(
        FhFloorGraph graph,
        FhFloorLayoutResult layout,
        out string? error)
    {
        if (graph is null) throw new ArgumentNullException(nameof(graph));
        if (layout is null) throw new ArgumentNullException(nameof(layout));

        if (NativeFloorHeatingBridge.TryPrepareRevitFloor(graph, layout, out var nativePlan, out var prepMs, out var prepError)
            && nativePlan is not null)
        {
            SmartConLogger.Info(
                "FloorHeating engine [PrepareRevitFloor]: Rust (" + (NativeFloorHeatingBridge.Version ?? "unknown") +
                "), circuits=" + nativePlan.Circuits.Count +
                ", elapsedMs=" + prepMs.ToString("F2", CultureInfo.InvariantCulture));
            error = null;
            return nativePlan;
        }

        if (FhLicenseErrorCodes.IsLicenseError(prepError))
        {
            SmartConLogger.Info("FloorHeating [PrepareRevitFloor]: blocked by license (" + prepError + ").");
        }
        else
        {
            SmartConLogger.Warn(
                "FloorHeating [PrepareRevitFloor]: ошибка нативного Rust-движка (" + (prepError ?? "unknown") +
                ") [Action: проверьте совместимость версий agk_fh_core.dll и smartcon.log]");
        }

        error = prepError ?? "NATIVE_ENGINE_ERROR: Не удалось подготовить жёсткий план Revit.";
        return null;
    }
}
