using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Onyx.App;

/// <summary>
/// Один экземпляр на пользователя. Повторный запуск (в том числе по ссылке onyx://)
/// передаёт аргумент в работающий экземпляр через именованный канал, доступный только текущему пользователю.
/// Канал двусторонний: на запрос (например, <c>onyx info</c>) работающий экземпляр может вернуть ответ.
/// Сообщение — одна строка UTF-8, завершённая переводом строки; ответ — всё, что сервер записал до закрытия канала.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string ActivateMessage = "activate";
    private const int MaxMessage = 4096;
    private const int MaxResponse = 1024 * 1024;

    private static readonly string Suffix = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
    private static readonly string MutexName = @"Local\Onyx-SingleInstance-" + Suffix;
    private static readonly string PipeName = "Onyx-" + Suffix;

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();

    public bool IsFirst { get; }

    public SingleInstance()
    {
        _mutex = new Mutex(true, MutexName, out bool created);
        IsFirst = created;
    }

    /// <summary>Запущен ли Onyx у текущего пользователя (без попытки им стать).</summary>
    public static bool IsRunning()
    {
        if (!Mutex.TryOpenExisting(MutexName, out var m)) return false;
        m.Dispose();
        return true;
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    private static NamedPipeClientStream? Connect(TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        while (true)
        {
            var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            try
            {
                client.Connect(1000);
                return client;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                client.Dispose();
                if (DateTime.UtcNow >= deadline) return null;
                Thread.Sleep(200);
            }
        }
    }

    private static void WriteMessage(Stream stream, string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message.Replace('\n', ' ').Replace('\r', ' ') + "\n");
        stream.Write(bytes, 0, Math.Min(bytes.Length, MaxMessage));
        stream.Flush();
    }

    /// <summary>Отправляет сообщение первому экземпляру без ожидания ответа. Возвращает false, если он не ответил.</summary>
    public static bool Send(string message)
    {
        AllowSetForegroundWindow(-1); // разрешаем работающему экземпляру вывести окно на передний план
        using var client = Connect(TimeSpan.FromSeconds(5));
        if (client == null) return false;
        WriteMessage(client, message);
        return true;
    }

    /// <summary>
    /// Отправляет запрос и ждёт ответ. null — если работающий экземпляр не принял соединение
    /// или не ответил за <paramref name="timeout"/>.
    /// </summary>
    public static string? Request(string message, TimeSpan timeout)
    {
        AllowSetForegroundWindow(-1); // окно разблокировки может понадобиться вывести вперёд
        using var client = Connect(TimeSpan.FromSeconds(3));
        if (client == null) return null;
        WriteMessage(client, message);
        var read = Task.Run(() =>
        {
            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = client.Read(buffer, 0, buffer.Length)) > 0 && ms.Length < MaxResponse) ms.Write(buffer, 0, n);
            return Encoding.UTF8.GetString(ms.ToArray());
        });
        return read.Wait(timeout) ? read.Result : null;
    }

    /// <summary>
    /// Слушает канал. Обработчик получает сообщение и может вернуть ответ (null — без ответа).
    /// Соединения обслуживаются параллельно: долгий запрос не задерживает ссылки.
    /// </summary>
    public void Listen(Func<string, Task<string?>> onMessage)
    {
        var token = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream server;
                try
                {
                    server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(token);
                }
                catch (OperationCanceledException) { return; }
                catch (IOException) { await Task.Delay(200, token).ContinueWith(_ => { }); continue; }

                _ = ServeAsync(server, onMessage, token);
            }
        }, token);
    }

    private static async Task ServeAsync(NamedPipeServerStream server, Func<string, Task<string?>> onMessage, CancellationToken token)
    {
        using (server)
        {
            try
            {
                var buffer = new byte[MaxMessage];
                int total = 0, read;
                // Читаем до перевода строки или закрытия канала клиентом.
                while (total < buffer.Length && (read = await server.ReadAsync(buffer.AsMemory(total), token)) > 0)
                {
                    total += read;
                    if (Array.IndexOf(buffer, (byte)'\n', 0, total) >= 0) break;
                }
                var msg = Encoding.UTF8.GetString(buffer, 0, total).Trim();
                if (msg.Length == 0) return;

                var response = await onMessage(msg);
                if (response != null && server.IsConnected)
                {
                    var bytes = Encoding.UTF8.GetBytes(response);
                    await server.WriteAsync(bytes, token);
                    await server.FlushAsync(token);
                    server.WaitForPipeDrain();
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { /* клиент отключился */ }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        if (IsFirst)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
        _mutex.Dispose();
    }
}
