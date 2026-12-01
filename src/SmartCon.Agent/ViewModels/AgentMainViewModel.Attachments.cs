using System.IO;
using CommunityToolkit.Mvvm.Input;
using SmartCon.Agent.Services.UI;

namespace SmartCon.Agent.ViewModels;

public sealed partial class AgentMainViewModel
{
    private static readonly string[] SupportedImageExtensions =
    {
        ".png", ".jpg", ".jpeg", ".bmp"
    };

    /// <summary>Открывает диалог выбора изображений и кодирует их в фоне без блокировки UI-потока.</summary>
    [RelayCommand]
    private async Task AttachFilesAsync()
    {
        var paths = _filePicker.PickImages();
        await AddFilesAsync(paths);
    }

    /// <summary>Считывает изображение из буфера обмена (уже нормализованное в PNG) и добавляет его без перекодирования.</summary>
    [RelayCommand]
    private void PasteImage()
    {
        var png = _clipboardService.TryGetImagePng();
        if (png is null)
        {
            StatusText = S("Agent_Status_NoImage", "В буфере обмена нет изображения");
            return;
        }

        // Буфер обмена уже вернул нормализованный PNG из AgentImageEncoder.Encode.
        Attachments.Add(new AgentAttachmentItemViewModel(
            "screenshot-" + DateTime.Now.ToString("HHmmss") + ".png",
            "image/png",
            png,
            alreadyNormalized: true));
        StatusText = S("Agent_Status_ScreenshotAttached", "Скриншот прикреплён");
    }

    /// <summary>Обрабатывает перетащенные файлы вложений в фоновом потоке.</summary>
    [RelayCommand]
    private async Task AddDroppedFilesAsync(string[]? paths)
    {
        await AddFilesAsync(paths ?? Array.Empty<string>());
    }

    /// <summary>Удаляет выбранное вложение из списка отправки.</summary>
    [RelayCommand]
    private void RemoveAttachment(AgentAttachmentItemViewModel? item)
    {
        if (item is not null)
            Attachments.Remove(item);
    }

    /// <summary>
    /// Кодирует выбранные изображения в PNG на фоновом потоке и переносит готовые элементы на UI-поток.
    /// </summary>
    private async Task AddFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || _disposed)
            return;

        // Чтение с диска, масштабирование, PNG-кодирование и создание замороженного превью
        // выполняются вне UI-потока, чтобы интерфейс Revit не подвисал на тяжёлых изображениях.
        var (items, skipped) = await Task.Run(() => EncodeFilesInBackground(paths));
        if (_disposed)
            return;

        _dispatcher.Invoke(() =>
        {
            if (_disposed)
                return;

            foreach (var item in items)
                Attachments.Add(item);

            if (items.Count > 0)
                StatusText = Format("Agent_Status_AttachmentAdded", "Прикреплено: {0}", items.Count.ToString());
            else if (skipped > 0)
                StatusText = S("Agent_Status_Unsupported", "Поддерживаются только PNG, JPG и BMP");
        });
    }

    /// <summary>Выполняет фильтрацию, кодирование и подготовку моделей вложений в фоновом потоке.</summary>
    private static (List<AgentAttachmentItemViewModel> Items, int Skipped) EncodeFilesInBackground(
        IReadOnlyList<string> paths)
    {
        var items = new List<AgentAttachmentItemViewModel>();
        var skipped = 0;

        foreach (var path in paths)
        {
            if (!IsSupportedImage(path))
            {
                skipped++;
                continue;
            }

            var bytes = AgentImageEncoder.FromFile(path);
            if (bytes is null)
            {
                skipped++;
                continue;
            }

            // FromFile уже выполнил нормализацию через AgentImageEncoder.Encode, поэтому
            // передаём alreadyNormalized: true во избежание двойного PNG-перекодирования.
            items.Add(new AgentAttachmentItemViewModel(
                Path.GetFileName(path),
                "image/png",
                bytes,
                alreadyNormalized: true));
        }

        return (items, skipped);
    }

    /// <summary>Проверяет допустимость расширения графического файла.</summary>
    private static bool IsSupportedImage(string path)
    {
        var extension = Path.GetExtension(path);
        foreach (var supported in SupportedImageExtensions)
        {
            if (string.Equals(extension, supported, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}