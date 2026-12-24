using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using SmartCon.Core.Logging;
using SmartCon.Core.Services;
using SmartCon.Core.Services.Interfaces;
using SmartCon.Revit.FloorHeating;
using SmartCon.UI.FloorHeating;

namespace SmartCon.App.Commands;

/// <summary>
/// Интерактивная команда кнопки <c>Floor Heating</c> (<c>SmartCon → Pipe Systems</c>):
/// берёт уже выделенные (либо запрашивает выбор рамкой/кликом) помещения (<c>Room</c>)
/// или пространства (<c>Space</c>) без смешивания категорий и открывает немодальное
/// окно <c>WebView2</c> с интерактивным SVG-планом, расчётом Valtec, гидравликой и генерацией в Revit.
/// Окно привязывается к конкретному открытому документу Revit.
/// </summary>
[Transaction(TransactionMode.Manual)]
public sealed class FloorHeatingCommand : IExternalCommand
{
    private static readonly Dictionary<string, FloorHeatingWindow> ActiveWindows = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc = uiDoc?.Document;
        if (uiDoc is null || doc is null)
        {
            TaskDialog.Show("SmartCon — Напольное отопление", "Откройте проект Revit перед запуском модуля тёплого пола.");
            return Result.Cancelled;
        }

        var docKey = !string.IsNullOrEmpty(doc.PathName) ? doc.PathName : doc.Title + "_" + doc.GetHashCode();
        if (ActiveWindows.TryGetValue(docKey, out var existing))
        {
            if (existing.WindowState == System.Windows.WindowState.Minimized)
                existing.WindowState = System.Windows.WindowState.Normal;
            existing.Activate();
            return Result.Succeeded;
        }

        // 1. Если пользователь явно выделил Room/Space — берём их.
        // 2. Иначе, если в проекте уже сохранены помещения ТП (ExtensibleStorage) — открываем окно сразу с ними,
        //    чтобы повторный запуск открывал существующие настройки и позволял перегенерировать модель.
        // 3. Если ничего не выделено и не сохранено — запрашиваем выбор рамкой/кликом.
        var savedSettings = FloorHeatingProjectStorage.Load(doc);
        var (spatials, kind, cancelled) = FloorHeatingSelectionHelper.PickOrUseSelected(
            uiDoc, forceRepick: false, allowInteractivePick: savedSettings.SelectedElementIds.Count == 0);
        if (spatials.Count == 0 && !cancelled && savedSettings.SelectedElementIds.Count > 0)
        {
            var restored = FloorHeatingSelectionHelper.RestoreByIds(doc, savedSettings.SelectedElementIds, savedSettings.SpatialKind);
            if (restored.Count > 0)
            {
                spatials = restored;
                kind = savedSettings.SpatialKind;
            }
            else
            {
                (spatials, kind, cancelled) = FloorHeatingSelectionHelper.PickOrUseSelected(uiDoc, forceRepick: true);
            }
        }
        if (cancelled) return Result.Cancelled;
        if (spatials.Count == 0)
        {
            TaskDialog.Show(
                "SmartCon — Напольное отопление",
                "Не выбрано ни одного замкнутого помещения (Room) или пространства (Space).");
            return Result.Cancelled;
        }

        FloorHeatingWindowHost? host = null;
        try
        {
            var txService = ServiceHost.GetService<ITransactionService>();
            var adapter = ServiceHost.GetService<IFloorHeatingCoreAdapter>();
            var familyProvider = ServiceHost.GetService<IFloorHeatingFamilyProvider>();
            var layoutBuilder = ServiceHost.GetService<IFloorHeatingLayoutBuilder>();
            host = new FloorHeatingWindowHost(
                commandData.Application, txService, adapter, familyProvider, layoutBuilder, spatials, kind);

            var window = new FloorHeatingWindow(host);
            var capturedHost = host;
            var _ = new WindowInteropHelper(window) { Owner = commandData.Application.MainWindowHandle };
            window.Closed += (_, _) =>
            {
                ActiveWindows.Remove(docKey);
                capturedHost.Dispose();
            };
            ActiveWindows[docKey] = window;
            window.Show();
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            host?.Dispose();
            ActiveWindows.Remove(docKey);
            SmartConLogger.Error(
                "FloorHeating window launch FAILED: " + ex.GetType().FullName + ": " + ex.Message +
                " [Action: проверьте WebView2 Runtime и smartcon.log]");
            message = ex.GetType().Name + ": " + ex.Message;
            TaskDialog.Show("SmartCon — Напольное отопление (ошибка)", ex.Message);
            return Result.Failed;
        }
    }
}
