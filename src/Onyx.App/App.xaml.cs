using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Onyx.Core;

namespace Onyx.App;

public partial class App : Application
{
    private SingleInstance? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // «onyx info …» — команда для ИИ-агента: без окна и без захвата единственного экземпляра.
        if (AgentCli.IsCli(e.Args))
        {
            Shutdown(AgentCli.Run(e.Args));
            return;
        }

        var arg = e.Args.FirstOrDefault();

        _instance = new SingleInstance();
        if (!_instance.IsFirst)
        {
            // Передаём ссылку (или просьбу показать окно) работающему экземпляру.
            // Неразобранные аргументы не пересылаем: их всё равно отклонит получатель.
            var msg = arg != null && OnyxLink.TryParse(arg, out _) ? arg : SingleInstance.ActivateMessage;
            SingleInstance.Send(msg);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandled;

        // Акцент WPF-UI — LumenPurple из дизайн-системы, тема всегда тёмная.
        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
            System.Windows.Media.Color.FromRgb(0x91, 0x62, 0xE8), Wpf.Ui.Appearance.ApplicationTheme.Dark);

        var settings = AppSettings.Load();
        EnsureProtocolRegistered();
        EnsurePathRegistered(settings.CommandInPath);

        MainWindow window;
        try
        {
            window = new MainWindow(settings);
        }
        catch (Exception ex)
        {
            // Без главного окна процесс остался бы висеть в фоне и держать single instance.
            System.Windows.MessageBox.Show($"Onyx не запустился: {ex.GetType().Name}\n{ex.Message}",
                "Onyx", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        MainWindow = window;
        window.Show();

        _instance.Listen(msg => Dispatcher.InvokeAsync(() => window.HandleMessageAsync(msg)).Task.Unwrap());

        if (arg != null) window.HandleExternalMessage(arg);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Регистрирует onyx:// на текущий exe, если схема не зарегистрирована или указывает на другой путь.</summary>
    public static void EnsureProtocolRegistered()
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        try
        {
            if (!ProtocolRegistration.IsRegistered(exe)) ProtocolRegistration.Register(exe);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Не удалось зарегистрировать onyx://: " + ex.GetType().Name);
        }
    }

    /// <summary>
    /// Папка Onyx в PATH пользователя — для команды «onyx info» (ИИ-агенты). При выключенной настройке убираем её.
    /// Как и onyx://, обновляется при каждом запуске, если exe перенесли.
    /// </summary>
    public static void EnsurePathRegistered(bool enabled)
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        try
        {
            if (!enabled) PathRegistration.Unregister();
            else if (!PathRegistration.IsRegistered(exe)) PathRegistration.Register(exe);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Не удалось обновить PATH: " + ex.GetType().Name);
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Показываем только тип и текст ошибки: секреты в них не передаются.
        System.Windows.MessageBox.Show(MainWindow, $"Непредвиденная ошибка: {e.Exception.GetType().Name}\n{e.Exception.Message}",
            "Onyx", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
