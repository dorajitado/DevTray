using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using DevTray.Core;

namespace DevTray;

public partial class App : Application
{
    const string ElevatedArg = "--write-machine-env";
    const int Conflict = 2;
    Mutex? _single;
    TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is [ElevatedArg, var request]) { Shutdown(RunElevated(request)); return; }

        string? testRoot = null;
#if DEBUG
        // UI 테스트용: 실제 환경 변수 대신 HKCU 아래의 지정한 키를 쓴다. Release 빌드에는 들어가지 않는다.
        testRoot = Environment.GetEnvironmentVariable("DEVTRAY_TEST_REGISTRY");
#endif
        // 테스트 실행은 사용 중인 앱과 따로 뜬다.
        var suffix = testRoot is null ? "" : ".Test";
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DevTray.Show" + suffix);
        _single = new Mutex(true, @"Local\DevTray.Single" + suffix, out var first);
        if (!first) { show.Set(); Shutdown(); return; }

        var settings = AppSettings.Load();
        var registry = new EnvRegistry(testRoot);
        var service = new EnvService(registry, new(Path.Combine(AppSettings.Folder, "backups")),
            registry.IsTest ? w => w.Apply(registry) : WriteElevated);
        var servers = new ServersViewModel(new(AppSettings.Folder));
        var ports = new PortsViewModel(settings);
        var gpu = new GpuViewModel(settings);
        var env = new EnvViewModel(service);
        var window = new MainWindow(settings, servers, ports, gpu, env, new(service, env));

        void Exit()
        {
            if (env.HasDrafts && MessageBox.Show("저장하지 않은 환경 변수 변경 사항이 있습니다. 버리고 끝낼까요?", "DevTray",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (servers.Manager.AnyRunning)
            {
                var answer = MessageBox.Show("실행 중인 서버가 있습니다. 함께 끌까요?\n\n예: 서버를 끄고 끝내기\n아니요: 서버는 켜 두고 DevTray만 끝내기",
                    "DevTray", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (answer == MessageBoxResult.Cancel) return;
                if (answer == MessageBoxResult.Yes)
                    foreach (var s in servers.Manager.Servers)
                        try { servers.Manager.Stop(s.Id); }
                        catch (Exception ex) { MessageBox.Show($"{s.Name} 서버를 끄지 못했습니다: {ex.Message}", "DevTray"); return; }
            }
            window.Exiting = true;
            Shutdown();
        }

        _tray = new(settings, servers, ports, gpu, window.Open, window.OpenGpu, window.OpenServers, Exit);
        gpu.Alert += _tray.Notify;
        gpu.HistoryChanged += () => _tray.Tooltip = gpu.Summary;
        _ = new GpuWidget(settings, gpu, window.OpenGpu);
        if (gpu.AlertOn || gpu.WidgetOn) _ = gpu.RefreshAsync();
        window.Icon = _tray.WindowIcon();
        window.HiddenToTray += () =>
        {
            if (settings.TrayHintShown) return;
            _tray.Notify("트레이에서 계속 실행 중입니다. 끝내려면 아이콘을 오른쪽 클릭하세요.");
            settings.TrayHintShown = true;
            try { settings.Save(); } catch (IOException) { }
        };
        SessionEnding += (_, _) => window.Exiting = true;
        ThreadPool.RegisterWaitForSingleObject(show, (_, _) => Dispatcher.BeginInvoke(window.Open), null, -1, false);
        if (!e.Args.Contains("--tray")) window.Open();
    }

    protected override void OnExit(ExitEventArgs e) { _tray?.Dispose(); base.OnExit(e); }

    static int RunElevated(string request)
    {
        try { MachineWrite.Decode(request).Apply(new EnvRegistry()); return 0; }
        catch (EnvConflictException) { return Conflict; }
        catch (Exception) { return 1; }
    }

    /// <summary>시스템 변수를 쓸 때만 이 실행 파일을 관리자 권한으로 한 번 실행한다.</summary>
    static void WriteElevated(MachineWrite write)
    {
        var request = write.Encode();
        if (request.Length > 30000) throw new InvalidOperationException("값이 너무 길어 저장할 수 없습니다.");
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{ElevatedArg} {request}") { UseShellExecute = true, Verb = "runas" })!;
            p.WaitForExit();
            if (p.ExitCode == Conflict) throw new EnvConflictException();
            if (p.ExitCode != 0) throw new InvalidOperationException("시스템 변수를 쓰지 못했습니다.");
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { throw new OperationCanceledException(); }
    }
}
