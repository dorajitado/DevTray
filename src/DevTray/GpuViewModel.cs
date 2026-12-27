using System.Collections.ObjectModel;
using System.Windows.Threading;
using DevTray.Core;

namespace DevTray;

public sealed class GpuRow(GpuProcess process) : Observable
{
    GpuProcess _process = process;
    int _children;

    public GpuProcess Process => _process;
    public double Percent { get; private set; }
    public string Name => _process.Name;
    public string Title => _process.Label.Title;
    public string FullDetail => _process.CommandLine ?? _process.Path ?? "서비스이거나 다른 권한으로 실행 중이라 여기서 종료할 수 없습니다";
    public string Detail => !Asking ? $"{Name} · PID {_process.Pid}" + (_process.Label.Folder is { } folder ? $" · {folder}" : "")
        : "저장하지 않은 작업은 사라집니다" + (_children > 0 ? $" · 자식 프로세스 {_children}개도 함께 종료" : "");
    public string Size => GpuViewModel.Format(_process.Bytes);
    public bool Asking { get; private set; }
    public bool NotAsking => !Asking;
    public bool IsProtected => _process.ProtectedReason is not null;
    public string? ProtectedReason => _process.ProtectedReason;
    public bool CanAsk => !IsProtected && !Asking;
    public string KillLabel => $"{Name} {_process.Pid} 종료";

    public bool Same(GpuProcess p) => p.Pid == _process.Pid && p.Created == _process.Created;
    public void Update(GpuProcess p, double percent) { _process = p; Percent = percent; RaiseAll(); }
    public void Ask(int children) { _children = children; Asking = true; RaiseAll(); }
    public void Cancel() { Asking = false; RaiseAll(); }
}

public sealed class GpuViewModel : Observable
{
    static readonly TimeSpan HistoryLength = TimeSpan.FromMinutes(10);
    readonly AppSettings _settings;
    readonly GpuSampler _sampler;
    readonly VramAlert _alert = new();
    readonly DispatcherTimer _timer = new();
    readonly List<(DateTime Time, double Percent)> _history = [];
    List<GpuInfo> _gpus = [];
    string _message = "";
    int _index;
    bool _busy, _visible, _showProtected;
    List<GpuProcess> _processes = [];

    public GpuViewModel(AppSettings settings)
    {
        _settings = settings;
        var useNvml = true;
#if DEBUG
        // Intel·AMD에서 쓰는 방식을 NVIDIA PC에서 시험할 때 쓴다.
        useNvml = Environment.GetEnvironmentVariable("DEVTRAY_NO_NVML") is null;
#endif
        _sampler = new(useNvml);
        Ask = new(p =>
        {
            var row = (GpuRow)p!;
            foreach (var r in Rows) if (r.Asking) r.Cancel();
            int children;
            try { children = ProcessTools.Descendants(row.Process.Pid, row.Process.Created).Count; }
            catch (System.ComponentModel.Win32Exception) { children = 0; }
            row.Ask(children);
        });
        Cancel = new(p => ((GpuRow)p!).Cancel());
        Kill = new(async p => await KillAsync((GpuRow)p!));
        ToggleProtected = new(() =>
        {
            _showProtected = !_showProtected;
            foreach (var r in Rows) if (r.Asking) r.Cancel();
            if (Gpu is { } g) Merge(g.TotalBytes);
            RaiseAll();
        });
        _timer.Tick += async (_, _) => await RefreshAsync();
        Schedule();
    }

    public event Action<string>? Alert;
    public event Action? HistoryChanged;
    public event Action? WidgetChanged;
    public ObservableCollection<GpuRow> Rows { get; } = [];
    public Command Ask { get; }
    public Command Cancel { get; }
    public Command Kill { get; }

