using System.Windows;
using Onyx.Core;
using Onyx.Core.Vault;

namespace Onyx.App;

public partial class SettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly AppSettings _settings;
    private readonly VaultService? _vault;
    private readonly Action<string>? _previewBackground;

    public SettingsWindow(AppSettings settings, VaultService? vault = null, Action<string>? previewBackground = null)
    {
        InitializeComponent();
        var version = typeof(SettingsWindow).Assembly.GetName().Version;
        VersionText.Text = version == null ? "" : $"Onyx {version.ToString(3)}";
        _settings = settings;
        _vault = vault;
        _previewBackground = previewBackground;

        // Окно выше экрана не делаем — содержимое прокручивается.
        MaxHeight = SystemParameters.WorkArea.Height - 40;
        BackgroundList.ItemsSource = Backgrounds.All;
        BackgroundList.SelectedItem = Backgrounds.Find(settings.Background);
        DatabaseSection.Visibility = vault is { IsOpen: true } ? Visibility.Visible : Visibility.Collapsed;
        UpdateDatabaseName();
        AutoLockBox.Text = settings.AutoLockMinutes.ToString();
        LockOnWinLockBox.IsChecked = settings.LockOnWindowsLock;
        LockOnMinimizeBox.IsChecked = settings.LockOnMinimize;
        ClipboardBox.Text = settings.ClipboardClearSeconds.ToString();
        RdpBox.Text = settings.RdpCredentialSeconds.ToString();
        UpdateProtocolStatus();
        CommandInPathBox.IsChecked = settings.CommandInPath;
        CheckForUpdatesBox.IsChecked = settings.CheckForUpdates;
        var exePath = Environment.ProcessPath;
        PathStatus.Text = exePath != null && PathRegistration.IsRegistered(exePath)
            ? "Сейчас: команда onyx установлена (" + PathRegistration.BinDir + ")."
            : "Сейчас: команда onyx не установлена.";
    }

    /// <summary>Название базы поменялось — главное окно обновит подпись.</summary>
    public bool DatabaseRenamed { get; private set; }

    private void BackgroundList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        // Сразу показываем выбранный фон в главном окне; «Отмена» его вернёт.
        if (BackgroundList.SelectedItem is BackgroundOption b) _previewBackground?.Invoke(b.Id);
    }

    private void UpdateDatabaseName()
    {
        if (_vault is { IsOpen: true })
            DatabaseNameText.Text = _vault.DatabaseName.Length > 0 ? _vault.DatabaseName : "(без названия)";
    }

    private void RenameDatabase_Click(object sender, RoutedEventArgs e)
    {
        if (_vault is not { IsOpen: true }) return;
        var dlg = new InputDialog("Название базы", "Название базы", "Сохранить", _vault.DatabaseName,
            name => _vault.RenameDatabase(name),
            "Видно в Onyx, KeePassXC и мобильных клиентах. На файл и мастер-пароль не влияет.") { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            DatabaseRenamed = true;
            UpdateDatabaseName();
        }
    }

    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        if (_vault is not { IsOpen: true }) return;
        var dlg = new ChangePasswordWindow(_vault) { Owner = this };
        if (dlg.ShowDialog() == true)
            await Dialogs.ShowAsync(this, "Мастер-пароль изменён. Используйте новый пароль при следующем открытии базы.");
    }

    private void UpdateProtocolStatus()
    {
        var exe = Environment.ProcessPath ?? "";
        ProtocolStatus.Text = ProtocolRegistration.IsRegistered(exe)
            ? "Схема onyx:// зарегистрирована на эту копию приложения."
            : "Схема onyx:// не зарегистрирована или указывает на другую копию приложения.";
    }

    private void Register_Click(object sender, RoutedEventArgs e)
    {
        try { ProtocolRegistration.Register(Environment.ProcessPath!); }
        catch (Exception ex) { Fail(ex.Message); }
        UpdateProtocolStatus();
    }

    private void Unregister_Click(object sender, RoutedEventArgs e)
    {
        try { ProtocolRegistration.Unregister(); }
        catch (Exception ex) { Fail(ex.Message); }
        UpdateProtocolStatus();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(AutoLockBox.Text, out var autoLock) ||
            !int.TryParse(ClipboardBox.Text, out var clip) ||
            !int.TryParse(RdpBox.Text, out var rdp))
        {
            Fail("Укажите числа.");
            return;
        }
        _settings.AutoLockMinutes = autoLock;
        _settings.ClipboardClearSeconds = clip;
        _settings.RdpCredentialSeconds = rdp;
        _settings.LockOnWindowsLock = LockOnWinLockBox.IsChecked == true;
        _settings.LockOnMinimize = LockOnMinimizeBox.IsChecked == true;
        _settings.CheckForUpdates = CheckForUpdatesBox.IsChecked == true;
        if (_settings.CommandInPath != (CommandInPathBox.IsChecked == true))
        {
            _settings.CommandInPath = CommandInPathBox.IsChecked == true;
            App.EnsurePathRegistered(_settings.CommandInPath);
        }
        if (BackgroundList.SelectedItem is BackgroundOption b) _settings.Background = b.Id;
        _settings.Normalize();
        DialogResult = true;
    }

    private void Fail(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
