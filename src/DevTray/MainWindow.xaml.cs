using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using DevTray.Core;

namespace DevTray;

public partial class MainWindow : Window
{
    readonly AppSettings _settings;
    readonly ServersViewModel _servers;
    readonly PortsViewModel _ports;
    readonly GpuViewModel _gpu;
    readonly BackupsViewModel _backups;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly DispatcherTimer _serverTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly nint _handle;

    public bool Exiting { get; set; }
    public event Action? HiddenToTray;

    readonly StorageViewModel _storage = new();
    /// <summary>코드에서 체크 상태를 맞추는 동안에는 저장하지 않는다.</summary>
    bool _optionsReady;

    public MainWindow(AppSettings settings, ServersViewModel servers, PortsViewModel ports, GpuViewModel gpu, EnvViewModel env, BackupsViewModel backups)
    {
        InitializeComponent();
        (_settings, _servers, _ports, _gpu, _backups) = (settings, servers, ports, gpu, backups);
        GpuPage.DataContext = gpu;
        StoragePage.DataContext = _storage;
        gpu.HistoryChanged += DrawChart;
        ServersPage.DataContext = servers;
        PortsPage.DataContext = ports;
        EnvPage.DataContext = env;
        BackupsPage.DataContext = backups;
        Startup.IsChecked = AppSettings.RunAtStartup;
        Hotkey.IsChecked = settings.Hotkey;
        _optionsReady = true;
        DevPorts.Text = settings.DevPorts;
        HiddenPorts.Text = settings.HiddenPorts;
        _timer.Tick += async (_, _) => await _ports.RefreshAsync();
        _serverTimer.Tick += async (_, _) => await _servers.RefreshAsync();
        IsVisibleChanged += (_, _) => UpdateTimer();
        StateChanged += (_, _) => UpdateTimer();
        Nav.SelectedIndex = servers.IsEmpty ? 1 : 0;

        // 창을 띄우기 전에도 단축키를 받을 수 있도록 핸들을 미리 만든다.
        _handle = new WindowInteropHelper(this).EnsureHandle();
        _storage.Owner = _handle;
        HwndSource.FromHwnd(_handle)!.AddHook(OnMessage);
        if (settings.Hotkey && !SetHotkey(true)) SettingsMessage.Text = "Ctrl+Alt+P를 다른 프로그램이 쓰고 있어 등록하지 못했습니다";
    }

    public void OpenServers() { Nav.SelectedIndex = 0; Open(); }

    // PasswordBox는 바인딩을 지원하지 않아 여기서 읽고 바로 비운다.
    static string Take(object sender)
    {
        var box = (System.Windows.Controls.PasswordBox)((FrameworkElement)sender).Tag;
        var text = box.Password;
        box.Clear();
        return text;
    }

