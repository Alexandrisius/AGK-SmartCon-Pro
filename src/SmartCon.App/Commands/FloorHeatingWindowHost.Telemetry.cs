using System.Globalization;
using Autodesk.Revit.UI;
using SmartCon.Core.Models.FloorHeating;
using SmartCon.UI.FloorHeating;

namespace SmartCon.App.Commands;

/// <summary>
/// Часть <see cref="FloorHeatingWindowHost"/>: расчёт покомнатной телеметрии <c>Q8</c>,
/// предупреждений о разбалансировке контуров и очередь <see cref="IExternalEventHandler"/>.
/// </summary>
internal sealed partial class FloorHeatingWindowHost
{
    /// <summary>
    /// Вычисляет покомнатные Q8-метрики разброса (геометрического, <c>L_hyd</c> и <c>ΔP</c>-прокси) для отображения в UI.
    /// Число отводов и калачей берётся согласованно с таблицей «Гидравлика» (<paramref name="hydraulics"/>, с учётом транзитов и подъёмов).
    /// </summary>
    private static Dictionary<string, FhUiRoomSpreadMetrics> BuildRoomSpreadMetrics(
        FhFloorLayoutResult layout,
        IReadOnlyList<FhDetailedCircuitHydraulics>? hydraulics = null)
    {
        var map = new Dictionary<string, FhUiRoomSpreadMetrics>(StringComparer.Ordinal);
        if (layout.Rooms.Count == 0) return map;

        var transitMap = new Dictionary<(string RoomId, int CircuitIndex), double>();
        for (var i = 0; i < layout.Transits.Count; i++)
            transitMap[(layout.Transits[i].RoomId, layout.Transits[i].CircuitIndex)] = layout.Transits[i].LengthMm;

        var hydCountsByRoom = new Dictionary<string, (int Elbows, int UTurns)>(StringComparer.Ordinal);
        if (hydraulics is { Count: > 0 })
        {
            for (var i = 0; i < hydraulics.Count; i++)
            {
                var h = hydraulics[i];
                hydCountsByRoom.TryGetValue(h.RoomId, out var prev);
                hydCountsByRoom[h.RoomId] = (prev.Elbows + h.ElbowCount, prev.UTurns + h.UTurnCount);
            }
        }

        for (var i = 0; i < layout.Rooms.Count; i++)
        {
            var rm = layout.Rooms[i];
            if (rm.Circuits.Count == 0) continue;

            var geomLens = new double[rm.Circuits.Count];
            var hydLens = new double[rm.Circuits.Count];
            var dpProxies = new double[rm.Circuits.Count];
            var hasQ8 = true;
            var elbows = 0;
            var uTurns = 0;

            for (var c = 0; c < rm.Circuits.Count; c++)
            {
                var cir = rm.Circuits[c];
                var extMm = transitMap.TryGetValue((rm.RoomId, cir.CircuitIndex), out var trLen) ? trLen : cir.ExternalTransitLengthMm;
                var totalMm = cir.ActiveLengthMm + cir.InternalTransitLengthMm + extMm;
                geomLens[c] = totalMm;
                elbows += cir.ElbowCount;
                uTurns += cir.UTurnCount;
                if (cir.EquivalentHydraulicLengthMm > 1.0)
                {
                    hydLens[c] = cir.EquivalentHydraulicLengthMm;
                    var heatM = System.Math.Max(0.1, (cir.ActiveLengthMm + cir.InternalTransitLengthMm) / 1000.0);
                    dpProxies[c] = (cir.EquivalentHydraulicLengthMm / 1000.0) * heatM * heatM;
                }
                else
                {
                    hasQ8 = false;
                }
            }

            if (hydCountsByRoom.TryGetValue(rm.RoomId, out var hc))
            {
                elbows = hc.Elbows;
                uTurns = hc.UTurns;
            }

            map[rm.RoomId] = new FhUiRoomSpreadMetrics(
                LengthSpreadPct: ComputeSpreadPct(geomLens),
                HydraulicLengthSpreadPct: hasQ8 ? ComputeSpreadPct(hydLens) : null,
                PressureDropProxySpreadPct: hasQ8 ? ComputeSpreadPct(dpProxies) : null,
                MinHydLengthM: hasQ8 ? System.Math.Round(hydLens.Min() / 1000.0, 1) : null,
                MaxHydLengthM: hasQ8 ? System.Math.Round(hydLens.Max() / 1000.0, 1) : null,
                ElbowCount: elbows,
                UTurnCount: uTurns);
        }
        return map;
    }

    /// <summary>Вычисляет симметричный разброс массива значений ±% относительно среднего арифметического.</summary>
    private static double ComputeSpreadPct(double[] values)
    {
        if (values.Length <= 1) return 0.0;
        var avg = values.Average();
        return avg > 1e-6 ? System.Math.Round(100.0 * (values.Max() - values.Min()) / (2.0 * avg), 1) : 0.0;
    }

