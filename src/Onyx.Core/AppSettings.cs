using System.Text.Json;

namespace Onyx.Core;

/// <summary>Настройки приложения. Секретов здесь нет — только путь к базе и параметры поведения.</summary>
public sealed class AppSettings
{
    public string? LastDatabasePath { get; set; }
    public int AutoLockMinutes { get; set; } = 10;
    public bool LockOnMinimize { get; set; }
    public bool LockOnWindowsLock { get; set; } = true;
    public int ClipboardClearSeconds { get; set; } = 20;
    public int RdpCredentialSeconds { get; set; } = 30;
    /// <summary>Добавлять папку Onyx в PATH пользователя, чтобы работала команда «onyx info» для ИИ-агентов.</summary>
    public bool CommandInPath { get; set; } = true;
    /// <summary>При запуске спрашивать GitHub о новой версии (единственное обращение Onyx к сети).</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Фон окна (идентификатор из набора приложения); null — фон по умолчанию.</summary>
    public string? Background { get; set; }
    /// <summary>Ширина правой панели (карточки записи), px.</summary>
    public int DetailsPanelWidth { get; set; } = DefaultDetailsPanelWidth;
    public const int DefaultDetailsPanelWidth = 430;
    /// <summary>Ширина левой панели (группы), px; 250 — минимум и значение по умолчанию.</summary>
    public int GroupsPanelWidth { get; set; } = DefaultGroupsPanelWidth;
    public const int DefaultGroupsPanelWidth = 250;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Onyx", "settings.json");

    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path))
                return (JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new()).Normalize();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new AppSettings();
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(Normalize(), Json));
    }

    public AppSettings Normalize()
    {
        AutoLockMinutes = Math.Clamp(AutoLockMinutes, 0, 24 * 60);
        ClipboardClearSeconds = Math.Clamp(ClipboardClearSeconds, 5, 300);
        RdpCredentialSeconds = Math.Clamp(RdpCredentialSeconds, 5, 300);
        DetailsPanelWidth = Math.Clamp(DetailsPanelWidth, 320, 1200);
        GroupsPanelWidth = Math.Clamp(GroupsPanelWidth, DefaultGroupsPanelWidth, 800);
        return this;
    }
}