    static void OpenMenu(object sender, params (string Text, bool Enabled, Command Run, object? Parameter)[] items)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var i in items) menu.Items.Add(new MenuItem { Header = new TextBlock { Text = i.Text }, IsEnabled = i.Enabled, Command = i.Run, CommandParameter = i.Parameter });
        menu.IsOpen = true;
    }

    void OnServerMenu(object sender, RoutedEventArgs e)
    {
        var row = (ServerRow)((FrameworkElement)sender).DataContext;
        OpenMenu(sender, ("로그 보기", true, _servers.Select, row), ("편집", row.CanEdit, _servers.Edit, row));
    }

    void OnHostMenu(object sender, RoutedEventArgs e)
    {
        var group = ((FrameworkElement)sender).DataContext;
        OpenMenu(sender, ("이 연결에 서버 추가", true, _servers.AddTo, group), ("연결 편집", true, _servers.EditHost, group));
    }

    async void OnFindLogs(object sender, RoutedEventArgs e)
    {
        var button = (UIElement)sender;
        button.IsEnabled = false;
        var found = await _servers.FindLogsAsync();
        button.IsEnabled = true;
        if (found.Count > 0) OpenMenu(sender, found.Select(p => (p, true, new Command(() => _servers.AddLog(p)), (object?)null)).ToArray());
    }

    void OnServerClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => _servers.Select.Execute(((FrameworkElement)sender).DataContext);

    void OnAskShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) Dispatcher.BeginInvoke(((FrameworkElement)sender).BringIntoView, DispatcherPriority.Loaded);
    }

    async void OnLogin(object sender, RoutedEventArgs e) => await _servers.LoginAsync(((ServerGroup)((FrameworkElement)sender).DataContext).Host!, Take(sender));
    async void OnConfirmSudo(object sender, RoutedEventArgs e) => await _servers.ConfirmAsync((ServerRow)((FrameworkElement)sender).DataContext, Take(sender));
    async void OnSaveHost(object sender, RoutedEventArgs e) { await _servers.SubmitHostAsync(HostPassword.Password); if (!_servers.EditingHost) HostPassword.Clear(); }

    public void OpenGpu() { Nav.SelectedIndex = 2; Open(); }

    public void Open()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (PortsPage.IsVisible) Search.Focus();
    }

    void UpdateTimer()
    {
        var shown = IsVisible && WindowState != WindowState.Minimized;
        _timer.IsEnabled = shown && PortsPage.Visibility == Visibility.Visible;
        _serverTimer.IsEnabled = shown && ServersPage.Visibility == Visibility.Visible;
        _gpu.Visible = shown && GpuPage.Visibility == Visibility.Visible;
        if (_serverTimer.IsEnabled) _ = _servers.RefreshAsync();
        if (_timer.IsEnabled) _ = _ports.RefreshAsync();
    }

    void OnNav(object sender, SelectionChangedEventArgs e)
    {
        UIElement[] pages = [ServersPage, PortsPage, GpuPage, StoragePage, EnvPage, BackupsPage, SettingsPage];
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        if (BackupsPage.Visibility == Visibility.Visible) { _backups.Message = ""; _backups.Reload(); }
        if (StoragePage.Visibility == Visibility.Visible) _ = _storage.ShownAsync();
        UpdateTimer();
    }

    void OnChartSize(object sender, SizeChangedEventArgs e) => DrawChart();

    void DrawChart()
    {
        if (!GpuPage.IsVisible) return;
        var now = DateTime.Now;
        ChartLine.Points = new(_gpu.History.Select(h => new Point(
            Chart.ActualWidth * (1 - (now - h.Time) / GpuViewModel.HistorySpan), 2 + (Chart.Height - 4) * (1 - h.Percent / 100))));
    }

    void OnLogChanged(object sender, TextChangedEventArgs e) => ServerLog.ScrollToEnd();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Exiting) { e.Cancel = true; Hide(); HiddenToTray?.Invoke(); }
        base.OnClosing(e);
    }

    void Try(Action action, string done)
    {
        try { action(); SettingsMessage.Text = done; }
        catch (Exception e) { SettingsMessage.Text = $"설정을 저장하지 못했습니다: {e.Message}"; }
    }

    void OnStartup(object sender, RoutedEventArgs e)
    {
        if (!_optionsReady) return;
        Try(() => AppSettings.RunAtStartup = Startup.IsChecked == true, "저장했습니다");
        _optionsReady = false;
        Startup.IsChecked = AppSettings.RunAtStartup;
        _optionsReady = true;
    }

    void OnHotkey(object sender, RoutedEventArgs e)
    {
        if (!_optionsReady) return;
        var on = Hotkey.IsChecked == true;
        if (!SetHotkey(on) && on)
        {
            _optionsReady = false;
            Hotkey.IsChecked = false;
            _optionsReady = true;
            SettingsMessage.Text = "Ctrl+Alt+P를 다른 프로그램이 쓰고 있습니다";
            return;
        }
        _settings.Hotkey = on;
        Try(_settings.Save, "저장했습니다");
    }

    void OnDefaultPorts(object sender, RoutedEventArgs e) { DevPorts.Text = PortRanges.Default; OnApplyPorts(sender, e); }

    void OnApplyPorts(object sender, RoutedEventArgs e)
    {
        if (!PortRanges.TryParse(DevPorts.Text, out _)) { SettingsMessage.Text = "포트는 1~65535 사이의 번호나 범위로 입력해 주세요"; return; }
        _settings.DevPorts = DevPorts.Text;
        Try(_settings.Save, "저장했습니다");
        _ports.Apply();
    }

    void OnDefaultHidden(object sender, RoutedEventArgs e) { HiddenPorts.Text = AppSettings.DefaultHidden; OnApplyHidden(sender, e); }

    void OnApplyHidden(object sender, RoutedEventArgs e)
    {
        var text = HiddenPorts.Text.Trim();
        if (text != "" && !PortRanges.TryParse(text, out _)) { SettingsMessage.Text = "포트는 1~65535 사이의 번호나 범위로 입력해 주세요"; return; }
        _settings.HiddenPorts = text;
        Try(_settings.Save, "저장했습니다");
        _ports.Apply();
    }

    bool SetHotkey(bool on) => on ? RegisterHotKey(_handle, 1, 0x4003, 'P') : UnregisterHotKey(_handle, 1); // Ctrl+Alt, 반복 입력 무시

    nint OnMessage(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        if (msg == 0x0312) { Open(); handled = true; }
        return 0;
    }

    [DllImport("user32")] static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32")] static extern bool UnregisterHotKey(nint hwnd, int id);
}