    /// <summary>
    /// Формирует понятные неблокирующие предупреждения о разбалансировке контуров (отклонение &gt; порога от среднего)
    /// по каждому многоконтурному помещению.
    /// </summary>
    private static void AppendBalanceWarnings(
        List<FhDiagnostic> diagnostics,
        FhFloorLayoutResult layout,
        IReadOnlyList<FhUiRoomSnapshot> roomsSnap,
        double warnSpreadPct = 5.0)
    {
        if (diagnostics.Any(d =>
            string.Equals(d.Code, "FLOOR_ROOM_BALANCE", StringComparison.Ordinal) ||
            string.Equals(d.Code, "LENGTH_BALANCE_EXCEEDED", StringComparison.Ordinal)))
            return;

        var transitMap = new Dictionary<(string RoomId, int CircuitIndex), double>();
        for (var i = 0; i < layout.Transits.Count; i++)
        {
            var t = layout.Transits[i];
            transitMap[(t.RoomId, t.CircuitIndex)] = t.LengthMm;
        }

        for (var i = 0; i < layout.Rooms.Count; i++)
        {
            var rm = layout.Rooms[i];
            if (rm.Circuits.Count <= 1) continue;

            var lengths = new double[rm.Circuits.Count];
            for (var c = 0; c < rm.Circuits.Count; c++)
            {
                var cir = rm.Circuits[c];
                // Берём активную + внутреннюю длину и прибавляем реальный внешний транзит из layout.Transits (без двойного учёта).
                var extMm = transitMap.TryGetValue((rm.RoomId, cir.CircuitIndex), out var trLen)
                    ? trLen
                    : cir.ExternalTransitLengthMm;
                lengths[c] = cir.ActiveLengthMm + cir.InternalTransitLengthMm + extMm;
            }

            var minMm = lengths.Min();
            var maxMm = lengths.Max();
            var avgMm = lengths.Average();
            if (avgMm <= 1e-6) continue;

            var spreadPct = 100.0 * (maxMm - minMm) / (2.0 * avgMm);
            if (spreadPct <= warnSpreadPct) continue;

            var roomName = roomsSnap.FirstOrDefault(r => string.Equals(r.RoomId, rm.RoomId, StringComparison.Ordinal))?.Name ?? rm.RoomId;
            var ruCulture = CultureInfo.GetCultureInfo("ru-RU");
            var hasQ8 = rm.Circuits.All(c => c.EquivalentHydraulicLengthMm > 0.0);
            var q8Suffix = string.Empty;
            if (hasQ8)
            {
                var hydMinM = rm.Circuits.Min(c => c.EquivalentHydraulicLengthMm) / 1000.0;
                var hydMaxM = rm.Circuits.Max(c => c.EquivalentHydraulicLengthMm) / 1000.0;
                var elbows = rm.Circuits.Sum(c => c.ElbowCount);
                var uTurns = rm.Circuits.Sum(c => c.UTurnCount);
                q8Suffix = " Гидравлическая длина L_hyd: " + hydMinM.ToString("0.0", ruCulture) + "–" +
                           hydMaxM.ToString("0.0", ruCulture) + " м (отводов: " + elbows + ", калачей: " + uTurns + ").";
            }
            var msg = "В помещении «" + roomName + "» разброс длин контуров составляет ±" +
                      spreadPct.ToString("0.0", ruCulture) + "% (от " +
                      (minMm / 1000.0).ToString("0.0", ruCulture) + " до " +
                      (maxMm / 1000.0).ToString("0.0", ruCulture) + " м)." + q8Suffix +
                      " Построение разрешено — выровняйте расходы расходомерами на коллекторе или измените шаг/число контуров.";
            diagnostics.Add(new FhDiagnostic(
                FhDiagnosticSeverity.Warning,
                "FLOOR_ROOM_BALANCE",
                msg,
                MeasuredValue: System.Math.Round(spreadPct, 2),
                LimitValue: warnSpreadPct));
        }
    }

    /// <summary>Потокобезопасная очередь делегатов для маршалинга вызовов Revit API через <see cref="ExternalEvent"/> (I-01).</summary>
    private sealed class ActionExternalEventHandler : IExternalEventHandler
    {
        /// <summary>Внутренняя FIFO-очередь запланированных действий и их обработчиков отмены.</summary>
        private readonly Queue<(Action<UIApplication> Run, Action Cancel)> _queue = new();

        /// <summary>Объект синхронизации доступа к очереди между UI-потоком и потоком Revit.</summary>
        private readonly object _lock = new();

        /// <summary>Помещает действие в очередь выполнения на потоке Revit.</summary>
        public void Enqueue(Action<UIApplication> action, Action cancel)
        {
            lock (_lock) _queue.Enqueue((action, cancel));
        }

        /// <summary>Отменяет все ещё не выполненные действия в очереди при закрытии окна.</summary>
        public void CancelPending()
        {
            List<Action> toCancel;
            lock (_lock)
            {
                toCancel = _queue.Select(x => x.Cancel).ToList();
                _queue.Clear();
            }
            for (var i = 0; i < toCancel.Count; i++) toCancel[i]();
        }

        /// <inheritdoc />
        public void Execute(UIApplication app)
        {
            while (true)
            {
                (Action<UIApplication> Run, Action Cancel)? next = null;
                lock (_lock)
                {
                    if (_queue.Count > 0) next = _queue.Dequeue();
                }
                if (next is null) break;
                next.Value.Run(app);
            }
        }

        /// <inheritdoc />
        public string GetName() => "SmartCon.FloorHeating.ExternalEvent";
    }
}
