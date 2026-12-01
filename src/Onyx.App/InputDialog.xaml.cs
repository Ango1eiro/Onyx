using System.Windows;
using Onyx.Core.Vault;
using Wpf.Ui.Controls;

namespace Onyx.App;

/// <summary>
/// Окно ввода одной строки. Действие выполняется прямо из окна: если оно бросает
/// <see cref="VaultException"/>, текст ошибки показывается здесь же и окно не закрывается.
/// </summary>
public partial class InputDialog : FluentWindow
{
    private readonly Action<string> _apply;

    public InputDialog(string title, string caption, string okText, string initial, Action<string> apply, string? hint = null)
    {
        InitializeComponent();
        _apply = apply;
        Title = title;
        TitleBarControl.Title = title;
        CaptionText.Text = caption;
        OkButton.Content = okText;
        ValueBox.Text = initial;
        if (hint != null)
        {
            HintText.Text = hint;
            HintText.Visibility = Visibility.Visible;
        }
        Loaded += (_, _) => { ValueBox.Focus(); ValueBox.SelectAll(); };
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _apply(ValueBox.Text);
            DialogResult = true;
        }
        catch (VaultException ex)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
            ValueBox.Focus();
        }
    }
}
