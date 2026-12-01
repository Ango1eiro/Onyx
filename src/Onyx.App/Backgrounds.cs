using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Onyx.App;

/// <summary>Фон окна: картинка из ресурсов приложения или сплошной цвет.</summary>
public sealed record BackgroundOption(string Id, string Name)
{
    public bool IsSolid => Id == Backgrounds.SolidId;

    /// <summary>Миниатюра 224×126 для выбора в настройках.</summary>
    public ImageSource Thumbnail => Backgrounds.Load($"Assets/Backgrounds/thumbs/{Id}.jpg", 224);
}

public static class Backgrounds
{
    public const string SolidId = "solid";
    public const string DefaultId = "lumen-waves-b";

    /// <summary>Набор фонов. Файлы лежат в Assets/Backgrounds.</summary>
    public static IReadOnlyList<BackgroundOption> All { get; } =
    [
        new(SolidId, "Сплошной"),
        new("lumen-dark-a", "Тёмный"),
        new("lumen-waves-b", "Волны"),
        new("onyx-facets-b", "Грани"),
    ];

    /// <summary>Неизвестный или удалённый из набора фон заменяется фоном по умолчанию.</summary>
    public static BackgroundOption Find(string? id) =>
        All.FirstOrDefault(b => b.Id == id) ?? All.First(b => b.Id == DefaultId);

    /// <summary>
    /// Полноразмерный фон, уменьшенный при загрузке до ширины экрана:
    /// 4K-картинка в памяти занимает ~33 МБ, уменьшенная до 1920 — около 8 МБ.
    /// </summary>
    public static ImageSource? LoadFull(BackgroundOption option)
    {
        if (option.IsSolid) return null;
        var width = (int)Math.Min(3840, Math.Max(1280, SystemParameters.PrimaryScreenWidth * DpiScale()));
        return Load($"Assets/Backgrounds/{option.Id}.jpg", width);
    }

    internal static ImageSource Load(string relative, int decodeWidth)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri($"pack://application:,,,/{relative}", UriKind.Absolute);
        bmp.DecodePixelWidth = decodeWidth;
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static double DpiScale()
    {
        var src = Application.Current?.MainWindow is { } w ? PresentationSource.FromVisual(w) : null;
        return src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
    }
}
