using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace DevTray;

/// <summary>항상 위에 떠 있는 작은 GPU 상태 창. 포커스를 가져가지 않고 Alt+Tab에도 나오지 않는다.</summary>
public partial class GpuWidget : Window
{
    const int ExStyle = -20, Transparent = 0x20, ToolWindow = 0x80, NoActivate = 0x08000000;
    readonly AppSettings _settings;
    readonly GpuViewModel _gpu;
    readonly Action _open;

    public GpuWidget(AppSettings settings, GpuViewModel gpu, Action open)
    {
        InitializeComponent();
        (_settings, _gpu, _open) = (settings, gpu, open);
        DataContext = gpu;
        gpu.WidgetChanged += Apply;
        Apply();
    }

    void Apply()
    {
        if (!_gpu.WidgetOn || !_gpu.Available) { Hide(); return; }
        if (!IsVisible) { Place(); Show(); }
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongW(handle, ExStyle) | ToolWindow | NoActivate;
        SetWindowLongW(handle, ExStyle, _gpu.WidgetClickThrough ? style | Transparent : style & ~Transparent);
    }

    /// <summary>저장한 위치에 놓되, 모니터 구성이 바뀌어 화면 밖이면 주 모니터 오른쪽 아래로 옮긴다.</summary>
    void Place()
    {
        const double width = 210, height = 80;
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (_settings.WidgetX is { } x && _settings.WidgetY is { } y && screen.Contains(new Rect(x, y, width, height))) (Left, Top) = (x, y);
        else (Left, Top) = (SystemParameters.WorkArea.Right - width - 16, SystemParameters.WorkArea.Bottom - height - 8);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount == 2) { _open(); return; }
        DragMove();
        (_settings.WidgetX, _settings.WidgetY) = (Left, Top);
        _gpu.SaveSettings();
    }

    void OnOpen(object sender, RoutedEventArgs e) => _open();
    void OnHide(object sender, RoutedEventArgs e) => _gpu.WidgetOn = false;

    protected override void OnClosing(CancelEventArgs e)
    {
        // 앱이 끝날 때가 아니라면 닫는 대신 숨겨서 다시 켤 수 있게 한다.
        if (!Dispatcher.HasShutdownStarted && _gpu.WidgetOn) { e.Cancel = true; _gpu.WidgetOn = false; }
        base.OnClosing(e);
    }

    [DllImport("user32")] static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32")] static extern int SetWindowLongW(nint hwnd, int index, int value);
}
