using Microsoft.Win32;

namespace Onyx.Core;

/// <summary>Регистрация схемы onyx:// для текущего пользователя (HKCU, без прав администратора).</summary>
public static class ProtocolRegistration
{
    private const string KeyPath = @"Software\Classes\" + OnyxLink.Scheme;

    public static string BuildCommand(string exePath) => $"\"{exePath}\" \"%1\"";

    public static bool IsRegistered(string exePath)
    {
        using var cmd = Registry.CurrentUser.OpenSubKey(KeyPath + @"\shell\open\command");
        return string.Equals(cmd?.GetValue(null) as string, BuildCommand(exePath), StringComparison.OrdinalIgnoreCase);
    }

    public static void Register(string exePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        key.SetValue(null, "URL:Onyx Protocol");
        key.SetValue("URL Protocol", "");
        using (var icon = key.CreateSubKey("DefaultIcon"))
            icon.SetValue(null, $"\"{exePath}\",0");
        using var cmd = key.CreateSubKey(@"shell\open\command");
        cmd.SetValue(null, BuildCommand(exePath));
    }

    public static void Unregister() =>
        Registry.CurrentUser.DeleteSubKeyTree(KeyPath, throwOnMissingSubKey: false);
}
