using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Win32;

namespace Onyx.App;

public partial class NewDatabaseWindow : Wpf.Ui.Controls.FluentWindow
{
    private byte[]? _password;

    /// <summary>Заполняются при нажатии «Создать» — обычные строки, их можно передавать в фоновый поток.</summary>
    public string FilePath { get; private set; } = "";
    public string DatabaseName { get; private set; } = "";

    public NewDatabaseWindow() => InitializeComponent();

    /// <summary>Отдаёт пароль один раз; вызывающий код затирает массив.</summary>
    public byte[] TakePassword()
    {
        var p = _password ?? [];
        _password = null;
        return p;
    }

    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "База KeePass (*.kdbx)|*.kdbx", FileName = "access.kdbx", Title = "Где создать базу" };
        if (dlg.ShowDialog(this) == true) PathBox.Text = dlg.FileName;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        FilePath = PathBox.Text;
        DatabaseName = NameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(FilePath)) { Fail("Выберите, где создать файл."); return; }
        if (Pwd1.SecurePassword.Length < 8) { Fail("Мастер-пароль — не короче 8 символов."); return; }
        if (!ChangePasswordWindow.SecureEquals(Pwd1.SecurePassword, Pwd2.SecurePassword)) { Fail("Пароли не совпадают."); return; }
        if (System.IO.File.Exists(FilePath) &&
            System.Windows.MessageBox.Show(this, "Файл уже существует. Перезаписать его новой пустой базой?", "Новая база",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        _password = SecretInput.ToUtf8(Pwd1.SecurePassword);
        Pwd1.Clear();
        Pwd2.Clear();
        DialogResult = true;
    }

    private void Fail(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
