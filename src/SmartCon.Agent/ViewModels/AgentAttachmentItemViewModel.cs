using System.IO;
using System.Windows.Media.Imaging;
using SmartCon.Agent.Services.UI;
using SmartCon.Core.Models.Agent;

namespace SmartCon.Agent.ViewModels;

/// <summary>
/// Модель элемента прикреплённого изображения для UI и отправки в LLM.
/// Хранит нормализованные PNG-байты, Base64-представление и замороженный превью-кадр.
/// </summary>
public sealed class AgentAttachmentItemViewModel
{
    /// <summary>
    /// Создаёт элемент вложения. При <paramref name="alreadyNormalized"/> равном <c>true</c>
    /// пропускает повторное перекодирование через <see cref="AgentImageEncoder"/>.
    /// </summary>
    public AgentAttachmentItemViewModel(
        string fileName,
        string mimeType,
        byte[] pngBytes,
        bool alreadyNormalized = false)
    {
        FileName = fileName;
        MimeType = mimeType;
        var normalized = alreadyNormalized ? pngBytes : Normalize(pngBytes);
        PngBytes = normalized;
        Base64Data = Convert.ToBase64String(normalized);
        Preview = TryDecode(normalized);
    }

    /// <summary>Имя исходного файла или сгенерированного скриншота.</summary>
    public string FileName { get; }

    /// <summary>MIME-тип содержимого изображения.</summary>
    public string MimeType { get; }

    /// <summary>Итоговые байты нормализованного PNG-изображения.</summary>
    public byte[] PngBytes { get; }

    /// <summary>Данные изображения в Base64 для полезной нагрузки LLM.</summary>
    public string Base64Data { get; }

    /// <summary>Замороженный мини-кадр для безопасной отрисовки в UI из любого потока.</summary>
    public BitmapImage? Preview { get; }

    /// <summary>Преобразует элемент UI-модели в доменный объект вложения.</summary>
    public AgentAttachment ToAttachment() => new()
    {
        FileName = FileName,
        MimeType = MimeType,
        Base64Data = Base64Data
    };

    /// <summary>Приводит произвольные байты изображения к нормализованному PNG без прозрачной маски.</summary>
    private static byte[] Normalize(byte[] bytes)
    {
        try
        {
            return AgentImageEncoder.Encode(Decode(bytes)) ?? bytes;
        }
        catch (Exception)
        {
            return bytes;
        }
    }

    /// <summary>Безопасно декодирует изображение для предпросмотра, возвращая <c>null</c> при повреждённых байтах.</summary>
    private static BitmapImage? TryDecode(byte[] bytes)
    {
        try
        {
            return Decode(bytes);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Декодирует байты в полностью загруженный и замороженный <see cref="BitmapImage"/>.</summary>
    private static BitmapImage Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}