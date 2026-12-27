using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using DevTray.Core;
using Forms = System.Windows.Forms;

namespace DevTray;

public sealed class TrayIcon : IDisposable
{
    const int MaxPorts = 10;
    readonly Forms.NotifyIcon _icon;
    readonly Forms.ContextMenuStrip _menu = new();

    public TrayIcon(AppSettings settings, ServersViewModel servers, PortsViewModel ports, GpuViewModel gpu, Action open, Action openGpu, Action openServers, Action exit)
    {
        _menu.Opening += (_, e) => { e.Cancel = false; Fill(settings, servers, ports, gpu, open, openGpu, openServers, exit); };
        _icon = new() { Icon = Draw(), Text = "DevTray", ContextMenuStrip = _menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) open(); };
    }

    public string Tooltip { set { var text = value == "" ? "DevTray" : "DevTray · " + value; if (_icon.Text != text) _icon.Text = text; } }

    public void Notify(string text) => _icon.ShowBalloonTip(3000, "DevTray", text, Forms.ToolTipIcon.None);

    void Fill(AppSettings settings, ServersViewModel servers, PortsViewModel vm, GpuViewModel gpu, Action open, Action openGpu, Action openServers, Action exit)
    {
        while (_menu.Items.Count > 0) _menu.Items[0].Dispose();
        if (gpu.Summary != "")
        {
            _menu.Items.Add(gpu.Summary, null, (_, _) => openGpu());
            _menu.Items.Add(new Forms.ToolStripMenuItem("GPU 위젯", null, (_, _) => gpu.WidgetOn = !gpu.WidgetOn) { Checked = gpu.WidgetOn });
            _menu.Items.Add(new Forms.ToolStripSeparator());
        }
        var before = _menu.Items.Count;
        var configs = servers.Manager.Servers;
        List<ServerView>? views;
        var local = configs.Where(s => s.Host is null).ToList();
        try { views = servers.Manager.Inspect(local); }
        catch (System.ComponentModel.Win32Exception) { views = null; }
        for (var i = 0; i < configs.Count; i++)
        {
            var s = configs[i];
            var remote = s.Host is not null;
            var running = (remote ? servers.LastView(s) : views?[local.IndexOf(s)])?.Running == true;
            var place = remote ? servers.Manager.Hosts.FirstOrDefault(h => h.Id == s.Host)?.Name ?? "" : s.Project;
            var item = new Forms.ToolStripMenuItem($"{(place == "" ? "" : place + " › ")}{s.Name}") { Checked = running };
            if (remote)
            {
                // 확인이나 비밀번호가 필요할 수 있어 창에서 진행한다.
                var action = running ? ServerAction.Stop : ServerAction.Start;
                item.DropDownItems.Add(running ? "중지" : "시작", null, async (_, _) =>
                {
                    openServers();
                    servers.CloseForms();
                    if (servers.Row(s.Id) is { } row) await servers.ActAsync(row, action);
                });
            }
            else if (running) item.DropDownItems.Add("중지", null, async (_, _) => { await servers.StopAsync([s]); Notify(servers.Message); });
            else item.DropDownItems.Add("시작", null, async (_, _) => Notify(await servers.StartAsync([s])));
            _menu.Items.Add(item);
        }
        if (_menu.Items.Count > before) _menu.Items.Add(new Forms.ToolStripSeparator());
        List<PortEntry> list;
        try { list = PortsViewModel.DevPorts(settings, PortScanner.Scan()); }
        catch (System.ComponentModel.Win32Exception) { list = []; }
        foreach (var p in list.Take(MaxPorts))
        {
            var item = new Forms.ToolStripMenuItem($"{p.Port}  {p.Name}");
            _menu.Items.Add(item);
            if (p.ProtectedReason is not null)
            {
                item.DropDownItems.Add(new Forms.ToolStripMenuItem($"보호됨 · {p.ProtectedReason}") { Enabled = false });
                continue;
            }
            var children = ProcessTools.Descendants(p.Pid, p.Created).Count;
            item.DropDownItems.Add(children > 0 ? $"종료 (자식 {children}개 포함)" : "종료", null, async (_, _) => Notify(await vm.KillAsync(p)));
        }
        if (list.Count == 0) _menu.Items.Add(new Forms.ToolStripMenuItem("사용 중인 개발용 포트 없음") { Enabled = false });
        if (list.Count > MaxPorts) _menu.Items.Add($"외 {list.Count - MaxPorts}개 더 보기", null, (_, _) => open());
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("DevTray 열기", null, (_, _) => open());
        _menu.Items.Add("끝내기", null, (_, _) => exit());
    }

    static Icon Draw()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var back = new SolidBrush(Color.FromArgb(37, 99, 235));
            using var pen = new Pen(Color.White, 3) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var shape = new GraphicsPath();
            foreach (var (x, y, a) in new[] { (1, 1, 180), (20, 1, 270), (20, 20, 0), (1, 20, 90) }) shape.AddArc(x, y, 10, 10, a, 90);
            shape.CloseFigure();
            g.FillPath(back, shape);
            g.DrawLine(pen, 12, 7, 12, 12);
            g.DrawLine(pen, 20, 7, 20, 12);
            g.FillPie(Brushes.White, 8, 4, 16, 18, 0, 180);
            g.DrawLine(pen, 16, 21, 16, 26);
        }
        return Icon.FromHandle(bmp.GetHicon()); // 앱이 끝날 때까지 쓰므로 핸들을 따로 해제하지 않는다.
    }

    public BitmapSource WindowIcon() => Imaging.CreateBitmapSourceFromHIcon(_icon.Icon!.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

    public void Dispose() { _icon.Visible = false; _icon.Dispose(); _menu.Dispose(); }
}
