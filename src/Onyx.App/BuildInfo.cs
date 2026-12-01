using System.Reflection;

namespace Onyx.App;

/// <summary>
/// Версия и вариант сборки. Оба задаёт release.yml: версию — из тега vX.Y.Z, вариант — full или lite
/// (свойство OnyxFlavor в Onyx.App.csproj). Сборка без этих параметров — dev, локальная, для разработки.
/// </summary>
internal static class BuildInfo
{
    private static readonly string Flavor =
        typeof(BuildInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "OnyxFlavor")?.Value?.ToLowerInvariant() ?? "dev";

    /// <summary>Локальная сборка: версии у неё нет, обновления не проверяются.</summary>
    public static bool IsDev => Flavor is not ("full" or "lite");

    /// <summary>Сборка без среды .NET — ей предлагается архив -lite.</summary>
    public static bool IsLite => Flavor == "lite";

    public static Version Version => typeof(BuildInfo).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>Для показа: «0.5.0» или «dev».</summary>
    public static string DisplayVersion => IsDev ? "dev" : Version.ToString(3);
}
