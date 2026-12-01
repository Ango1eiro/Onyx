using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Onyx.Core.Vault;

namespace Onyx.App;

/// <summary>
/// Командная строка для ИИ-агентов: <c>onyx info &lt;ссылка onyx:// или id&gt; [--ascii]</c>.
/// Окно не открывает и базу не читает: спрашивает уже запущенный Onyx через канал и печатает его ответ (JSON).
/// Коды выхода: 0 — данные получены, 1 — отказ или ошибка (JSON с полем "error"), 2 — неверные аргументы, 3 — Onyx не запущен.
/// </summary>
public static class AgentCli
{
    public const string InfoCommand = "info";
    /// <summary>Префикс запроса в канале.</summary>
    public const string InfoPrefix = "info ";

    /// <summary>Сколько ждём ответа: до минуты на разблокировку пользователем и запас.</summary>
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(75);

    public static bool IsCli(string[] args) =>
        args.Length > 0 && (string.Equals(args[0], InfoCommand, StringComparison.OrdinalIgnoreCase)
                            || args[0] is "help" or "--help" or "-h" or "/?");

    public static int Run(string[] args)
    {
        bool ascii = args.Any(a => string.Equals(a, "--ascii", StringComparison.OrdinalIgnoreCase));
        if (!string.Equals(args[0], InfoCommand, StringComparison.OrdinalIgnoreCase))
        {
            WriteOut(Usage);
            return 0;
        }

        var target = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        string json;
        int code;
        if (AgentInfo.ParseTarget(target) == null)
        {
            json = AgentInfo.Error("Укажите ссылку onyx://… или id записи: onyx info <ссылка или id>.");
            code = 2;
        }
        else if (!SingleInstance.IsRunning())
        {
            json = AgentInfo.Error("Onyx не запущен. Попросите пользователя открыть Onyx и разблокировать базу.");
            code = 3;
        }
        else
        {
            var response = SingleInstance.Request(InfoPrefix + target!.Trim(), ResponseTimeout);
            if (response == null)
            {
                json = AgentInfo.Error("Onyx не ответил. Попросите пользователя проверить, что Onyx открыт и база разблокирована.");
                code = 1;
            }
            else
            {
                json = response;
                code = IsError(response) ? 1 : 0;
            }
        }
        WriteOut((ascii ? AgentInfo.ToAscii(json) : json) + Environment.NewLine);
        return code;
    }

    private const string Usage = """
        Onyx — данные записи для ИИ-агента.

          onyx info <ссылка onyx://… или id записи> [--ascii]

        Печатает JSON со всеми данными записи (логин, пароль, параметры RDP и 1С, доп. поля).
        Работает, только если Onyx запущен и разблокирован, а в записи включён «Доступ для ИИ-агентов».
        --ascii — вывести кириллицу как \uXXXX (для консолей не в UTF-8).
        """;

    private static bool IsError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out _);
        }
        catch (JsonException) { return true; }
    }

    // ---------- Вывод из оконного приложения ----------

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr h, out int mode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool WriteConsoleW(IntPtr h, string text, int length, out int written, IntPtr reserved);

    /// <summary>
    /// Onyx.exe — оконное приложение. Если вывод перенаправлен (так запускают агенты) — пишем UTF-8 в него;
    /// если запустили из обычной консоли — подключаемся к ней и пишем Unicode через WriteConsoleW.
    /// </summary>
    private static void WriteOut(string text)
    {
        const int STD_OUTPUT_HANDLE = -11;
        var h = GetStdHandle(STD_OUTPUT_HANDLE);
        if (h == IntPtr.Zero || h == new IntPtr(-1))
        {
            AttachConsole(-1); // консоль родительского процесса
            h = GetStdHandle(STD_OUTPUT_HANDLE);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return;
        }
        if (GetConsoleMode(h, out _))
        {
            WriteConsoleW(h, text, text.Length, out _, IntPtr.Zero);
            return;
        }
        using var stdout = Console.OpenStandardOutput();
        var bytes = new UTF8Encoding(false).GetBytes(text);
        stdout.Write(bytes, 0, bytes.Length);
        stdout.Flush();
    }
}
