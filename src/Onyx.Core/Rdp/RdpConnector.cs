using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Onyx.Core.Rdp;

/// <summary>Проверенный адрес RDP-сервера.</summary>
public sealed record RdpTarget(string Host, int Port)
{
    private static readonly Regex HostName = new(
        @"^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Принимает имя хоста, IPv4 или IPv6. Отклоняет всё, что может быть
    /// воспринято mstsc как дополнительный ключ командной строки.
    /// </summary>
    public static bool TryCreate(string? host, int port, out RdpTarget? target, out string? error)
    {
        target = null;
        error = null;
        host = host?.Trim() ?? "";
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        if (host.Length == 0) { error = "Не указан хост RDP."; return false; }
        if (port is < 1 or > 65535) { error = "Порт RDP должен быть от 1 до 65535."; return false; }

        if (IPAddress.TryParse(host, out var ip) && (ip.AddressFamily == AddressFamily.InterNetworkV6 || host.Count(c => c == '.') == 3))
        {
            target = new RdpTarget(ip.ToString(), port);
            return true;
        }
        if (!HostName.IsMatch(host)) { error = "Хост RDP содержит недопустимые символы."; return false; }
        target = new RdpTarget(host, port);
        return true;
    }

    public bool IsIPv6 => Host.Contains(':');

    /// <summary>Аргумент для <c>mstsc /v:</c>.</summary>
    public string MstscAddress
    {
        get
        {
            var h = IsIPv6 ? $"[{Host}]" : Host;
            return Port == 3389 ? h : $"{h}:{Port}";
        }
    }

    /// <summary>Имя учётной записи в Credential Manager, по которому её ищет mstsc.</summary>
    public string CredentialTarget => "TERMSRV/" + Host;
}

/// <summary>
/// Подключение по RDP в один клик: временно кладёт учётные данные в Credential Manager,
/// запускает mstsc и через заданное время удаляет их (возвращая прежние, если были).
/// </summary>
public sealed class RdpConnector
{
    private const string Marker = "Onyx: временная запись для RDP";
    private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Pending
    {
        public required string Target;
        public CredentialStore.Snapshot? Previous;
        public CancellationTokenSource Cts = new();
    }

    public TimeSpan CredentialLifetime { get; set; } = TimeSpan.FromSeconds(30);

    /// <param name="password">Символы пароля; вызывающий код затирает массив после вызова.</param>
    public void Connect(RdpTarget target, string? domain, string? userName, ReadOnlySpan<char> password)
    {
        bool withCredentials = !string.IsNullOrWhiteSpace(userName);
        if (withCredentials)
        {
            var user = BuildUserName(domain, userName!);
            StoreTemporarily(target.CredentialTarget, user, password);
        }

        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "mstsc.exe"),
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("/v:" + target.MstscAddress);

        Process? proc;
        try { proc = Process.Start(psi); }
        catch
        {
            if (withCredentials) Cleanup(target.CredentialTarget);
            throw;
        }

        if (withCredentials) ScheduleCleanup(target.CredentialTarget, proc);
    }

    public static string BuildUserName(string? domain, string userName)
    {
        userName = userName.Trim();
        domain = domain?.Trim();
        if (string.IsNullOrEmpty(domain) || userName.Contains('\\') || userName.Contains('@')) return userName;
        return domain + "\\" + userName;
    }

    /// <summary>Немедленно удаляет все временные учётные данные (при выходе или блокировке).</summary>
    public void CleanupAll()
    {
        foreach (var key in _pending.Keys.ToList()) Cleanup(key);
    }

    private void StoreTemporarily(string credTarget, string user, ReadOnlySpan<char> password)
    {
        // Если уже ждёт удаления наша запись — заменяем её, сохранив исходный снимок.
        CredentialStore.Snapshot? previous = null;
        if (_pending.TryRemove(credTarget, out var old))
        {
            old.Cts.Cancel();
            previous = old.Previous;
        }
        else
        {
            var existing = CredentialStore.Read(credTarget);
            if (existing != null && existing.Comment != Marker) previous = existing;
            else existing?.Wipe();
        }

        CredentialStore.Write(credTarget, user, password, Marker);
        _pending[credTarget] = new Pending { Target = credTarget, Previous = previous };
    }

    private void ScheduleCleanup(string credTarget, Process? proc)
    {
        if (!_pending.TryGetValue(credTarget, out var p)) return;
        var token = p.Cts.Token;
        var lifetime = CredentialLifetime;
        _ = Task.Run(async () =>
        {
            // Ждём фиксированное время, а не выхода mstsc: процесс может завершиться раньше,
            // чем клиент прочитает учётные данные (например, при передаче в уже открытое окно).
            try { await Task.Delay(lifetime, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            finally { proc?.Dispose(); }
            if (!token.IsCancellationRequested) Cleanup(credTarget);
        });
    }

    private void Cleanup(string credTarget)
    {
        if (!_pending.TryRemove(credTarget, out var p)) return;
        p.Cts.Cancel();
        try
        {
            if (CredentialStore.ReadComment(credTarget) == Marker) CredentialStore.Delete(credTarget);
            if (p.Previous != null) CredentialStore.Restore(p.Previous);
        }
        catch
        {
            // Ошибки очистки не должны ронять приложение; в сообщении всё равно не было бы секретов.
            p.Previous?.Wipe();
        }
    }
}