    public bool Available => _sampler.Available;
    public bool Unavailable => !Available;
    public IReadOnlyList<(DateTime Time, double Percent)> History => _history;
    public static TimeSpan HistorySpan => HistoryLength;
    GpuInfo? Gpu => _index < _gpus.Count ? _gpus[_index] : null;
    public List<string> Names { get; private set; } = [];
    public bool HasMany => Names.Count > 1;
    public int Index { get => _index; set { if (value >= 0 && Set(ref _index, value)) { _history.Clear(); RaiseAll(); _ = RefreshAsync(); } } }
    public string Name => Gpu?.Name ?? "";
    public string Used => Gpu is { } g ? Format((long)g.UsedBytes) : "-";
    public string Total => Gpu is { } g ? $"/ {Format((long)g.TotalBytes)}" : "";
    public double UsedPercent => Gpu?.UsedPercent ?? 0;
    public string Load => Gpu?.LoadPercent is { } v ? $"{v}%" : "-";
    public string Temperature => Gpu?.Temperature is { } v ? $"{v}°C" : "-";
    public string Power => Gpu?.Watts is { } v ? $"{v:0} W" : "-";
    public string PowerLimit => Gpu?.WattLimit is { } v ? $"전력 (최대 {v:0} W)" : "전력";
    /// <summary>내장 GPU는 전용 VRAM 대신 공유 메모리를 쓴다.</summary>
    public string MemoryName => Gpu?.Shared == true ? "공유 메모리" : "VRAM";
    public string HistoryTitle => $"최근 10분 {MemoryName}";
    public string ProcessesTitle => Gpu?.Shared == true ? "GPU 메모리를 쓰는 프로세스" : "VRAM을 쓰는 프로세스";
    public string AlertTitle => $"{MemoryName} 알림";
    public bool HasTemperature => Gpu?.Temperature is not null;
    public bool HasPower => Gpu?.Watts is not null;
    public string Summary => Gpu is null ? "" : $"{MemoryName} {Used} {Total} · {Load}" + (HasTemperature ? $" · {Temperature}" : "");
    IEnumerable<GpuProcess> Protected => _processes.Where(p => p.ProtectedReason is not null);
    public bool HasProtected => Protected.Any();
    public string ProtectedSummary => $"종료할 수 없는 시스템 프로세스 {Protected.Count()}개 · {Format(Protected.Sum(p => p.Bytes))}";
    public string ProtectedToggle => _showProtected ? "접기" : "펼치기";
    public Command ToggleProtected { get; }
    public string Message { get => _message; set => Set(ref _message, value); }

    public bool AlertOn { get => _settings.VramAlert; set { _settings.VramAlert = value; SaveSettings(); Raise(); Schedule(); } }
    public int AlertPercent { get => Math.Clamp(_settings.VramAlertPercent, 50, 100); set { _settings.VramAlertPercent = value; SaveSettings(); Raise(); Raise(nameof(AlertText)); } }
    public string AlertText => $"{AlertPercent}%";
    public bool WidgetOn { get => _settings.Widget; set { if (_settings.Widget == value) return; _settings.Widget = value; SaveSettings(); Raise(); Schedule(); if (value) _ = RefreshAsync(); WidgetChanged?.Invoke(); } }
    public bool WidgetClickThrough { get => _settings.WidgetClickThrough; set { _settings.WidgetClickThrough = value; SaveSettings(); Raise(); WidgetChanged?.Invoke(); } }
    public int WidgetOpacityPercent { get => Math.Clamp(_settings.WidgetOpacityPercent, 10, 100); set { _settings.WidgetOpacityPercent = value; SaveSettings(); Raise(); Raise(nameof(WidgetOpacity)); Raise(nameof(WidgetOpacityText)); } }
    public double WidgetOpacity => WidgetOpacityPercent / 100.0;
    public string WidgetOpacityText => $"{WidgetOpacityPercent}%";
    public double UsedRatio => Math.Clamp(UsedPercent / 100, 0, 1);
    public bool IsHigh => UsedPercent >= AlertPercent;
    public bool Visible { get => _visible; set { if (_visible == value) return; _visible = value; Schedule(); if (value) _ = RefreshAsync(); } }

