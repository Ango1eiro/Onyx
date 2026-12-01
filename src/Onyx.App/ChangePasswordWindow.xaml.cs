using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using Onyx.Core.Vault;
using Wpf.Ui.Controls;

namespace Onyx.App;

public partial class ChangePasswordWindow : FluentWindow
{
    private readonly VaultService _vault;
    private bool _busy;

    public ChangePasswordWindow(VaultService vault)
    {
        InitializeComponent();
        _vault = vault;
        DbText.Text = "База: " + Path.GetFileName(vault.FilePath);
        Loaded += (_, _) => CurrentBox.Focus();
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
        Closed += (_, _) => { CurrentBox.Clear(); NewBox.Clear(); RepeatBox.Clear(); };
    }

    private async void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (CurrentBox.SecurePassword.Length == 0) { Fail("Введите текущий мастер-пароль."); return; }
        if (NewBox.SecurePassword.Length < 8) { Fail("Новый мастер-пароль — не короче 8 символов."); return; }
        if (!SecureEquals(NewBox.SecurePassword, RepeatBox.SecurePassword)) { Fail("Новые пароли не совпадают."); return; }

        var current = SecretInput.ToUtf8(CurrentBox.SecurePassword);
        var fresh = SecretInput.ToUtf8(NewBox.SecurePassword);
        SetBusy(true);
        try
        {
            // Формирование ключа (Argon2) занимает заметное время — не блокируем окно.
            await Task.Run(() => _vault.ChangeMasterPassword(current, fresh));
            // Сначала снимаем «занято»: обработчик Closing не даёт закрыть окно во время операции.
            SetBusy(false);
            DialogResult = true;
        }
        catch (VaultException ex) { Fail(ex.Message); }
        catch (Exception ex) { Fail("Не удалось сменить пароль: " + ex.Message); }
        finally
        {
            Array.Clear(current);
            Array.Clear(fresh);
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        OkButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
        OkText.Text = busy ? "Меняю…" : "Сменить пароль";
        Cursor = busy ? Cursors.Wait : null;
    }

    private void Fail(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    internal static bool SecureEquals(System.Security.SecureString a, System.Security.SecureString b)
    {
        if (a.Length != b.Length) return false;
        IntPtr pa = Marshal.SecureStringToGlobalAllocUnicode(a), pb = Marshal.SecureStringToGlobalAllocUnicode(b);
        try
        {
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                diff |= Marshal.ReadInt16(pa, i * 2) ^ Marshal.ReadInt16(pb, i * 2);
            return diff == 0;
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(pa);
            Marshal.ZeroFreeGlobalAllocUnicode(pb);
        }
    }
}
