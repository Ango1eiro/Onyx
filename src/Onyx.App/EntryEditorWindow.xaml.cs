using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Onyx.Core;
using Onyx.Core.Vault;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;

namespace Onyx.App;

public partial class EntryEditorWindow : FluentWindow
{
    private readonly EntryEditModel _model;
    private readonly Func<EntryEditModel, string> _save;
    private readonly ObservableCollection<CustomField> _fields;

    public string? SavedId { get; private set; }

    public EntryEditorWindow(EntryEditModel model, IEnumerable<string> groups, IEnumerable<string> knownTags,
        Func<EntryEditModel, string> save)
    {
        InitializeComponent();
        _model = model;
        _save = save;
        Title = model.Id == null ? "Новая запись" : "Правка записи";
        TitleBarControl.Title = Title;

        TitleBox.Text = model.Title;
        GroupBox.ItemsSource = groups.ToList();
        GroupBox.Text = model.GroupPath;
        UserBox.Text = model.UserName;
        PwdBox.Password = model.Password;
        UrlBox.Text = model.Url;
        HostBox.Text = model.RdpHost;
        PortBox.Text = model.RdpPort == EntryFields.DefaultRdpPort ? "" : model.RdpPort.ToString();
        DomainBox.Text = model.RdpDomain;
        OneCServerBox.Text = model.OneCServer;
        OneCBaseBox.Text = model.OneCBase;
        OneCPathBox.Text = model.OneCPath;
        OneCUrlBox.Text = model.OneCUrl;
        OneCVersionBox.Text = model.OneCVersion;
        OneCKindBox.SelectedIndex =
            model.OneCServer.Length > 0 || model.OneCBase.Length > 0 ? 1
            : model.OneCPath.Length > 0 ? 2
            : model.OneCUrl.Length > 0 ? 3
            : 0;
        (model.OneCAutoLogin ? OneCAutoLogin : OneCManualLogin).IsChecked = true;
        AiAccessBox.IsChecked = model.AiAccess;
        NotesBox.Text = model.Notes;
        FavoriteBox.IsChecked = model.Tags.Any(IsFavoriteTag);
        TagsBox.Text = string.Join(", ", model.Tags.Where(t => !IsFavoriteTag(t)));
        // Подсказки: уже используемые в базе метки и несколько типовых.
        TagSuggestions.ItemsSource = knownTags
            .Concat(["Сервер", "RDP", "1С", "Прод", "Тест", "VPN", "SSH", "Веб"])
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        _fields = new ObservableCollection<CustomField>(model.CustomFields);
        FieldsList.ItemsSource = _fields;
        _fields.CollectionChanged += (_, _) => UpdateFieldsVisibility();
        UpdateFieldsVisibility();

        Loaded += (_, _) => TitleBox.Focus();
        Closed += (_, _) => { PwdBox.Clear(); PwdText.Clear(); _model.Password = ""; };
    }

    public void SetTitle(string title)
    {
        Title = title;
        TitleBarControl.Title = title;
    }

    private static bool IsFavoriteTag(string t) => t.Equals(EntryTags.Favorite, StringComparison.CurrentCultureIgnoreCase);

