using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ZteToolbox.Services;
using ZteToolbox.ViewModels;
using ZteToolbox.Views;

namespace ZteToolbox;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ObservableCollection<NavigationItem> _menuItems = [];
    private readonly Dictionary<string, UserControl> _pageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _deviceTimer;
    private ICollectionView? _menuView;
    private string _currentKey = "overview";
    private bool _suppressNavigation;
    private bool _scrollQueued;
    private bool _logDrawerVisible;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel(App.Services);
        DataContext = _vm;

        BuildMenu();
        UpdateShellForWindowState();

        _vm.LanguageChanged += Vm_LanguageChanged;
        _vm.Logs.CollectionChanged += Logs_CollectionChanged;
        _vm.PropertyChanged += Vm_PropertyChanged;

        Loaded += MainWindow_Loaded;
        Closed += MainWindow_Closed;
        StateChanged += (_, _) => UpdateShellForWindowState();

        _deviceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _deviceTimer.Tick += async (_, _) =>
        {
            if (!_vm.IsBusy)
                await _vm.RefreshDeviceAsync();
        };
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        App.Services.Theme.ApplyWindowChrome(this);
        AnimateShellIn();
        SelectCurrentMenuItem();
        Navigate(_currentKey);
        ApplyLogDrawerState(animate: false);
        _deviceTimer.Start();
        ScrollLogToEnd();
        _ = _vm.CheckPendingRestoreAsync();
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _deviceTimer.Stop();
        _vm.LanguageChanged -= Vm_LanguageChanged;
        _vm.Logs.CollectionChanged -= Logs_CollectionChanged;
        _vm.PropertyChanged -= Vm_PropertyChanged;
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ShowLogPanel))
            ApplyLogDrawerState(animate: true);
    }

    private void AnimateShellIn()
    {
        WindowRoot.Opacity = 1;
        WindowRoot.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

        ShellBorder.RenderTransform = new TranslateTransform(0, 8);
        ((TranslateTransform)ShellBorder.RenderTransform).BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(300))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private void ApplyLogDrawerState(bool animate)
    {
        var show = _vm.ShowLogPanel;
        _logDrawerVisible = show;

        if (!animate)
        {
            LogDrawer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            LogDrawer.Height = show ? 162 : 0;
            LogDrawer.Opacity = show ? 1 : 0;
            LogDrawer.Margin = new Thickness(30, 0, 24, show ? 16 : 0);
            if (show)
            {
                LogDrawer.RenderTransform = new TranslateTransform(0, 0);
                ScrollLogToEnd();
            }
            return;
        }

        var duration = TimeSpan.FromMilliseconds(show ? 230 : 190);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var startHeight = LogDrawer.ActualHeight > 0 ? LogDrawer.ActualHeight : show ? 0 : 162;
        var endHeight = show ? 162 : 0;
        var startBottom = LogDrawer.Margin.Bottom;
        var endBottom = show ? 16 : 0;
        var fromOpacity = LogDrawer.Opacity;
        var toOpacity = show ? 1 : 0;

        if (show)
        {
            LogDrawer.Visibility = Visibility.Visible;
            LogDrawer.Height = 0;
            LogDrawer.Opacity = 0;
            LogDrawer.Margin = new Thickness(30, 0, 24, 0);
            LogDrawer.RenderTransform = new TranslateTransform(0, 9);
            startHeight = 0;
            startBottom = 0;
            fromOpacity = 0;
        }

        var heightAnimation = new DoubleAnimation(startHeight, endHeight, duration)
        {
            EasingFunction = ease
        };
        heightAnimation.Completed += (_, _) =>
        {
            if (_logDrawerVisible != show) return;
            LogDrawer.BeginAnimation(HeightProperty, null);
            LogDrawer.Height = endHeight;
            if (!show) LogDrawer.Visibility = Visibility.Collapsed;
        };
        LogDrawer.BeginAnimation(HeightProperty, heightAnimation);

        var opacityAnimation = new DoubleAnimation(fromOpacity, toOpacity, duration);
        opacityAnimation.Completed += (_, _) =>
        {
            if (_logDrawerVisible != show) return;
            LogDrawer.BeginAnimation(OpacityProperty, null);
            LogDrawer.Opacity = toOpacity;
        };
        LogDrawer.BeginAnimation(OpacityProperty, opacityAnimation);

        var marginAnimation = new ThicknessAnimation(
            new Thickness(30, 0, 24, startBottom),
            new Thickness(30, 0, 24, endBottom), duration)
        {
            EasingFunction = ease
        };
        LogDrawer.BeginAnimation(MarginProperty, marginAnimation);

        var transform = LogDrawer.RenderTransform as TranslateTransform ?? new TranslateTransform();
        LogDrawer.RenderTransform = transform;
        if (show) transform.Y = 9;
        transform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(show ? 9 : 0, show ? 0 : -7, duration)
            {
                EasingFunction = ease
            });

        if (show) ScrollLogToEnd();
    }

    private void Vm_LanguageChanged(object? sender, EventArgs e)
    {
        BuildMenu();
        SelectCurrentMenuItem();
        UpdateHeader(_currentKey);
        _vm.RefreshLocalizedProperties();
        ScrollLogToEnd();
    }

    private void BuildMenu()
    {
        var selectedKey = _currentKey;
        _menuItems.Clear();

        Add("overview", "Group.Device", "\uE80F", "#5E5CE6");
        Add("unlock", "Group.Device", "\uE785", "#30B0C7");
        Add("root", "Group.Device", "\uE90F", "#AF52DE");
        Add("variant", "Group.Device", "\uE790", "#FF375F");

        Add("flash", "Group.Flash", "\uE896", "#0A84FF");
        Add("recovery", "Group.Flash", "\uE777", "#34C759");
        Add("partition", "Group.Flash", "\uE8B7", "#FF9F0A");
        Add("manualflash", "Group.Flash", "\uE896", "#FF9F0A");
        Add("backup", "Group.Flash", "\uE74E", "#5856D6");
        Add("slot", "Group.Flash", "\uE8AB", "#30B0C7");

        Add("qcn", "Group.Connectivity", "\uE701", "#FF2D55");
        Add("tools", "Group.Connectivity", "\uE90F", "#8E8E93");

        Add("driver", "Group.System", "\uE7F1", "#0A84FF");
        Add("settings", "Group.System", "\uE713", "#8E8E93");
        Add("logs", "Group.System", "\uE9D9", "#FF9F0A");

        _menuView = CollectionViewSource.GetDefaultView(_menuItems);
        _menuView.GroupDescriptions.Clear();
        _menuView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(NavigationItem.Group)));
        _menuView.Filter = FilterMenuItem;
        MenuList.ItemsSource = _menuView;
        _menuView.Refresh();

        NoResultsText.Visibility = _menuView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        _currentKey = selectedKey;

        void Add(string key, string groupKey, string glyph, string color)
        {
            _menuItems.Add(new NavigationItem
            {
                Key = key,
                Title = L("nav." + key, key),
                Group = L(groupKey, groupKey),
                Glyph = glyph,
                IconBrush = BrushFromHex(color)
            });
        }
    }

    private bool FilterMenuItem(object item)
    {
        if (item is not NavigationItem nav) return false;
        var query = SearchBox?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(query)) return true;
        return nav.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
               || nav.Group.Contains(query, StringComparison.CurrentCultureIgnoreCase)
               || nav.Key.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void SelectCurrentMenuItem()
    {
        if (_menuView is null) return;
        var item = _menuItems.FirstOrDefault(i => i.Key.Equals(_currentKey, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;
        _suppressNavigation = true;
        MenuList.SelectedItem = item;
        MenuList.ScrollIntoView(item);
        _suppressNavigation = false;
    }

    private void MenuList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNavigation) return;
        if (MenuList.SelectedItem is NavigationItem item)
            Navigate(item.Key);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_menuView is null) return;
        _menuView.Refresh();
        NoResultsText.Visibility = _menuView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(SearchBox.Text))
            SelectCurrentMenuItem();
    }

    private void Navigate(string key)
    {
        var item = _menuItems.FirstOrDefault(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;

        if (!_pageCache.TryGetValue(key, out var page))
        {
            page = CreatePage(key);
            page.DataContext = _vm;
            _pageCache[key] = page;
        }

        var changed = !ReferenceEquals(PageHost.Content, page);
        PageHost.Content = page;
        _currentKey = key;
        UpdateHeader(key);

        if (!changed) return;
        page.Opacity = 1;
        if (page.RenderTransform is not TranslateTransform)
            page.RenderTransform = new TranslateTransform();
        var transform = (TranslateTransform)page.RenderTransform;
        transform.Y = 0;

        page.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        transform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(13, 0, TimeSpan.FromMilliseconds(230))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
    }

    private void UpdateHeader(string key)
    {
        var item = _menuItems.FirstOrDefault(i => i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        PageTitleText.Text = item?.Title ?? L("nav." + key, key);
        var subtitleKey = "page." + key + ".subtitle";
        var subtitle = _vm.Services.Localization[subtitleKey];
        PageSubtitleText.Text = subtitle.Equals(subtitleKey, StringComparison.Ordinal) ? "" : subtitle;
    }

    private static UserControl CreatePage(string key) => key switch
    {
        "overview" => new OverviewView(),
        "unlock" => new UnlockView(),
        "root" => new RootView(),
        "variant" => new VariantView(),
        "flash" => new FlashView(),
        "recovery" => new RecoveryView(),
        "partition" => new PartitionView(),
        "manualflash" => new ManualFlashView(),
        "backup" => new BackupView(),
        "slot" => new SlotView(),
        "qcn" => new QcnView(),
        "tools" => new ToolsView(),
        "driver" => new DriversView(),
        "settings" => new SettingsView(),
        "logs" => new LogsView(),
        _ => new OverviewView()
    };

    private void ToggleLog_Click(object sender, RoutedEventArgs e)
    {
        _vm.ShowLogPanel = !_vm.ShowLogPanel;
        if (_vm.ShowLogPanel) ScrollLogToEnd();
    }

    private void HideLog_Click(object sender, RoutedEventArgs e) => _vm.ShowLogPanel = false;

    private void CopyLog_Click(object sender, RoutedEventArgs e) => _vm.CopyLogToClipboard();

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => _vm.OpenLogFolder();

    private void ClearLog_Click(object sender, RoutedEventArgs e) => _vm.ClearLog();

    private void Logs_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_scrollQueued || !_vm.ShowLogPanel) return;
        _scrollQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _scrollQueued = false;
            ScrollLogToEnd();
        }));
    }

    private void ScrollLogToEnd()
    {
        if (DrawerLogList.Items.Count > 0)
            DrawerLogList.ScrollIntoView(DrawerLogList.Items[^1]);
    }

    private void WindowRoot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;

        var point = e.GetPosition(WindowRoot);
        var inTitleBar = point.Y <= 66 && (point.X <= 290 || point.Y <= 17);
        if (!inTitleBar) return;

        // Do not start a drag from the traffic light buttons.
        if (point.X <= 100 && point.Y <= 50) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (WindowState == WindowState.Normal)
        {
            try { DragMove(); } catch { }
        }
    }

    private static bool IsInteractiveSource(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase or TextBoxBase or ComboBox or ListBox or ListBoxItem
                or CheckBox or ScrollBar or Thumb or Slider or PasswordBox)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void CloseButton_Click(object sender, MouseButtonEventArgs e) => Close();

    private void MinimizeButton_Click(object sender, MouseButtonEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, MouseButtonEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void UpdateShellForWindowState()
    {
        if (ShellBorder is null) return;
        if (WindowState == WindowState.Maximized)
        {
            ShellBorder.Margin = new Thickness(0);
            ShellBorder.CornerRadius = new CornerRadius(0);
            ShellBorder.BorderThickness = new Thickness(0);
        }
        else
        {
            ShellBorder.Margin = new Thickness(16);
            ShellBorder.CornerRadius = new CornerRadius(18);
            ShellBorder.BorderThickness = new Thickness(1);
        }
    }

    private string L(string key, string fallback)
    {
        var value = _vm.Services.Localization[key];
        return value.Equals(key, StringComparison.Ordinal) ? fallback : value;
    }

    private static Brush BrushFromHex(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }
}
