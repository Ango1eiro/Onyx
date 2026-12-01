using System.Windows;
using UiMessageBox = Wpf.Ui.Controls.MessageBox;
using UiMessageBoxResult = Wpf.Ui.Controls.MessageBoxResult;

namespace Onyx.App;

/// <summary>Сообщения и подтверждения в стиле Fluent.</summary>
internal static class Dialogs
{
    public static async Task ShowAsync(Window owner, string text, string title = "Onyx")
    {
        var box = new UiMessageBox
        {
            Owner = owner,
            Title = title,
            Content = text,
            CloseButtonText = "Понятно",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        await box.ShowDialogAsync();
    }

    public static async Task<bool> ConfirmAsync(Window owner, string title, string text, string confirmText)
    {
        var box = new UiMessageBox
        {
            Owner = owner,
            Title = title,
            Content = text,
            PrimaryButtonText = confirmText,
            PrimaryButtonAppearance = Wpf.Ui.Controls.ControlAppearance.Danger,
            CloseButtonText = "Отмена",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        return await box.ShowDialogAsync() == UiMessageBoxResult.Primary;
    }
}
