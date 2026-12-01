using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using Onyx.Core.Vault;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace Onyx.App;

/// <summary>
/// Векторная иконка типа записи в цвете токена дизайн-системы (Onyx.Entry*).
/// Для 1С — своя иконка: цилиндр базы с надписью «1С» (без фирменных цветов 1С).
/// </summary>
public sealed class KindIcon : ContentControl
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(EntryKind), typeof(KindIcon),
        new PropertyMetadata(EntryKind.Password, (d, _) => ((KindIcon)d).Rebuild()));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(KindIcon),
        new PropertyMetadata(20.0, (d, _) => ((KindIcon)d).Rebuild()));

    public EntryKind Kind { get => (EntryKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    public KindIcon()
    {
        Focusable = false;
        IsTabStop = false;
        Loaded += (_, _) => Rebuild();
    }

    private void Rebuild()
    {
        var brush = KindVisuals.Brush(Kind);
        if (Kind == EntryKind.OneC)
        {
            var canvas = new Canvas { Width = 24, Height = 24 };
            canvas.Children.Add(new Path
            {
                Stroke = brush,
                StrokeThickness = 1.6,
                Data = Geometry.Parse("M2.5,5 C2.5,2.6 21.5,2.6 21.5,5 L21.5,19 C21.5,21.4 2.5,21.4 2.5,19 Z M2.5,5 C2.5,7.4 21.5,7.4 21.5,5"),
            });
            var text = new TextBlock { Text = "1С", FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = brush };
            Canvas.SetLeft(text, 5.2);
            Canvas.SetTop(text, 7.2);
            canvas.Children.Add(text);
            Content = new Viewbox { Width = Size, Height = Size, Child = canvas };
        }
        else
        {
            Content = new SymbolIcon { Symbol = KindVisuals.Symbol(Kind), FontSize = Size, Foreground = brush };
        }
    }
}

public static class KindVisuals
{
    public static SymbolRegular Symbol(EntryKind kind) => kind switch
    {
        EntryKind.Rdp => SymbolRegular.Desktop24,
        EntryKind.Web => SymbolRegular.Globe24,
        EntryKind.Ssh => SymbolRegular.WindowConsole20,
        EntryKind.Vpn => SymbolRegular.ShieldLock24,
        EntryKind.Note => SymbolRegular.DocumentText24,
        EntryKind.OneC => SymbolRegular.Database24,
        _ => SymbolRegular.Key24,
    };

    public static Brush Brush(EntryKind kind)
    {
        var key = kind switch
        {
            EntryKind.Rdp => "Onyx.EntryRdp.Brush",
            EntryKind.Web => "Onyx.EntryWeb.Brush",
            EntryKind.Ssh => "Onyx.EntrySsh.Brush",
            EntryKind.Vpn => "Onyx.EntryVpn.Brush",
            EntryKind.Note => "Onyx.EntryNote.Brush",
            EntryKind.OneC => "Onyx.Entry1C.Brush",
            _ => "Onyx.EntryPassword.Brush",
        };
        return (Brush)Application.Current.FindResource(key);
    }
}

/// <summary>Метки «технического» смысла подсвечиваются бирюзовым, остальные — фиолетовым.</summary>
public static class TagStyle
{
    private static readonly HashSet<string> Teal = new(StringComparer.CurrentCultureIgnoreCase)
        { "Прод", "Prod", "VPN", "SSH", "Тест", "Test" };

    public static readonly IValueConverter IsTealConverter = new FuncConverter(v => v is string s && Teal.Contains(s));
}

public sealed class FuncConverter(Func<object?, object?> f) : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => f(value);
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
