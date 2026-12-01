using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Onyx.Core;
using Onyx.Core.OneC;
using Onyx.Core.Rdp;
using Onyx.Core.Updates;
using Onyx.Core.Vault;
using System.Reflection;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using MenuItem = System.Windows.Controls.MenuItem;

namespace Onyx.App;

public partial class MainWindow : FluentWindow
{
    private readonly AppSettings _settings;
    private readonly VaultService _vault = new();
    private readonly RdpConnector _rdp = new();
    private readonly ClipboardService _clipboard = new();
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    private List<EntrySummary> _allEntries = [];
    private OnyxLink? _pendingLink;
    /// <summary>Запросы ИИ-агентов, ждущие разблокировки базы.</summary>
    private readonly List<TaskCompletionSource> _unlockWaiters = [];
    private static readonly TimeSpan AgentUnlockWait = TimeSpan.FromSeconds(60);
    private DateTime _lastActivity = DateTime.UtcNow;
    private bool _busy;

    private enum GroupKind { All, Favorites, Group, NoGroup, RecycleBin }

    private sealed record GroupItem(string Name, string? Path, string? Id, GroupKind Kind, SymbolRegular Icon, Brush IconBrush, int Count, Thickness Indent,
                                    string? ParentId = null)
    {
        public bool IsRealGroup => Kind == GroupKind.Group;

        /// <summary>Лежит ли группа <paramref name="other"/> внутри этой (на любой глубине).</summary>
        public bool Contains(GroupItem other) =>
            IsRealGroup && other.IsRealGroup && other.Path!.StartsWith(Path + "/", StringComparison.CurrentCultureIgnoreCase);
        /// <summary>Можно ли перенести сюда запись.</summary>
        public bool AcceptsEntries => Kind is GroupKind.Group or GroupKind.NoGroup;
    }

    /// <summary>Строка списка корзины.</summary>
    private sealed record BinRow(BinItem Item, string Subtitle)
    {
        public string Id => Item.Id;
        public string Title => Item.Title;
        public EntryKind Kind => Item.Kind;
        public bool IsGroup => Item.IsGroup;
        public bool IsEntry => !Item.IsGroup;
    }

    private List<BinItem> _binItems = [];

    private const string DragFormat = "Onyx.EntryId";
    private const string GroupDragFormat = "Onyx.GroupId";
    private Point _dragStart;
    private EntrySummary? _dragEntry;
    private GroupItem? _dragGroup;
    private ListBoxItem? _dropTarget;

    public MainWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        ApplySettings();
        ApplyBackground(_settings.Background);
        DetailsColumn.Width = new GridLength(_settings.Normalize().DetailsPanelWidth);
        GroupsColumn.Width = new GridLength(_settings.GroupsPanelWidth);

        DbPathBox.Text = _settings.LastDatabasePath ?? "";
        Loaded += (_, _) =>
        {
            MasterPasswordBox.Focus();
            _ = CheckForUpdatesAsync();
        };

        _clipboard.Tick += left =>
        {
            ClipboardPanel.Visibility = Visibility.Visible;
            ClipboardStatus.Text = $"Буфер очистится через {left} с";
        };
        _clipboard.Cleared += () => ClipboardPanel.Visibility = Visibility.Collapsed;