    private void TagSuggestion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Content is not string tag) return;
        var tags = EntryTags.Parse(TagsBox.Text);
        if (!tags.Contains(tag, StringComparer.CurrentCultureIgnoreCase)) tags.Add(tag);
        TagsBox.Text = string.Join(", ", tags);
    }

    private void UpdateFieldsVisibility()
    {
        bool any = _fields.Count > 0;
        FieldsHeader.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        NoFieldsText.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AddField_Click(object sender, RoutedEventArgs e)
    {
        _fields.Add(new CustomField());
        // Фокус — в поле имени новой строки.
        Dispatcher.BeginInvoke(() =>
        {
            if (FieldsList.ItemContainerGenerator.ContainerFromIndex(_fields.Count - 1) is FrameworkElement row)
                FindChild<System.Windows.Controls.TextBox>(row)?.Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void RemoveField_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CustomField f) _fields.Remove(f);
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            if (FindChild<T>(child) is { } found) return found;
        }
        return null;
    }

    private void NotesBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        ClearNotesButton.Visibility = NotesBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void ClearNotes_Click(object sender, RoutedEventArgs e)
    {
        NotesBox.Clear();
        NotesBox.Focus();
    }

    private void OneCKind_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (OneCPanel == null) return; // ещё идёт InitializeComponent
        int kind = OneCKindBox.SelectedIndex;
        OneCPanel.Visibility = kind > 0 ? Visibility.Visible : Visibility.Collapsed;
        OneCServerPanel.Visibility = kind == 1 ? Visibility.Visible : Visibility.Collapsed;
        OneCFilePanel.Visibility = kind == 2 ? Visibility.Visible : Visibility.Collapsed;
        OneCWebPanel.Visibility = kind == 3 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AiAccess_Changed(object sender, RoutedEventArgs e)
    {
        if (AiAccessWarning == null) return;
        AiAccessWarning.Visibility = AiAccessBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OneCLogin_Changed(object sender, RoutedEventArgs e)
    {
        if (OneCAutoWarning == null) return;
        bool auto = OneCAutoLogin.IsChecked == true;
        OneCAutoWarning.Visibility = auto ? Visibility.Visible : Visibility.Collapsed;
        OneCLoginHint.Text = auto
            ? "Логин и пароль из записи передаются 1С при запуске — окно входа не показывается."
            : "Логин из записи подставляется в окно входа 1С, пароль копируется в буфер обмена — вставьте его (Ctrl+V).";
    }

    private string CurrentPassword => ShowPwd.IsChecked == true ? PwdText.Text : PwdBox.Password;

    private void ShowPwd_Changed(object sender, RoutedEventArgs e)
    {
        bool show = ShowPwd.IsChecked == true;
        if (show) PwdText.Text = PwdBox.Password; else PwdBox.Password = PwdText.Text;
        PwdText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PwdBox.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        if (!show) PwdText.Clear();
        ShowPwdIcon.Symbol = show ? SymbolRegular.EyeOff20 : SymbolRegular.Eye20;
    }

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        var p = PasswordGenerator.Generate(20);
        PwdBox.Password = p;
        if (ShowPwd.IsChecked == true) PwdText.Text = p;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        var portText = PortBox.Text.Trim();

        // «host:port» в поле хоста (частый случай при вставке) — разносим по полям.
        int colon = host.LastIndexOf(':');
        if (colon > 0 && host.IndexOf(':') == colon && portText.Length == 0)
        {
            portText = host[(colon + 1)..];
            host = host[..colon];
        }

        int port = EntryFields.DefaultRdpPort;
        if (host.Length > 0 && portText.Length > 0 && !int.TryParse(portText, out port))
        {
            Fail("Порт должен быть числом (или оставьте поле пустым — будет 3389).");
            return;
        }
        if (host.Length > 0 && !Core.Rdp.RdpTarget.TryCreate(host, port, out _, out var hostError))
        {
            Fail(hostError!);
            return;
        }

        // 1С: сохраняем только поля выбранного типа базы.
        int oneCKind = OneCKindBox.SelectedIndex;
        string server = oneCKind == 1 ? OneCServerBox.Text.Trim() : "";
        string baseName = oneCKind == 1 ? OneCBaseBox.Text.Trim() : "";
        string path = oneCKind == 2 ? OneCPathBox.Text.Trim() : "";
        string url = oneCKind == 3 ? OneCUrlBox.Text.Trim() : "";
        string version = oneCKind > 0 ? OneCVersionBox.Text.Trim() : "";
        if (oneCKind > 0 && !Core.OneC.OneCTarget.TryCreate(server, baseName, path, url, version, out _, out var oneCError))
        {
            Fail(oneCError!);
            return;
        }

        _model.Title = TitleBox.Text;
        _model.GroupPath = GroupBox.Text.Trim().Trim('/');
        _model.UserName = UserBox.Text;
        _model.Password = CurrentPassword;
        _model.Url = UrlBox.Text;
        _model.RdpHost = host;
        _model.RdpPort = port;
        _model.RdpDomain = DomainBox.Text;
        _model.OneCServer = server;
        _model.OneCBase = baseName;
        _model.OneCPath = path;
        _model.OneCUrl = url;
        _model.OneCVersion = version;
        _model.OneCAutoLogin = oneCKind > 0 && OneCAutoLogin.IsChecked == true;
        _model.AiAccess = AiAccessBox.IsChecked == true;
        _model.Notes = NotesBox.Text;
        _model.Tags = EntryTags.Parse(TagsBox.Text).Where(t => !IsFavoriteTag(t)).ToList();
        if (FavoriteBox.IsChecked == true) _model.Tags.Add(EntryTags.Favorite);
        _model.CustomFields = _fields.Where(f => !string.IsNullOrWhiteSpace(f.Name) || !string.IsNullOrEmpty(f.Value)).ToList();
        if (_model.CustomFields.Any(f => string.IsNullOrWhiteSpace(f.Name)))
        {
            Fail("У дополнительного поля не указано имя.");
            return;
        }

        try
        {
            SavedId = _save(_model);
            DialogResult = true;
        }
        catch (VaultException ex) { Fail(ex.Message); }
        catch (Exception ex) { Fail("Не удалось сохранить: " + ex.Message); }
    }

    private void Fail(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
