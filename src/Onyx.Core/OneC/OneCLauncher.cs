using System.Diagnostics;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;

namespace Onyx.Core.OneC;

public enum OneCMode { Enterprise, Designer }

public enum OneCBaseKind { Server, File, Web }

/// <summary>
/// Проверенное расположение информационной базы 1С. Значения проверяются строго:
/// ни одно из них не может закрыть кавычки или добавить в командную строку 1С свой параметр.
/// </summary>
public sealed record OneCTarget(OneCBaseKind Kind, string Location, string? Version)
{
    // Сервер: имя или IP, необязательный порт; несколько серверов кластера — через запятую.
    private static readonly Regex ServerList = new(
        @"^[A-Za-z0-9](?:[A-Za-z0-9.\-]{0,252})(?::\d{1,5})?(?:,[A-Za-z0-9](?:[A-Za-z0-9.\-]{0,252})(?::\d{1,5})?)*$",
        RegexOptions.CultureInvariant);

    // Имя базы в кластере: буквы, цифры, пробел, _ . -
    private static readonly Regex BaseName = new(@"^[\p{L}\p{N}_][\p{L}\p{N}_ .\-]{0,63}$", RegexOptions.CultureInvariant);

    private static readonly Regex VersionRx = new(@"^8\.\d{1,2}\.\d{1,3}\.\d{1,5}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Определяет тип базы по заполненным полям: сервер + база, путь к файловой базе или веб-адрес.
    /// </summary>
    public static bool TryCreate(string? server, string? baseName, string? path, string? url, string? version,
                                 out OneCTarget? target, out string? error)
    {
        target = null;
        error = null;
        server = server?.Trim() ?? "";
        baseName = baseName?.Trim() ?? "";
        path = path?.Trim() ?? "";
        url = url?.Trim() ?? "";
        version = version?.Trim() ?? "";

        if (version.Length > 0 && !VersionRx.IsMatch(version))
        {
            error = "Версия платформы 1С должна быть вида 8.3.24.1548.";
            return false;
        }
        var ver = version.Length > 0 ? version : null;

        if (server.Length > 0 || baseName.Length > 0)
        {
            if (server.Length == 0) { error = "Не указан сервер 1С."; return false; }
            if (baseName.Length == 0) { error = "Не указано имя базы на сервере 1С."; return false; }
            if (!ServerList.IsMatch(server) || !PortsValid(server)) { error = "Сервер 1С указан неверно. Пример: srv1c или srv1c:1541."; return false; }
            if (!BaseName.IsMatch(baseName)) { error = "Имя базы 1С содержит недопустимые символы."; return false; }
            target = new OneCTarget(OneCBaseKind.Server, server + "\\" + baseName, ver);
            return true;
        }
        if (path.Length > 0)
        {
            path = path.TrimEnd('\\', '/');
            if (!IsSafeText(path) || !(IsDrivePath(path) || IsUncPath(path)))
            {
                error = "Путь к файловой базе 1С должен быть полным: C:\\Базы\\Бухгалтерия или \\\\сервер\\папка.";
                return false;
            }
            target = new OneCTarget(OneCBaseKind.File, path, ver);
            return true;
        }
        if (url.Length > 0)
        {
            if (!IsSafeText(url) || url.Contains(' ') ||
                !Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            {
                error = "Адрес веб-базы 1С должен начинаться с http:// или https://.";
                return false;
            }
            target = new OneCTarget(OneCBaseKind.Web, url, ver);
            return true;
        }
        error = "Не указано расположение базы 1С.";
        return false;
    }

    private static bool PortsValid(string servers) =>
        servers.Split(',').All(s => !s.Contains(':') || int.Parse(s[(s.IndexOf(':') + 1)..]) is >= 1 and <= 65535);

    private static bool IsDrivePath(string p) =>
        p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':' && (p.Length == 2 || p[2] == '\\' || p[2] == '/');

    private static bool IsUncPath(string p) => p.StartsWith(@"\\", StringComparison.Ordinal) && p.Length > 2 && p[2] != '\\';

    /// <summary>Без кавычек и управляющих символов — такие значения нельзя безопасно передать 1С.</summary>
    internal static bool IsSafeText(string s) => s.Length > 0 && !s.Contains('"') && !s.Any(char.IsControl);

    /// <summary>Параметр расположения базы для командной строки 1С.</summary>
    public string LocationArgument => Kind switch
    {
        OneCBaseKind.Server => $"/S\"{Location}\"",
        OneCBaseKind.File => $"/F\"{Location}\"",
        _ => $"/WS\"{Location}\"",
    };
}

/// <summary>
/// Запуск 1С в режиме предприятия или конфигуратора.
/// Пароль попадает в командную строку только если в записи выбран автоматический способ входа.
/// </summary>
public static class OneCLauncher
{
    /// <summary>
    /// Собирает аргументы командной строки 1С. <paramref name="password"/> — только для автоматического входа,
    /// иначе null. Строка с паролем не должна попадать в логи и сообщения.
    /// </summary>
    public static string BuildArguments(OneCMode mode, OneCTarget target, string? userName, string? password)
    {
        var sb = new StringBuilder(mode == OneCMode.Designer ? "DESIGNER" : "ENTERPRISE");
        sb.Append(' ').Append(target.LocationArgument);
        userName = userName?.Trim();
        if (!string.IsNullOrEmpty(userName))
        {
            if (!OneCTarget.IsSafeText(userName)) throw new OneCException("Имя пользователя 1С содержит кавычки или служебные символы.");
            sb.Append(" /N\"").Append(userName).Append('"');
            if (!string.IsNullOrEmpty(password))
            {
                if (!OneCTarget.IsSafeText(password))
                    throw new OneCException("Пароль содержит кавычки или служебные символы и не может быть передан 1С автоматически. Выберите ввод пароля вручную.");
                sb.Append(" /P\"").Append(password).Append('"');
            }
        }
        return sb.ToString();
    }

    /// <summary>Находит исполняемый файл платформы: нужной версии или стартер 1cestart.exe.</summary>
    public static string FindExecutable(string? version, IEnumerable<string>? programFilesRoots = null)
    {
        var roots = (programFilesRoots ?? DefaultRoots()).Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (version != null)
        {
            foreach (var root in roots)
            {
                var exe = Path.Combine(root, "1cv8", version, "bin", "1cv8.exe");
                if (File.Exists(exe)) return exe;
            }
            throw new OneCException($"Платформа 1С {version} не установлена на этом компьютере.");
        }
        foreach (var root in roots)
        {
            var exe = Path.Combine(root, "1cv8", "common", "1cestart.exe");
            if (File.Exists(exe)) return exe;
        }
        throw new OneCException("Платформа 1С не найдена: нет 1cestart.exe в Program Files\\1cv8\\common.");
    }

    private static IEnumerable<string> DefaultRoots() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
    ];

    public static void Start(OneCMode mode, OneCTarget target, string? userName, string? password)
    {
        var exe = FindExecutable(target.Version);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = BuildArguments(mode, target, userName, password),
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        try
        {
            using var _ = Process.Start(psi);
        }
        catch (Win32Exception ex)
        {
            // Сообщение берём по коду ошибки Windows: в нём точно нет аргументов командной строки.
            throw new OneCException($"Не удалось запустить 1С ({Path.GetFileName(exe)}): {new Win32Exception(ex.NativeErrorCode).Message}");
        }
    }
}

public sealed class OneCException(string message) : Exception(message);
