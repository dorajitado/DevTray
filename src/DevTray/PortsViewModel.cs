using System.Collections.ObjectModel;
using DevTray.Core;

namespace DevTray;

public sealed class PortRow(PortEntry entry) : Observable
{
    public PortEntry Entry => entry;
    public int Port => entry.Port;
    public string Name => entry.Name;
    public string PidText => $"PID {entry.Pid}";
    public string FullDetail => entry.CommandLine ?? entry.Path
        ?? (entry.Pid > 4 ? "서비스이거나 다른 권한으로 실행 중이라 여기서 종료할 수 없습니다" : "Windows가 사용 중입니다");
    public string Detail => Asking ? Question : entry.Path is null ? FullDetail
        : entry.Label.Folder is { } folder ? $"{entry.Label.Title} · {folder}" : entry.Label.Title;
    public string Question { get; private set; } = "";
    public bool Asking { get; private set; }
    public bool IsProtected => entry.ProtectedReason is not null;
    public string ProtectedText => $"보호됨 · {entry.ProtectedReason}";
    public bool CanAsk => !IsProtected && !Asking;
    public string KillLabel => $"{Port} 포트 종료";

    public void Ask(int children)
    {
        Question = children > 0 ? $"자식 프로세스 {children}개도 함께 종료됩니다" : "이 프로세스를 종료할까요?";
        Asking = true;
        RaiseAll();
    }
    public void Cancel() { Asking = false; RaiseAll(); }
}

public sealed class PortsViewModel : Observable
{
    readonly AppSettings _settings;
    List<PortEntry> _all = [];
    string _query = "", _message = "";
    bool _devOnly = true, _busy;

    public PortsViewModel(AppSettings settings)
    {
        _settings = settings;
        Ask = new(p => { var r = (PortRow)p!; foreach (var o in Rows) if (o.Asking) o.Cancel(); r.Ask(CountChildren(r.Entry)); });
        Cancel = new(p => ((PortRow)p!).Cancel());
        Kill = new(async p => await KillAsync(((PortRow)p!).Entry));
        Refresh = new(async () => { Message = ""; await RefreshAsync(); });
    }

    public ObservableCollection<PortRow> Rows { get; } = [];
    public Command Ask { get; }
    public Command Cancel { get; }
    public Command Kill { get; }
    public Command Refresh { get; }
    public string Query { get => _query; set { if (Set(ref _query, value)) Apply(); } }
    public bool DevOnly { get => _devOnly; set { if (Set(ref _devOnly, value)) Apply(); } }
    public string Message { get => _message; set => Set(ref _message, value); }
    public bool IsEmpty => Rows.Count == 0;

    public async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        try { _all = await Task.Run(PortScanner.Scan); Apply(); }
        catch (Exception e) { Message = $"포트 목록을 읽지 못했습니다: {e.Message}"; }
        finally { _busy = false; }
    }

    public static List<PortEntry> DevPorts(AppSettings settings, IEnumerable<PortEntry> all)
    {
        if (!PortRanges.TryParse(settings.DevPorts, out var ranges)) PortRanges.TryParse(PortRanges.Default, out ranges);
        PortRanges.TryParse(settings.HiddenPorts, out var hidden); // 비어 있으면 아무것도 숨기지 않는다.
        return all.Where(p => ranges.Contains(p.Port) && !hidden.Contains(p.Port)).ToList();
    }

    public void Apply()
    {
        var q = Query.Trim();
        var want = (DevOnly ? DevPorts(_settings, _all) : _all).Where(p => q == "" || p.Port.ToString().Contains(q)
            || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        // 바뀐 줄만 갱신해 스크롤 위치와 종료 확인 상태를 유지한다.
        for (var i = Rows.Count - 1; i >= 0; i--) if (!want.Contains(Rows[i].Entry)) Rows.RemoveAt(i);
        for (var i = 0; i < want.Count; i++)
            if (i >= Rows.Count || Rows[i].Entry != want[i]) Rows.Insert(i, new(want[i]));
        Raise(nameof(IsEmpty));
    }

    static int CountChildren(PortEntry e)
    {
        try { return ProcessTools.Descendants(e.Pid, e.Created).Count; }
        catch (System.ComponentModel.Win32Exception) { return 0; }
    }

    public async Task<string> KillAsync(PortEntry e)
    {
        try
        {
            var n = await Task.Run(() => ProcessTools.KillTree(e.Pid, e.Name, e.Created));
            Message = $"{e.Port} 포트를 비웠습니다 ({e.Name}, 프로세스 {n}개 종료)";
        }
        catch (Exception ex) { Message = $"{e.Port} 포트: {ex.Message}"; }
        await RefreshAsync();
        return Message;
    }
}
