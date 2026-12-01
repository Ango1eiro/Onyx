using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace Onyx.App;

/// <summary>
/// Копирование секретов в буфер обмена: без попадания в журнал буфера Windows и облачный буфер,
/// с автоочисткой, если содержимое за это время не заменили.
/// </summary>
public sealed class ClipboardService
{
    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private readonly DispatcherTimer _timer = new();
    private uint _ourSequence;
    private DateTime _clearAt;

    public event Action<int>? Tick;     // секунд до очистки
    public event Action? Cleared;

    public int ClearSeconds { get; set; } = 20;

    public ClipboardService()
    {
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => OnTick();
    }

    public void CopySecret(string text)
    {
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, text);
        // Форматы, по которым Windows не сохраняет содержимое в журнал (Win+V) и облачный буфер.
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));
        SetWithRetry(data);

        _ourSequence = GetClipboardSequenceNumber();
        _clearAt = DateTime.UtcNow.AddSeconds(ClearSeconds);
        _timer.Start();
        Tick?.Invoke(ClearSeconds);
    }

    /// <summary>Обычное копирование (ссылки и прочие несекретные данные), без автоочистки.</summary>
    public static void CopyPlain(string text) => SetWithRetry(new DataObject(DataFormats.UnicodeText, text));

    /// <summary>Очищает буфер, если в нём всё ещё наше содержимое.</summary>
    public void ClearIfOurs()
    {
        if (!_timer.IsEnabled) return;
        _timer.Stop();
        if (GetClipboardSequenceNumber() == _ourSequence)
        {
            try { Clipboard.Clear(); } catch (COMException) { }
        }
        Cleared?.Invoke();
    }

    private void OnTick()
    {
        var left = (int)Math.Ceiling((_clearAt - DateTime.UtcNow).TotalSeconds);
        if (left <= 0) ClearIfOurs();
        else Tick?.Invoke(left);
    }

    private static void SetWithRetry(DataObject data)
    {
        for (int i = 0; ; i++)
        {
            try { Clipboard.SetDataObject(data, false); return; }
            catch (COMException) when (i < 5) { Thread.Sleep(50); }
        }
    }
}