    public static string Format(long bytes) => bytes >= 1000L << 20 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes >> 20} MB";

    public void SaveSettings() { try { _settings.Save(); } catch (Exception e) { Message = $"설정을 저장하지 못했습니다: {e.Message}"; } }

    /// <summary>화면이나 위젯을 보고 있을 때만 자주 읽고, 알림까지 꺼 두면 전혀 읽지 않는다.</summary>
    void Schedule()
    {
        _timer.Interval = TimeSpan.FromSeconds(_visible || _settings.Widget ? 2 : 5);
        _timer.IsEnabled = Available && (_visible || _settings.Widget || _settings.VramAlert);
    }

    public async Task RefreshAsync()
    {
        if (_busy || !Available) return;
        _busy = true;
        try
        {
            var withProcesses = _visible;
            var index = _index;
            var (gpus, processes) = await Task.Run(() => _sampler.Read(withProcesses ? index : null));
            if (index != _index) return; // 읽는 동안 다른 GPU를 골랐다. 다음 주기에 다시 읽는다.
            _gpus = gpus;
            var names = gpus.Select((g, i) => gpus.Count > 1 ? $"{i}: {g.Name}" : g.Name).ToList();
            if (!names.SequenceEqual(Names)) Names = names;
            if (Gpu is { } gpu)
            {
                var now = DateTime.Now;
                _history.Add((now, gpu.UsedPercent));
                _history.RemoveAll(h => now - h.Time > HistoryLength);
                if (processes is not null) { _processes = processes; Merge(gpu.TotalBytes); }
                if (_settings.VramAlert && _alert.ShouldNotify(gpu.UsedPercent, AlertPercent, now))
                {
                    processes ??= (await Task.Run(() => _sampler.Read(index))).Processes;
                    var top = processes?.FirstOrDefault();
                    Alert?.Invoke($"{MemoryName} {gpu.UsedPercent:0}% 사용 중 ({Used} {Total})" + (top is null ? "" : $"\n가장 많이 사용: {top.Label.Title} {Format(top.Bytes)}"));
                }
            }
            RaiseAll();
            HistoryChanged?.Invoke();
        }
        catch (Exception e) { Message = e.Message; }
        finally { _busy = false; }
    }

    void Merge(ulong total)
    {
        // 종료할 수 있는 것을 먼저, 시스템 프로세스는 펼쳤을 때만 그 아래에 보여준다.
        var processes = _processes.Where(p => p.ProtectedReason is null).Concat(_showProtected ? Protected : []).ToList();
        double Percent(GpuProcess p) => total == 0 ? 0 : p.Bytes * 100.0 / total;
        // 종료 확인 중에는 버튼이 다른 줄로 밀리지 않도록 순서와 항목을 고정한다.
        if (Rows.Any(r => r.Asking))
        {
            foreach (var r in Rows) if (processes.FirstOrDefault(r.Same) is { } p) r.Update(p, Percent(p));
            return;
        }
        for (var i = Rows.Count - 1; i >= 0; i--) if (!processes.Any(Rows[i].Same)) Rows.RemoveAt(i);
        for (var i = 0; i < processes.Count; i++)
        {
            var at = -1;
            for (var j = i; j < Rows.Count; j++) if (Rows[j].Same(processes[i])) { at = j; break; }
            if (at < 0) Rows.Insert(i, new(processes[i])); else if (at != i) Rows.Move(at, i);
            Rows[i].Update(processes[i], Percent(processes[i]));
        }
    }

    async Task KillAsync(GpuRow row)
    {
        var p = row.Process;
        row.Cancel();
        try
        {
            await Task.Run(() => ProcessTools.KillTree(p.Pid, p.Name, p.Created));
            Message = $"{p.Label.Title} 종료 · {MemoryName} {Format(p.Bytes)}를 쓰고 있었습니다";
        }
        catch (Exception e) { Message = $"{p.Label.Title}: {e.Message}"; }
        await RefreshAsync();
    }
}