        InputManager.Current.PreProcessInput += (_, e) =>
        {
            if (e.StagingItem.Input is MouseButtonEventArgs or KeyEventArgs) _lastActivity = DateTime.UtcNow;
        };
        _idleTimer.Tick += (_, _) => CheckIdle();
        _idleTimer.Start();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && _settings.LockOnMinimize && _vault.IsOpen) Lock();
        };
        Activated += (_, _) => ReloadIfChangedOnDisk();
        Closed += (_, _) =>
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            _clipboard.ClearIfOurs();
            _rdp.CleanupAll();
            _vault.Close();
        };

        void FocusSearch() { if (_vault.IsOpen) { SearchBox.Focus(); SearchBox.SelectAll(); } }
        AddShortcut(Key.F, ModifierKeys.Control, FocusSearch);
        AddShortcut(Key.K, ModifierKeys.Control, FocusSearch);
        AddShortcut(Key.L, ModifierKeys.Control, () => { if (_vault.IsOpen) Lock(); });
        AddShortcut(Key.N, ModifierKeys.Control, () => { if (_vault.IsOpen) NewEntry_Click(this, new RoutedEventArgs()); });
        AddShortcut(Key.D, ModifierKeys.Control, () => { if (Selected != null) CopyEntry_Click(this, new RoutedEventArgs()); });
        AddShortcut(Key.B, ModifierKeys.Control, () => { if (Selected != null) CopyUser_Click(this, new RoutedEventArgs()); });

        ShowLockView();
    }

    private EntrySummary? Selected => EntryList.SelectedItem as EntrySummary;

    /// <summary>Ставит фон окна. Без картинки экран блокировки получает прежний градиент.</summary>
    public void ApplyBackground(string? id)
    {
        var option = Backgrounds.Find(id);
        try { BackgroundImage.Source = Backgrounds.LoadFull(option); }
        catch (Exception) { BackgroundImage.Source = null; } // повреждённый ресурс — просто без фона
        LockView.Background = BackgroundImage.Source == null
            ? (Brush)FindResource("Onyx.Midnight.Gradient")
            : Brushes.Transparent;
    }

    private void ApplySettings()
    {
        _clipboard.ClearSeconds = _settings.ClipboardClearSeconds;
        _rdp.CredentialLifetime = TimeSpan.FromSeconds(_settings.RdpCredentialSeconds);
    }

    private void AddShortcut(Key key, ModifierKeys mods, Action action)
    {
        var cmd = new RoutedCommand();
        CommandBindings.Add(new CommandBinding(cmd, (_, _) => action()));
        InputBindings.Add(new KeyBinding(cmd, key, mods));
    }

    // ================= Внешние сообщения (onyx://) =================

    /// <summary>Сообщение из канала: запрос ИИ-агента (возвращает JSON) или ссылка/активация (без ответа).</summary>
    public async Task<string?> HandleMessageAsync(string message)
    {
        if (message.StartsWith(AgentCli.InfoPrefix, StringComparison.OrdinalIgnoreCase))
            return await HandleAgentRequestAsync(message[AgentCli.InfoPrefix.Length..]);
        HandleExternalMessage(message);
        return null;
    }

    /// <summary>
    /// «onyx info»: данные записи для ИИ-агента. Только для записей с включённым доступом для ИИ.
    /// Если база заблокирована — показываем окно разблокировки и ждём пользователя до минуты.
    /// </summary>
    private async Task<string> HandleAgentRequestAsync(string arg)
    {
        var target = AgentInfo.ParseTarget(arg);
        if (target == null) return AgentInfo.Error("Не удалось разобрать ссылку или id записи.");

        if (!_vault.IsOpen)
        {
            BringToFront();
            PendingLinkText.Text = "ИИ-агент ждёт данные записи. Разблокируйте базу в течение минуты.";
            PendingLinkPanel.Visibility = Visibility.Visible;
            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _unlockWaiters.Add(waiter);
            await Task.WhenAny(waiter.Task, Task.Delay(AgentUnlockWait));
            _unlockWaiters.Remove(waiter);
            if (!_vault.IsOpen)
            {
                if (_pendingLink == null && _unlockWaiters.Count == 0) PendingLinkPanel.Visibility = Visibility.Collapsed;
                return AgentInfo.Error("Onyx заблокирован: пользователь не разблокировал базу. Попросите его ввести мастер-пароль.");
            }
        }

        var title = _vault.Find(target)?.Title;
        try
        {
            var json = _vault.GetAgentInfoJson(target);
            SetStatus($"ИИ-агент получил данные записи «{title}».", 15);
            return json;
        }
        catch (VaultException ex)
        {
            if (title != null) SetStatus($"ИИ-агент запросил данные записи «{title}» — доступ не разрешён.", 15);
            return AgentInfo.Error(ex.Message);
        }
    }

    public void HandleExternalMessage(string message)
    {
        BringToFront();
        if (message == SingleInstance.ActivateMessage) return;

        if (!OnyxLink.TryParse(message, out var link))
        {
            ShowError("Ссылка не распознана. Поддерживаются onyx://open, onyx://rdp, onyx://1c-enterprise и onyx://1c-designer.");
            return;
        }
        if (!_vault.IsOpen)
        {
            _pendingLink = link;
            PendingLinkText.Text = link!.Action switch
            {
                LinkAction.Rdp => "После разблокировки будет выполнено подключение по RDP.",
                LinkAction.OneCEnterprise => "После разблокировки запустится 1С: Предприятие.",
                LinkAction.OneCDesigner => "После разблокировки запустится конфигуратор 1С.",
                _ => "После разблокировки откроется запись по ссылке.",
            };
            PendingLinkPanel.Visibility = Visibility.Visible;
            MasterPasswordBox.Focus();
            return;
        }
        ExecuteLink(link!);
    }

    private void ExecuteLink(OnyxLink link)
    {
        var entry = _vault.Find(link.Target);
        if (entry == null)
        {
            ShowError("Запись по ссылке не найдена в открытой базе.");
            return;
        }
        SelectEntry(entry.Id);
        switch (link.Action)
        {
            case LinkAction.Rdp: ConnectRdp(entry); break;
            case LinkAction.OneCEnterprise: LaunchOneC(entry, OneCMode.Enterprise); break;
            case LinkAction.OneCDesigner: LaunchOneC(entry, OneCMode.Designer); break;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        SetForegroundWindow(new WindowInteropHelper(this).Handle);
    }

    // ================= Блокировка и разблокировка =================

    private void ShowLockView()
    {
        LockView.Visibility = Visibility.Visible;
        VaultView.Visibility = Visibility.Collapsed;
        LockErrorText.Visibility = Visibility.Collapsed;
        SearchBox.Visibility = Visibility.Collapsed;
        TitleActions.Visibility = Visibility.Collapsed;
        MasterPasswordBox.Clear();
        MasterPasswordBox.Focus();
    }

    private void Lock()
    {
        _clipboard.ClearIfOurs();
        _vault.Close();
        _allEntries = [];
        EntryList.ItemsSource = null;
        GroupList.ItemsSource = null;
        ShowDetails(null);
        SearchBox.Text = "";
        ShowLockView();
    }

    private void CheckIdle()
    {
        if (!_vault.IsOpen || _settings.AutoLockMinutes <= 0) return;
        if (DateTime.UtcNow - _lastActivity > TimeSpan.FromMinutes(_settings.AutoLockMinutes)) Lock();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock && _settings.LockOnWindowsLock)
            Dispatcher.BeginInvoke(() => { if (_vault.IsOpen) Lock(); });
    }

    private void MasterPasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Unlock_Click(sender, e);
    }

    private async void Unlock_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var path = DbPathBox.Text;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ShowLockError("Выберите существующий файл базы .kdbx.");
            return;
        }
        if (MasterPasswordBox.SecurePassword.Length == 0)
        {
            ShowLockError("Введите мастер-пароль.");
            return;
        }

        var pwd = SecretInput.ToUtf8(MasterPasswordBox.SecurePassword);
        MasterPasswordBox.Clear();
        SetBusy(true);
        try
        {
            await Task.Run(() => _vault.Open(path, pwd));
        }
        catch (VaultException ex) { ShowLockError(ex.Message); return; }
        catch (Exception ex) { ShowLockError("Не удалось открыть базу: " + ex.Message); return; }
        finally
        {
            Array.Clear(pwd);
            SetBusy(false);
        }
        OnUnlocked(path);
    }

    private void OnUnlocked(string path)
    {
        _settings.LastDatabasePath = path;
        TrySaveSettings();
        _lastActivity = DateTime.UtcNow;

        LockView.Visibility = Visibility.Collapsed;
        VaultView.Visibility = Visibility.Visible;
        SearchBox.Visibility = Visibility.Visible;
        TitleActions.Visibility = Visibility.Visible;

        DbNameText.Text = _vault.DatabaseName.Length > 0 ? _vault.DatabaseName : "Onyx";
        DbFileText.Text = Path.GetFileName(path);
        DbFileText.ToolTip = path;
        StatusText.Text = "";
        RefreshAll();

        PendingLinkPanel.Visibility = Visibility.Collapsed;
        foreach (var w in _unlockWaiters.ToList()) w.TrySetResult();
        if (_pendingLink != null)
        {
            var link = _pendingLink;
            _pendingLink = null;
            ExecuteLink(link);
        }
        else
        {
            SearchBox.Focus();
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UnlockButton.IsEnabled = !busy;
        UnlockButtonText.Text = busy ? "Открываю…" : "Разблокировать";
        Cursor = busy ? Cursors.Wait : null;
    }

    private void ShowLockError(string text)
    {
        LockErrorText.Text = text;
        LockErrorText.Visibility = Visibility.Visible;
        MasterPasswordBox.Focus();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "База KeePass (*.kdbx)|*.kdbx|Все файлы|*.*", Title = "Открыть базу" };
        if (dlg.ShowDialog(this) == true) DbPathBox.Text = dlg.FileName;
        MasterPasswordBox.Focus();
    }

    private async void CreateDb_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new NewDatabaseWindow { Owner = this };
        if (dlg.ShowDialog() != true) return;
        var pwd = dlg.TakePassword();
        // Значения берём здесь, в потоке интерфейса: из фонового потока элементы окна читать нельзя.
        var path = dlg.FilePath;
        var name = dlg.DatabaseName;
        SetBusy(true);
        try
        {
            await Task.Run(() => _vault.Create(path, pwd, name));
        }
        catch (Exception ex) { ShowLockError("Не удалось создать базу: " + ex.Message); return; }
        finally
        {
            Array.Clear(pwd);
            SetBusy(false);
        }
        DbPathBox.Text = path;
        OnUnlocked(path);
    }

    private void ReloadIfChangedOnDisk()
    {
        if (!_vault.IsOpen) return;
        try
        {
            if (_vault.ReloadIfChanged())
            {
                RefreshAll(Selected?.Id);
                SetStatus("База обновлена из файла (изменена снаружи).");
            }
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось перечитать базу: " + ex.Message, seconds: 12);
        }
    }

    // ================= Список =================

    private void RefreshAll(string? selectId = null, string? selectGroupId = null)
    {
        _allEntries = _vault.GetEntries().ToList();
        var prev = GroupList.SelectedItem as GroupItem;

        Brush B(string key) => (Brush)FindResource(key);
        var groups = new List<GroupItem>
        {
            new("Все записи", null, null, GroupKind.All, SymbolRegular.Grid20, B("Onyx.SoftAmethyst.Brush"), _allEntries.Count, new Thickness(0)),
            new("Избранное", null, null, GroupKind.Favorites, SymbolRegular.Star20, B("Onyx.Warning.Brush"),
                _allEntries.Count(e => e.IsFavorite), new Thickness(0)),
        };
        foreach (var g in _vault.GetGroups())
        {
            groups.Add(new GroupItem(g.Name, g.Path, g.Id, GroupKind.Group, SymbolRegular.Folder20, B("Onyx.EntryClient.Brush"),
                g.EntryCount, new Thickness(g.Depth * 16, 0, 0, 0), g.ParentId));
        }
        // «Без группы» показываем всегда: туда можно перенести запись.
        groups.Add(new GroupItem("Без группы", "", null, GroupKind.NoGroup, SymbolRegular.FolderProhibited20, B("Onyx.TextMuted.Brush"),
            _allEntries.Count(e => e.GroupPath.Length == 0), new Thickness(0)));
        _binItems = _vault.GetRecycleBin().ToList();
        groups.Add(new GroupItem("Корзина", null, null, GroupKind.RecycleBin, SymbolRegular.Delete20, B("Onyx.TextMuted.Brush"),
            _binItems.Count, new Thickness(0, 10, 0, 0)));

        var wantId = selectGroupId ?? prev?.Id;
        GroupList.ItemsSource = groups;
        GroupList.SelectedItem =
            groups.FirstOrDefault(g => wantId != null && g.Id == wantId) ??
            groups.FirstOrDefault(g => prev != null && prev.Id == null && g.Kind == prev.Kind) ??
            groups[0];


        ApplyFilter(selectId);
    }

    private static object ChipContent(SymbolRegular? icon, string text, int count)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (icon is { } s) panel.Children.Add(new SymbolIcon { Symbol = s, FontSize = 14, Margin = new Thickness(0, 0, 6, 0) });
        else panel.Children.Add(new KindIcon { Kind = EntryKind.OneC, Size = 14, Margin = new Thickness(0, 0, 6, 0) });
        panel.Children.Add(new TextBlock { Text = $"{text} ({count})" });
        return panel;
    }

    private static bool InGroup(EntrySummary e, string group) =>
        e.GroupPath.Equals(group, StringComparison.CurrentCultureIgnoreCase) ||
        e.GroupPath.StartsWith(group + "/", StringComparison.CurrentCultureIgnoreCase);

    private void ApplyFilter(string? selectId = null)
    {
        if (!_vault.IsOpen) return;
        selectId ??= Selected?.Id;
        var group = GroupList.SelectedItem as GroupItem;
        SetBinMode(group?.Kind == GroupKind.RecycleBin);
        if (group?.Kind == GroupKind.RecycleBin)
        {
            ShowBin();
            return;
        }
        var q = SearchBox.Text.Trim();

        IEnumerable<EntrySummary> items = _allEntries;
        switch (group?.Kind)
        {
            case GroupKind.Favorites: items = items.Where(e => e.IsFavorite); break;
            case GroupKind.NoGroup: items = items.Where(e => e.GroupPath.Length == 0); break;
            case GroupKind.Group: items = items.Where(e => InGroup(e, group.Path!)); break;
        }
        if (q.Length > 0) items = items.Where(e => e.Matches(q));

        // Счётчики на фильтрах — по текущей группе и поиску, а не по всей базе.
        var scoped = items.ToList();
        UpdateFilterCounts(scoped);

        items = scoped;
        if (FilterRdp.IsChecked == true) items = items.Where(e => e.HasRdp);
        else if (FilterOneC.IsChecked == true) items = items.Where(e => e.Kind == EntryKind.OneC);
        else if (FilterWeb.IsChecked == true) items = items.Where(e => e.Kind == EntryKind.Web);
        else if (FilterFav.IsChecked == true) items = items.Where(e => e.IsFavorite);

        var list = items.ToList();
        EntryList.ItemsSource = list;
        ListTitle.Text = group is { Kind: GroupKind.Group or GroupKind.NoGroup or GroupKind.Favorites } ? group.Name : "Хранилище";
        ListCountText.Text = q.Length > 0 ? $"Найдено: {list.Count}" : $"Записи ({list.Count})";
        EmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        EntryList.SelectedItem = list.FirstOrDefault(e => e.Id == selectId) ?? (q.Length > 0 ? list.FirstOrDefault() : null);
        if (EntryList.SelectedItem == null) ShowDetails(null);
    }

    private void UpdateFilterCounts(IReadOnlyCollection<EntrySummary> scope)
    {
        FilterAll.Content = $"Все ({scope.Count})";
        FilterRdp.Content = ChipContent(SymbolRegular.Desktop20, "RDP", scope.Count(e => e.HasRdp));
        FilterOneC.Content = ChipContent(null, "1С", scope.Count(e => e.Kind == EntryKind.OneC));
        FilterWeb.Content = ChipContent(SymbolRegular.Globe20, "Веб", scope.Count(e => e.Kind == EntryKind.Web));
        FilterFav.Content = ChipContent(SymbolRegular.Star20, "Избранные", scope.Count(e => e.IsFavorite));
    }

    /// <summary>
    /// Показывает запись: сбрасывает поиск и фильтр и выбирает слева группу, в которой она лежит
    /// («Без группы» — для записей верхнего уровня; если группы нет в списке — «Все записи»).
    /// </summary>
    private void SelectEntry(string id)
    {
        SearchBox.Text = "";
        FilterAll.IsChecked = true;
        var groups = GroupList.Items.OfType<GroupItem>().ToList();
        var path = _allEntries.FirstOrDefault(x => x.Id == id)?.GroupPath;
        GroupList.SelectedItem =
            (path == null ? null
             : path.Length == 0 ? groups.FirstOrDefault(g => g.Kind == GroupKind.NoGroup)
             : groups.FirstOrDefault(g => g.IsRealGroup && string.Equals(g.Path, path, StringComparison.CurrentCultureIgnoreCase)))
            ?? groups.FirstOrDefault();
        ApplyFilter(id);
        if (Selected != null)
        {
            EntryList.ScrollIntoView(Selected);
            (EntryList.ItemContainerGenerator.ContainerFromItem(Selected) as ListBoxItem)?.Focus();
        }
    }

    private void GroupList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();
    private void Filter_Checked(object sender, RoutedEventArgs e) => ApplyFilter();

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && EntryList.Items.Count > 0)
        {
            EntryList.SelectedIndex = Math.Max(EntryList.SelectedIndex, 0);
            (EntryList.ItemContainerGenerator.ContainerFromIndex(EntryList.SelectedIndex) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Selected is { } s && (s.HasRdp || s.HasOneC))
        {
            RunDefaultAction(s);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchBox.Text = "";
        }
    }

    private void EntryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowDetails(Selected);

    private void EntryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Двойной щелчок по звезде не должен открывать редактор.
        if (e.OriginalSource is DependencyObject d && FindAncestor<ToggleButton>(d) != null) return;
        if (Selected != null) Edit_Click(sender, e);
    }

    private void EntryList_KeyDown(object sender, KeyEventArgs e)
    {
        if (Selected == null) return;
        if (e.Key == Key.Enter && (Selected.HasRdp || Selected.HasOneC)) { RunDefaultAction(Selected); e.Handled = true; }
        else if (e.Key == Key.Delete) { Delete_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { CopyPassword_Click(sender, e); e.Handled = true; }
    }

    private void ShowDetails(EntrySummary? entry)
    {
        ShowPasswordToggle.IsChecked = false;
        PasswordText.Text = "••••••••••";
        DetailsPanel.DataContext = entry;
        DetailsScroll.Visibility = entry == null ? Visibility.Collapsed : Visibility.Visible;
        NoSelectionPanel.Visibility = entry == null ? Visibility.Visible : Visibility.Collapsed;
        if (entry == null) return;

        var hasUrl = entry.Url.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UrlLabel.Visibility = hasUrl;
        UrlRow.Visibility = hasUrl;
        NotesRow.Visibility = entry.Notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RdpDomainText.Text = entry.RdpDomain.Length > 0 ? entry.RdpDomain : "—";
        CustomFieldsList.ItemsSource = entry.CustomFields;
        DetailsScroll.ScrollToTop();
    }

    private static T? FindAncestor<T>(DependencyObject d) where T : DependencyObject
    {
        while (d != null && d is not T) d = VisualTreeHelper.GetParent(d);
        return d as T;
    }

    // ================= Действия с записью =================

    /// <summary>Enter: подключение по RDP, а у записи без RDP — запуск 1С: Предприятие.</summary>
    private void RunDefaultAction(EntrySummary entry)
    {
        if (entry.HasRdp) ConnectRdp(entry);
        else if (entry.HasOneC) LaunchOneC(entry, OneCMode.Enterprise);
    }

    private void OneCEnterprise_Click(object sender, RoutedEventArgs e)
    {
        if (Selected != null) LaunchOneC(Selected, OneCMode.Enterprise);
    }

    private void OneCDesigner_Click(object sender, RoutedEventArgs e)
    {
        if (Selected != null) LaunchOneC(Selected, OneCMode.Designer);
    }

    /// <summary>
    /// Запуск 1С. При автоматическом входе пароль передаётся в параметрах запуска,
    /// иначе подставляется только логин, а пароль копируется в буфер обмена.
    /// </summary>
    private void LaunchOneC(EntrySummary entry, OneCMode mode)
    {
        if (entry.OneC is not { } target)
        {
            ShowError("В записи не указана база 1С или её параметры заполнены с ошибкой.");
            return;
        }
        var what = mode == OneCMode.Designer ? "конфигуратор" : "1С: Предприятие";
        try
        {
            bool auto = entry.OneCAutoLogin && entry.HasUserName && entry.HasPassword;
            OneCLauncher.Start(mode, target, entry.UserName, auto ? _vault.GetPassword(entry.Id).ReadString() : null);
            if (!auto && entry.HasPassword)
            {
                _clipboard.CopySecret(_vault.GetPassword(entry.Id).ReadString());
                SetStatus($"Запускается {what}. Пароль скопирован — вставьте его в окно входа (Ctrl+V).", 15);
            }
            else
            {
                SetStatus($"Запускается {what}: {target.Location}");
            }
        }
        catch (OneCException ex) { ShowError(ex.Message); }
        catch (Exception ex) { ShowError("Не удалось запустить 1С: " + ex.GetType().Name); }
    }

    private void CopyOneC_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { HasOneC: true }) return;
        ClipboardService.CopyPlain(Selected.OneCLocation);
        SetStatus("Расположение базы 1С скопировано.");
    }

    private void Rdp_Click(object sender, RoutedEventArgs e)
    {
        if (Selected != null) ConnectRdp(Selected);
    }

    private void ConnectRdp(EntrySummary entry)
    {
        if (!RdpTarget.TryCreate(entry.RdpHost, entry.RdpPort, out var target, out var error))
        {
            ShowError(error!);
            return;
        }
        char[] pwd = [];
        try
        {
            pwd = entry.UserName.Length > 0 ? _vault.GetPassword(entry.Id).ReadChars() : [];
            _rdp.Connect(target!, entry.RdpDomain, entry.UserName, pwd);
            SetStatus($"Запущено подключение к {target!.MstscAddress}");
        }
        catch (Exception ex)
        {
            ShowError("Не удалось запустить подключение: " + ex.Message);
        }
        finally
        {
            Array.Clear(pwd);
        }
    }

    private async void Star_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        var keepSelected = Selected?.Id ?? id;
        var (ok, now) = await RunSavingAsync(() => _vault.ToggleFavorite(id));
        if (!ok) { RefreshAll(keepSelected); return; }
        RefreshAll(keepSelected);
        SetStatus(now ? "Добавлено в избранное." : "Убрано из избранного.");
    }

    private void CopyUser_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { HasUserName: true }) return;
        ClipboardService.CopyPlain(Selected.UserName);
        SetStatus("Логин скопирован.");
    }

    private void CopyPassword_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { HasPassword: true }) return;
        _clipboard.CopySecret(_vault.GetPassword(Selected.Id).ReadString());
        SetStatus("Пароль скопирован.");
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (Selected == null) return;
        ClipboardService.CopyPlain(Selected.Url);
        SetStatus("URL скопирован.");
    }

    private void CopyRdp_Click(object sender, RoutedEventArgs e)
    {
        if (Selected == null || (sender as FrameworkElement)?.Tag is not string what) return;
        var value = what switch
        {
            "host" => Selected.RdpHost,
            "port" => Selected.RdpPort.ToString(),
            _ => Selected.RdpDomain,
        };
        ClipboardService.CopyPlain(value);
        SetStatus("Скопировано: " + value);
    }

    private void CopyField_Click(object sender, RoutedEventArgs e)
    {
        if (Selected == null || (sender as FrameworkElement)?.Tag is not string name) return;
        var field = Selected.CustomFields.FirstOrDefault(f => f.Name == name);
        if (field == null) return;
        if (field.IsProtected) _clipboard.CopySecret(_vault.GetFieldValue(Selected.Id, name).ReadString());
        else ClipboardService.CopyPlain(field.Value);
        SetStatus($"Поле «{name}» скопировано.");
    }

    /// <summary>Показ значения скрытого дополнительного поля — как у пароля.</summary>
    private void ShowField_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string name, Parent: DockPanel row } toggle) return;
        var box = row.Children.OfType<System.Windows.Controls.TextBox>().FirstOrDefault();
        if (box == null) return;
        bool show = toggle.IsChecked == true && Selected != null;
        if (show) box.Text = _vault.GetFieldValue(Selected!.Id, name).ReadString();
        else box.ClearValue(System.Windows.Controls.TextBox.TextProperty); // снова точки из стиля
        if (toggle.Content is SymbolIcon icon) icon.Symbol = show ? SymbolRegular.EyeOff20 : SymbolRegular.Eye20;
    }

    private void ShowPassword_Changed(object sender, RoutedEventArgs e)
    {
        bool show = ShowPasswordToggle.IsChecked == true && Selected != null;
        PasswordText.Text = show ? _vault.GetPassword(Selected!.Id).ReadString() : "••••••••••";
        ShowPasswordIcon.Symbol = show ? SymbolRegular.EyeOff20 : SymbolRegular.Eye20;
    }

    private void OpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if (Selected == null) return;
        if (Uri.TryCreate(Selected.Url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        else
            ShowError("Открываются только адреса http:// и https://.");
    }

    // ---------- Обновления ----------

    private UpdateInfo? _update;

    /// <summary>Вариант сборки (full / lite) — задаётся при сборке в release.yml, см. OnyxFlavor в Onyx.App.csproj.</summary>
    private static bool IsLiteBuild =>
        typeof(MainWindow).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(a => a.Key == "OnyxFlavor" && string.Equals(a.Value, "lite", StringComparison.OrdinalIgnoreCase));

    /// <summary>Спрашивает GitHub о новой версии и, если она есть, показывает плашку. Ошибки сети молча пропускаются.</summary>
    private async Task CheckForUpdatesAsync()
    {
        if (!_settings.CheckForUpdates) return;
        var current = typeof(MainWindow).Assembly.GetName().Version;
        if (current == null) return;
        var update = await UpdateChecker.CheckAsync(current, IsLiteBuild);
        if (update == null || !_settings.CheckForUpdates) return;
        _update = update;
        UpdateText.Text = $"Доступна новая версия Onyx {update.Version.ToString(3)} (у вас {current.ToString(3)})";
        UpdateDownloadLink.ToolTip = update.DownloadUrl;
        UpdatePanel.Visibility = Visibility.Visible;
    }

    /// <summary>Скрывает плашку, если проверку обновлений выключили в настройках.</summary>
    private void ApplyUpdateSetting()
    {
        if (_settings.CheckForUpdates) return;
        _update = null;
        UpdatePanel.Visibility = Visibility.Collapsed;
    }

    // Ссылки строит UpdateChecker по шаблону репозитория; открывает и скачивает их браузер.
    private void UpdateDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_update != null) OpenInBrowser(_update.DownloadUrl);
    }

    private void UpdateNotes_Click(object sender, RoutedEventArgs e)
    {
        if (_update != null) OpenInBrowser(_update.ReleaseUrl);
    }

    /// <summary>Крестик: плашка скрывается до следующего запуска (ничего не запоминаем).</summary>
    private void UpdateClose_Click(object sender, RoutedEventArgs e) => UpdatePanel.Visibility = Visibility.Collapsed;

    private void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError("Не удалось открыть браузер: " + ex.Message); }
    }

    private void LinkMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } b)
        {
            menu.PlacementTarget = b;
            menu.Placement = PlacementMode.Bottom;
            menu.DataContext = Selected;
            menu.IsOpen = true;
        }
    }

    private void CopyLink(LinkAction action, bool markdown)
    {
        if (Selected == null) return;
        var url = OnyxLink.Build(action, Selected.Id);
        var label = action switch
        {
            LinkAction.Rdp => "Подключиться",
            LinkAction.OneCEnterprise => "1С: Предприятие",
            LinkAction.OneCDesigner => "1С: Конфигуратор",
            _ => "Открыть в Onyx",
        };
        var text = markdown ? $"[{label}]({url})" : url;
        ClipboardService.CopyPlain(text);
        SetStatus("Ссылка скопирована: " + text);
    }

    private void CopyRdpLink_Click(object sender, RoutedEventArgs e) => CopyLink(LinkAction.Rdp, true);
    private void CopyOpenLink_Click(object sender, RoutedEventArgs e) => CopyLink(LinkAction.Open, true);
    private void CopyRawRdpLink_Click(object sender, RoutedEventArgs e) => CopyLink(LinkAction.Rdp, false);
    private void CopyRawOpenLink_Click(object sender, RoutedEventArgs e) => CopyLink(LinkAction.Open, false);

    /// <summary>Строка для заметки: готовая команда, по которой ИИ-агент получит данные записи.</summary>
    private void CopyAgentCommand_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { AiAccess: true } entry) return;
        var text = $"Данные для ИИ: `onyx info {entry.Id.ToLowerInvariant()}`";
        ClipboardService.CopyPlain(text);
        SetStatus("Скопировано: " + text);
    }
    private void CopyOneCEnterpriseLink_Click(object sender, RoutedEventArgs e) => CopyLink(LinkAction.OneCEnterprise, true);
    private void CopyOneCDesignerLink_Click(object sender, RoutedEventArgs e) => CopyLink(LinkAction.OneCDesigner, true);
    private void CopyRawOneCEnterpriseLink_Click(object sender, RoutedEventArgs e) => CopyLink(LinkAction.OneCEnterprise, false);
    private void CopyRawOneCDesignerLink_Click(object sender, RoutedEventArgs e) => CopyLink(LinkAction.OneCDesigner, false);

    private void NewEntry_Click(object sender, RoutedEventArgs e)
    {
        var g = GroupList.SelectedItem as GroupItem;
        var model = new EntryEditModel { GroupPath = g?.IsRealGroup == true ? g.Path! : "" };
        if (g?.Kind == GroupKind.Favorites) model.Tags.Add(EntryTags.Favorite);
        OpenEditor(model);
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Selected != null) OpenEditor(_vault.GetForEdit(Selected.Id));
    }

    /// <summary>Новая запись с данными выбранной: открывается редактор, без «Сохранить» копия не создаётся.</summary>
    private void CopyEntry_Click(object sender, RoutedEventArgs e)
    {
        if (Selected != null) OpenEditor(_vault.GetCopyForEdit(Selected.Id), "Копия записи", "Копия записи сохранена.");
    }

    private void OpenEditor(EntryEditModel model, string? title = null, string savedStatus = "Запись сохранена.")
    {
        var dlg = new EntryEditorWindow(model, _vault.GetGroupPaths(), _vault.GetAllTags(), m => _vault.SaveEntry(m)) { Owner = this };
        if (title != null) dlg.SetTitle(title);
        if (dlg.ShowDialog() == true && dlg.SavedId != null)
        {
            RefreshAll(dlg.SavedId);
            // Группу и поиск не сбрасываем, если сохранённая запись в них видна;
            // иначе (например, её перенесли в другую группу) показываем её во «Всех записях».
            if (Selected?.Id != dlg.SavedId) SelectEntry(dlg.SavedId);
            else EntryList.ScrollIntoView(Selected);
            SetStatus(savedStatus);
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry) return;
        var ok = await Dialogs.ConfirmAsync(this, "Удаление записи",
            $"Удалить запись «{entry.Title}»?\n\nОна будет перемещена в корзину KeePass.", "Удалить");
        if (!ok) return;
        var (saved, _) = await RunSavingAsync(() => { _vault.DeleteEntry(entry.Id); return true; });
        if (!saved) return;
        RefreshAll();
        SetStatus("Запись перемещена в корзину.");
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow(_settings, _vault, ApplyBackground) { Owner = this };
        var checkedUpdates = _settings.CheckForUpdates;
        if (dlg.ShowDialog() == true)
        {
            ApplySettings();
            TrySaveSettings();
            ApplyUpdateSetting();
            // Проверку только что включили — проверяем сразу, не дожидаясь следующего запуска.
            if (_settings.CheckForUpdates && !checkedUpdates) _ = CheckForUpdatesAsync();
        }
        ApplyBackground(_settings.Background); // при «Отмене» вернётся прежний фон
        // Название базы меняется сразу (даже если настройки закрыли «Отменой»).
        if (dlg.DatabaseRenamed && _vault.IsOpen)
        {
            DbNameText.Text = _vault.DatabaseName;
            SetStatus("Название базы изменено.");
        }
    }

    private void Lock_Click(object sender, RoutedEventArgs e) => Lock();

    // ================= Корзина =================

    private bool _binMode;

    private void SetBinMode(bool on)
    {
        if (_binMode == on) return;
        _binMode = on;
        var bin = on ? Visibility.Visible : Visibility.Collapsed;
        var normal = on ? Visibility.Collapsed : Visibility.Visible;
        BinList.Visibility = bin;
        EmptyBinButton.Visibility = bin;
        EntryList.Visibility = normal;
        FilterPanel.Visibility = normal;
        NewEntryButton.Visibility = normal;
        ListSubtitle.Text = on
            ? "Удалённые записи и группы. Их можно вернуть на прежнее место."
            : "Учётные записи, серверы и доступы";
        NoSelectionText.Text = on
            ? "Восстановите запись, чтобы снова с ней работать"
            : "Выберите запись";
        EmptyText.Text = on ? "Корзина пуста" : "Ничего не найдено";
        if (on)
        {
            EntryList.SelectedItem = null;
            ShowDetails(null);
        }
    }

    private void ShowBin()
    {
        var q = SearchBox.Text.Trim();
        var rows = _binItems
            .Where(i => q.Length == 0 || i.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                                      || i.FromPath.Contains(q, StringComparison.CurrentCultureIgnoreCase))
            .Select(i => new BinRow(i, BinSubtitle(i)))
            .ToList();
        BinList.ItemsSource = rows;
        ListTitle.Text = "Корзина";
        ListCountText.Text = q.Length > 0 ? $"Найдено: {rows.Count}" : $"Удалено ({rows.Count})";
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyBinButton.IsEnabled = _binItems.Count > 0;
    }

    private static string BinSubtitle(BinItem i)
    {
        var parts = new List<string>();
        if (i.IsGroup) parts.Add("группа, " + Plural(i.EntryCount, "запись", "записи", "записей"));
        if (i.FromPath.Length > 0) parts.Add($"из «{i.FromPath}»");
        parts.Add("удалено " + i.DeletedAt.ToString(i.DeletedAt.Year == DateTime.Now.Year ? "dd.MM HH:mm" : "dd.MM.yyyy"));
        return string.Join(" · ", parts);
    }

    private async void RestoreFromBin_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        var item = _binItems.FirstOrDefault(x => x.Id == id);
        var (ok, path) = await RunSavingAsync(() => _vault.RestoreFromRecycleBin(id));
        if (!ok) return;
        RefreshAll();
        SetStatus($"«{item?.Title}» восстановлено в " + (path.Length > 0 ? $"«{path}»." : "верхний уровень."));
    }

    private async void DeleteForever_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string id) return;
        var item = _binItems.FirstOrDefault(x => x.Id == id);
        if (item == null) return;
        var what = item.IsGroup
            ? $"группу «{item.Title}» ({Plural(item.EntryCount, "запись", "записи", "записей")} внутри)"
            : $"запись «{item.Title}»";
        if (!await Dialogs.ConfirmAsync(this, "Удалить навсегда",
                $"Удалить {what} навсегда?\n\nЭто нельзя отменить: данные будут стёрты из файла базы.", "Удалить навсегда"))
            return;
        var (ok, _) = await RunSavingAsync(() => { _vault.DeleteFromRecycleBin(id); return true; });
        if (!ok) return;
        RefreshAll();
        SetStatus("Удалено навсегда.");
    }

    private async void EmptyBin_Click(object sender, RoutedEventArgs e)
    {
        if (_binItems.Count == 0) return;
        if (!await Dialogs.ConfirmAsync(this, "Очистить корзину",
                $"Удалить навсегда всё из корзины ({Plural(_binItems.Count, "элемент", "элемента", "элементов")})?\n\n" +
                "Это нельзя отменить: данные будут стёрты из файла базы.", "Очистить"))
            return;
        var (ok, count) = await RunSavingAsync(() => _vault.EmptyRecycleBin());
        if (!ok) return;
        RefreshAll();
        SetStatus($"Корзина очищена: навсегда удалено {Plural(count, "запись", "записи", "записей")}.");
    }

    // ================= Фоновое сохранение =================

    /// <summary>
    /// Выполняет операцию с сохранением базы в фоне: формирование ключа (Argon2) при каждом
    /// сохранении занимает до секунды, и окно не должно на это время замирать.
    /// VaultService сам упорядочивает обращения из разных потоков.
    /// </summary>
    private async Task<(bool Ok, T Value)> RunSavingAsync<T>(Func<T> op)
    {
        StatusText.Text = "Сохраняю…";
        try
        {
            var value = await Task.Run(op);
            if (StatusText.Text == "Сохраняю…") StatusText.Text = "";
            return (_vault.IsOpen, value);
        }
        catch (VaultException ex) { StatusText.Text = ""; ShowError(ex.Message); }
        catch (Exception ex) { StatusText.Text = ""; ShowError("Не удалось сохранить: " + ex.Message); }
        return (false, default!);
    }

    // ================= Группы =================

    private GroupItem? SelectedGroup => GroupList.SelectedItem as GroupItem;

    private void NewGroup_Click(object sender, RoutedEventArgs e) => CreateGroup(parentId: null, parentName: null);

    private void NewSubgroup_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGroup is { IsRealGroup: true } g) CreateGroup(g.Id, g.Name);
    }

    private void CreateGroup(string? parentId, string? parentName)
    {
        string? newId = null;
        var dlg = new InputDialog(
            parentName == null ? "Новая группа" : "Новая подгруппа",
            "Название группы", "Создать", "",
            name => newId = _vault.CreateGroup(parentId, name),
            parentName == null ? null : $"Внутри группы «{parentName}»")
        { Owner = this };
        if (dlg.ShowDialog() == true && newId != null)
        {
            RefreshAll(selectGroupId: newId);
            SetStatus("Группа создана.");
        }
    }

    private void RenameGroup_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGroup is not { IsRealGroup: true } g) return;
        var dlg = new InputDialog("Переименовать группу", "Название группы", "Сохранить", g.Name,
            name => _vault.RenameGroup(g.Id!, name)) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            RefreshAll(Selected?.Id, g.Id);
            SetStatus("Группа переименована.");
        }
    }

    private async void DeleteGroup_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedGroup is not { IsRealGroup: true } g) return;
        var all = _vault.GetGroups();
        var info = all.FirstOrDefault(x => x.Id == g.Id);
        if (info == null) return;
        int subgroups = all.Count(x => x.Path.StartsWith(info.Path + "/", StringComparison.CurrentCultureIgnoreCase));

        var what = new List<string>();
        if (info.EntryCount > 0) what.Add(Plural(info.EntryCount, "запись", "записи", "записей"));
        if (subgroups > 0) what.Add(Plural(subgroups, "подгруппа", "подгруппы", "подгрупп"));
        var text = what.Count == 0
            ? $"Удалить пустую группу «{g.Name}»?"
            : $"Удалить группу «{g.Name}»?\n\nЕё содержимое ({string.Join(" и ", what)}) тоже уйдёт в корзину KeePass. " +
              "Восстановить его можно в KeePassXC.";

        if (!await Dialogs.ConfirmAsync(this, "Удаление группы", text, "Удалить")) return;
        var (ok, _) = await RunSavingAsync(() => _vault.DeleteGroup(g.Id!));
        if (!ok) return;
        RefreshAll();
        GroupList.SelectedIndex = 0;
        SetStatus("Группа перемещена в корзину.");
    }

    private static string Plural(int n, string one, string few, string many)
    {
        int m10 = n % 10, m100 = n % 100;
        var word = m10 == 1 && m100 != 11 ? one : m10 is >= 2 and <= 4 && (m100 < 12 || m100 > 14) ? few : many;
        return $"{n} {word}";
    }

    private void GroupList_KeyDown(object sender, KeyEventArgs e)
    {
        if (SelectedGroup is not { IsRealGroup: true }) return;
        if (e.Key == Key.F2) { RenameGroup_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Delete) { DeleteGroup_Click(sender, e); e.Handled = true; }
    }

    private void GroupList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Меню только у настоящих групп: у «Все записи», «Избранное», «Без группы» его нет.
        if (SelectedGroup is not { IsRealGroup: true } group) { e.Handled = true; return; }

        GroupMenuMove.Items.Clear();
        void Add(string header, string? parentId, Thickness indent, bool current)
        {
            var item = new MenuItem
            {
                Header = header,
                Padding = new Thickness(8 + indent.Left * 14 / 16, 4, 8, 4),
                IsEnabled = !current,
                Icon = new SymbolIcon { Symbol = current ? SymbolRegular.Checkmark20 : SymbolRegular.Folder20 },
            };
            item.Click += (_, _) => MoveGroup(group, parentId);
            GroupMenuMove.Items.Add(item);
        }
        // Саму группу и её подгруппы не предлагаем: внутрь себя перенести нельзя.
        foreach (var t in GroupList.Items.OfType<GroupItem>().Where(t => t.IsRealGroup && t.Id != group.Id && !group.Contains(t)))
            Add(t.Name, t.Id, t.Indent, t.Id == group.ParentId);
        if (GroupMenuMove.Items.Count > 0) GroupMenuMove.Items.Add(new Separator());
        Add("Верхний уровень", null, new Thickness(0), group.ParentId == null);
    }

    private async void MoveGroup(GroupItem group, string? parentId)
    {
        var (ok, _) = await RunSavingAsync(() => { _vault.MoveGroupToGroup(group.Id!, parentId); return true; });
        if (!ok) return;
        try
        {
            RefreshAll(Selected?.Id, group.Id);
            var target = parentId == null ? "на верхний уровень" : $"в «{_vault.GetGroups().First(g => g.Id == parentId).Path}»";
            SetStatus($"Группа «{group.Name}» перенесена {target}.");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    // ================= Перетаскивание группы =================

    private void GroupList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragGroup = e.OriginalSource is DependencyObject d && FindAncestor<ListBoxItem>(d)?.DataContext is GroupItem { IsRealGroup: true } g ? g : null;
        if (_dragGroup != null) _dragStart = e.GetPosition(GroupList);
    }

    private void GroupList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragGroup == null || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(GroupList);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var group = _dragGroup;
        _dragGroup = null;
        const string hint = "Перетащите группу на другую группу или на «Все записи» — на верхний уровень.";
        StatusText.Text = hint;
        DragDrop.DoDragDrop(GroupList, new DataObject(GroupDragFormat, group.Id!), DragDropEffects.Move);
        SetDropTarget(null);
        if (StatusText.Text == hint) StatusText.Text = "";
    }

    /// <summary>Куда можно бросить группу: в другую группу (не в себя и не в свою подгруппу) или на «Все записи» — наверх.</summary>
    private static bool CanDropGroup(GroupItem source, GroupItem target) => target.Kind switch
    {
        GroupKind.All => source.ParentId != null,
        GroupKind.Group => target.Id != source.Id && target.Id != source.ParentId && !source.Contains(target),
        _ => false,
    };

    /// <summary>Правый щелчок сначала выделяет пункт под курсором — меню относится к нему.</summary>
    private void List_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindAncestor<ListBoxItem>(d) is { } item)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    // ================= Перенос записи =================

    private void EntryList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (Selected is not { } entry) { e.Handled = true; return; }
        EntryMenuMove.Items.Clear();
        void Add(string header, string? groupId, int depth, bool current)
        {
            var item = new MenuItem
            {
                Header = header,
                Padding = new Thickness(8 + depth * 14, 4, 8, 4),
                IsEnabled = !current,
                Icon = new SymbolIcon { Symbol = current ? SymbolRegular.Checkmark20 : SymbolRegular.Folder20 },
            };
            item.Click += (_, _) => MoveEntry(entry, groupId);
            EntryMenuMove.Items.Add(item);
        }
        foreach (var g in _vault.GetGroups())
            Add(g.Name, g.Id, g.Depth, string.Equals(g.Path, entry.GroupPath, StringComparison.CurrentCultureIgnoreCase));
        if (EntryMenuMove.Items.Count > 0) EntryMenuMove.Items.Add(new Separator());
        Add("Без группы", null, 0, entry.GroupPath.Length == 0);
    }

    private async void MoveEntry(EntrySummary entry, string? groupId)
    {
        var (ok, _) = await RunSavingAsync(() => { _vault.MoveEntryToGroup(entry.Id, groupId); return true; });
        if (!ok) return;
        try
        {
            RefreshAll(entry.Id);
            if (Selected?.Id != entry.Id) SelectEntry(entry.Id); // запись ушла из текущего фильтра — показываем её
            var target = groupId == null ? "«Без группы»" : $"«{_vault.GetGroups().First(g => g.Id == groupId).Path}»";
            SetStatus($"Запись «{entry.Title}» перенесена в {target}.");
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void EntryList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragEntry = null;
        if (e.OriginalSource is not DependencyObject d) return;
        if (FindAncestor<ButtonBase>(d) != null) return; // щелчок по звезде — не перетаскивание
        if (FindAncestor<ListBoxItem>(d)?.DataContext is EntrySummary entry)
        {
            _dragEntry = entry;
            _dragStart = e.GetPosition(EntryList);
        }
    }

    private void EntryList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragEntry == null || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(EntryList);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var entry = _dragEntry;
        _dragEntry = null;
        const string hint = "Перетащите запись на группу слева.";
        StatusText.Text = hint;
        DragDrop.DoDragDrop(EntryList, new DataObject(DragFormat, entry.Id), DragDropEffects.Move);
        SetDropTarget(null);
        if (StatusText.Text == hint) StatusText.Text = "";
    }

    /// <summary>Пункт списка групп под курсором, если на него можно бросить то, что перетаскивают.</summary>
    private GroupItem? DropGroupAt(DragEventArgs e)
    {
        if (!(e.OriginalSource is DependencyObject d && FindAncestor<ListBoxItem>(d)?.DataContext is GroupItem target)) return null;
        if (e.Data.GetDataPresent(DragFormat)) return target.AcceptsEntries ? target : null;
        if (DraggedGroup(e) is { } source) return CanDropGroup(source, target) ? target : null;
        return null;
    }

    private GroupItem? DraggedGroup(DragEventArgs e) =>
        e.Data.GetData(GroupDragFormat) is string id ? GroupList.Items.OfType<GroupItem>().FirstOrDefault(g => g.Id == id) : null;

    private void GroupList_DragOver(object sender, DragEventArgs e)
    {
        var group = DropGroupAt(e);
        e.Effects = group != null ? DragDropEffects.Move : DragDropEffects.None;
        SetDropTarget(group != null && e.OriginalSource is DependencyObject d ? FindAncestor<ListBoxItem>(d) : null);
        e.Handled = true;
    }

    private void GroupList_DragLeave(object sender, DragEventArgs e) => SetDropTarget(null);

    private void GroupList_Drop(object sender, DragEventArgs e)
    {
        SetDropTarget(null);
        if (DropGroupAt(e) is not { } group) return;
        if (DraggedGroup(e) is { } source)
        {
            MoveGroup(source, group.Kind == GroupKind.All ? null : group.Id);
            e.Handled = true;
            return;
        }
        if (e.Data.GetData(DragFormat) is not string id) return;
        var entry = _allEntries.FirstOrDefault(x => x.Id == id);
        if (entry == null) return;
        MoveEntry(entry, group.Kind == GroupKind.NoGroup ? null : group.Id);
        e.Handled = true;
    }

    private void SetDropTarget(ListBoxItem? item)
    {
        if (_dropTarget == item) return;
        if (_dropTarget != null) _dropTarget.Tag = null;
        _dropTarget = item;
        if (item != null) item.Tag = "drop";
    }

    // ================= Поиск по центру окна =================

    private void SearchHost_SizeChanged(object sender, SizeChangedEventArgs e) => CenterSearchBox();

    /// <summary>Ставит поле поиска по центру окна внутри средней части строки заголовка.</summary>
    private void CenterSearchBox()
    {
        if (!SearchHost.IsLoaded || SearchHost.ActualWidth <= 0) return;
        var hostLeft = SearchHost.TranslatePoint(new Point(0, 0), this).X;
        var desired = (ActualWidth - SearchBox.Width) / 2 - hostLeft;
        var max = Math.Max(0, SearchHost.ActualWidth - SearchBox.Width);
        SearchBox.Margin = new Thickness(Math.Clamp(desired, 0, max), 0, 0, 0);
    }

    // ================= Ширина панелей =================

    private void DetailsSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _settings.DetailsPanelWidth = (int)Math.Round(DetailsColumn.ActualWidth);
        TrySaveSettings();
    }

    private void GroupsSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _settings.GroupsPanelWidth = (int)Math.Round(GroupsColumn.ActualWidth);
        TrySaveSettings();
    }

    private void GroupsSplitter_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        GroupsColumn.Width = new GridLength(AppSettings.DefaultGroupsPanelWidth);
        _settings.GroupsPanelWidth = AppSettings.DefaultGroupsPanelWidth;
        TrySaveSettings();
    }

    private void DetailsSplitter_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        DetailsColumn.Width = new GridLength(AppSettings.DefaultDetailsPanelWidth);
        _settings.DetailsPanelWidth = AppSettings.DefaultDetailsPanelWidth;
        TrySaveSettings();
    }

    // ================= Прочее =================

    private readonly DispatcherTimer _statusTimer = new();
    private string? _statusShown;

    /// <summary>
    /// Короткое сообщение в строке состояния; исчезает само через <paramref name="seconds"/> секунд,
    /// если за это время его не сменило другое.
    /// </summary>
    private void SetStatus(string text, int seconds = 6)
    {
        StatusText.Text = text;
        _statusShown = text;
        _statusTimer.Stop();
        _statusTimer.Interval = TimeSpan.FromSeconds(seconds);
        _statusTimer.Tick -= StatusTimer_Tick;
        _statusTimer.Tick += StatusTimer_Tick;
        _statusTimer.Start();
    }

    private void StatusTimer_Tick(object? sender, EventArgs e)
    {
        _statusTimer.Stop();
        if (StatusText.Text == _statusShown) StatusText.Text = "";
    }

    private void TrySaveSettings()
    {
        try { _settings.Save(); }
        catch (Exception ex) { SetStatus("Не удалось сохранить настройки: " + ex.Message, seconds: 12); }
    }

    private void ShowError(string text) => _ = Dialogs.ShowAsync(this, text);
}

/// <summary>Преобразование ввода из PasswordBox в байты UTF-8 с затиранием промежуточных буферов.</summary>
internal static class SecretInput
{
    public static byte[] ToUtf8(System.Security.SecureString secure)
    {
        IntPtr ptr = Marshal.SecureStringToGlobalAllocUnicode(secure);
        var chars = new char[secure.Length];
        try
        {
            Marshal.Copy(ptr, chars, 0, chars.Length);
            return Encoding.UTF8.GetBytes(chars);
        }
        finally
        {
            Array.Clear(chars);
            Marshal.ZeroFreeGlobalAllocUnicode(ptr);
        }
    }
}
