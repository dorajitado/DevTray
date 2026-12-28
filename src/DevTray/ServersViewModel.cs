using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using DevTray.Core;
using Microsoft.Win32;

namespace DevTray;

public sealed class ServerRow(ServerConfig config) : Observable
{
    ServerView _view = new(new(ServerStatus.Stopped), [], null);
    bool _selected, _acting;
    ServerAction? _asking;

    public ServerConfig Config { get => config; set { config = value; RaiseAll(); } }
    public string Name => config.Name;
    public string Command => config.Kind switch
    {
        ServerKind.Actions => "동작별 명령 · " + config.Actions!.Start,
        ServerKind.Systemd => (config.Sudo ? "시스템 서비스 · " : "사용자 서비스 · ") + config.Command,
        _ => config.Command,
    };
    public bool Remote => config.Host is not null;
    public ServerAction? Asking => _asking;
    public bool IsAsking => _asking is not null;
    public bool AskPassword { get; private set; }
    public string AskTitle { get; private set; } = "";
    /// <summary>DevTray가 켜지 않은 원격 프로세스.</summary>
    public RemoteProcess? Found => _view.Found;
    public bool RemotePortTaken => Remote && config.Kind == ServerKind.Command && !Running && _view.Ports.Count > 0;
    public int TakenPort => _view.Ports.Count > 0 ? _view.Ports[0] : 0;
    public string AskCommand => _asking == ServerAction.Stop && _view.Found is { } p ? $"PID {p.Pid} · {p.Folder}\n{p.CommandLine}" : _asking is { } a ? RemoteServers.Preview(config, a) : "";
    public string AskConfirm => _asking switch { ServerAction.Start => "시작 확인", ServerAction.Stop => "중지 확인", _ => "재시작 확인" };
    /// <summary>sudo 비밀번호를 받은 뒤 이어서 실행할 단계.</summary>
    public int AskStep { get; private set; }
    public void Ask(ServerAction action, string title, bool password, int step = 0)
    {
        (_asking, AskTitle, AskPassword, AskStep) = (action, title, password, step);
        RaiseAll();
    }
    public void EndAsk() { _asking = null; RaiseAll(); }
    public bool Acting { get => _acting; set { _acting = value; RaiseAll(); } }
    public bool Ready => !_acting;
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
    string? _waiting;
    /// <summary>명령은 끝났고 포트가 열리거나 닫히기를 기다리는 중.</summary>
    public string? Waiting { get => _waiting; set { _waiting = value; RaiseAll(); } }
    /// <summary>새 동작을 시작하면 앞선 기다림을 멈춘다.</summary>
    public int Turn { get; set; }
    IEnumerable<int> Closed => config.AllPorts.Except(_view.Ports);
    /// <summary>등록한 포트 중 일부만 열려 있다.</summary>
    public bool Partial => _view.Running && _view.Ports.Any(p => config.AllPorts.Contains(p)) && Closed.Any();
    public bool Running => _view.Running || _waiting == ServersViewModel.Starting;
    public bool External => config is { Kind: ServerKind.Command, Host: null } && _view is { Owned: false, Running: true };
    public bool PortTaken => _view.External is { IsServer: false };
    public bool CanEdit => !_acting && (Remote || config.Kind != ServerKind.Command || !_view.Owned);
    public bool CanRestart => Running && !_acting;
    public bool NotRunning => !Running;
    public bool Failed => !Running && !PortTaken && _view.State is { Status: ServerStatus.Exited, ExitCode: not 0 };
    public string Status => _acting ? "처리하는 중" : _waiting ?? (Partial ? $"일부만 실행 중 · {string.Join(", ", Closed)} 안 열림" : null) ?? _view.Note ?? (External ? "실행 중 (밖에서 켬)" : PortTaken ? "포트 사용 중" : _view.State.Status switch
    {
        ServerStatus.Running => "실행 중",
        ServerStatus.Exited => Failed ? $"오류로 종료 ({_view.State.ExitCode})" : "종료됨",
        _ => "중지됨",
    });
    public string PortText => _view.Ports.Count > 0 ? Ports(_view.Ports) : Ports(config.AllPorts);
    static string Ports(IReadOnlyList<int> ports) => string.Join(" ", ports.Take(2).Select(p => $":{p}")) + (ports.Count > 2 ? $" +{ports.Count - 2}" : "");
    public string StatusDetail => _view.Found is { } f ? $"PID {f.Pid} · {f.Folder}\n{f.CommandLine}" : _view.External is { } e ? $"{e.Listener.Name} (PID {e.Listener.Pid})\n{e.Listener.CommandLine}" : Status;
    public string? LogNote => External ? "DevTray 밖에서 켠 서버라 로그를 볼 수 없습니다. 재시작하면 DevTray가 직접 켜고 로그도 보여줍니다."
        : PortTaken ? $"{_view.External!.Listener.Port} 포트를 다른 프로그램이 쓰고 있습니다: {_view.External!.Listener.Name} (PID {_view.External.Listener.Pid})" : null;
    public string StartLabel => $"{Name} 시작";
    public string StopLabel => $"{Name} 중지";
    public string RestartLabel => $"{Name} 재시작";
    public string MoreLabel => $"{Name} 더 보기";
    public string LogLabel => $"{Name} 로그 보기";
    public string EditLabel => $"{Name} 편집";

    public void Update(ServerView view)
    {
        _view = view;
        RaiseAll();
    }
}

public sealed class ServerGroup(string name, List<ServerRow> rows, HostViewModel? host = null) : Observable
{
    public string Name => name;
    public HostViewModel? Host => host;
    public bool IsRemote => host is not null;
    public bool CanToggle => host is null && rows.Count > 1;
    public bool NoServers => rows.Count == 0;
    public List<ServerRow> Rows => rows;
    public bool AllRunning => rows.All(r => r.Running);
    public string ToggleText => AllRunning ? "모두 중지" : "모두 시작";
    public string ToggleLabel => $"{name} {ToggleText}";
    public void Update() => RaiseAll();
}

public sealed class ServerForm : Observable
{
    public string? Id { get; init; }
    public bool Existing => Id is not null;
    public string Title => Existing ? "서버 편집" : "서버 추가";
    public string Project { get; set; } = "";
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Port { get; set; } = "";
    public string Error { get; private set; } = "";
    public void Fail(string error) { Error = error; Raise(nameof(Error)); }

    public sealed record Place(string? Host, string Name);
    public List<Place> Places { get; init; } = [];
    Place? _place;
    public Place? Location { get => _place; set { if (value is null) return; _place = value; if (!Remote && IsSystemd) Kind = ServerKind.Command; RaiseAll(); } }
    public bool Remote => _place?.Host is not null;
    public bool Local => !Remote;
    public ServerKind Kind { get; set; }
    void SetKind(ServerKind kind, bool on) { if (!on || Kind == kind) return; Kind = kind; RaiseAll(); }
    public bool IsCommand { get => Kind == ServerKind.Command; set => SetKind(ServerKind.Command, value); }
    public bool IsActions { get => Kind == ServerKind.Actions; set => SetKind(ServerKind.Actions, value); }
    public bool IsSystemd { get => Kind == ServerKind.Systemd; set => SetKind(ServerKind.Systemd, value); }
    public bool HasFolder => !IsSystemd;
    public bool HasPlaces => Places.Count > 1;
    bool _details;
    public bool ShowDetails { get => _details; set { _details = value; RaiseAll(); } }
    public bool EditCommands => IsActions && _details;
    public string DetailsText => Remote ? "명령별로 고치기, 실행 계정, sudo" : "명령별로 고치기";
    public bool CanSudo => Remote && IsActions && RunAs.Trim() == "";
    string _runAs = "";
    public string RunAs { get => _runAs; set { _runAs = value; Raise(nameof(CanSudo)); } }
    public bool EditRunAs => EditCommands && Remote;
    public string FolderHint => Remote ? "예: /home/deploy/myapp 또는 ~/myapp. 비우면 홈 폴더입니다" : "";
    public string LogHint => "비우면 자동으로 찾습니다. 여러 개면 한 줄에 하나씩, 날짜가 바뀌는 이름은 *로 적으세요.\n예: 접속 로그 = " + (Remote ? "/logs/app/access_*.log" : @"logs\access-*.log");
    string _script = "";
    /// <summary>스크립트 이름을 바꾸면 네 가지 명령을 채운다. 채운 뒤 따로 고칠 수 있다.</summary>
    public string Script
    {
        get => _script;
        set
        {
            var old = _script;
            _script = value.Trim();
            string Fill(string now, string verb) => now == "" || now == $"{old} {verb}" ? _script == "" ? "" : $"{_script} {verb}" : now;
            (StartCommand, StopCommand, RestartCommand, StatusCommand) = (Fill(StartCommand, "start"), Fill(StopCommand, "stop"), Fill(RestartCommand, "restart"), Fill(StatusCommand, "status"));
            foreach (var n in new[] { nameof(StartCommand), nameof(StopCommand), nameof(RestartCommand), nameof(StatusCommand) }) Raise(n);
        }
    }
    public string StartCommand { get; set; } = "";
    public string StopCommand { get; set; } = "";
    public string RestartCommand { get; set; } = "";
    public string StatusCommand { get; set; } = "";
    public string LogSource { get; set; } = "";
    public bool SudoStart { get; set; }
    public bool SudoStop { get; set; }
    public bool SudoRestart { get; set; }
    public bool SudoStatus { get; set; }
    public string Service { get; set; } = "";
    public bool SystemService { get; set; } = true;

    public static ServerForm From(ServerConfig? c, List<Place> places, string? host = null)
    {
        var a = c?.Actions;
        var f = new ServerForm
        {
            Id = c?.Id, Places = places, Project = c?.Project ?? "", Name = c?.Name ?? "", Folder = c?.Folder ?? "", Port = c is null ? "" : string.Join(", ", c.AllPorts), _runAs = c?.RunAs ?? "",
            Kind = c?.Kind ?? ServerKind.Command, Command = c?.Kind == ServerKind.Command ? c.Command : "", Service = c?.Kind == ServerKind.Systemd ? c.Command : "",
            SystemService = c is null || c.Sudo, StartCommand = a?.Start ?? "", StopCommand = a?.Stop ?? "", RestartCommand = a?.Restart ?? "",
            StatusCommand = a?.Status ?? "", LogSource = c is null ? "" : c.Logs != "" ? c.Logs : a?.Log ?? "", SudoStart = a?.SudoStart == true, SudoStop = a?.SudoStop == true,
            SudoRestart = a?.SudoRestart == true, SudoStatus = a?.SudoStatus == true,
        };
        f._details = a is not null;
        f._place = places.FirstOrDefault(p => p.Host == (c is null ? host : c.Host)) ?? places[0];
        return f;
    }

    public ServerConfig Build(string id, IReadOnlyList<int> ports) => new(id, Remote ? "" : Project.Trim(), Name.Trim(),
        IsCommand ? Command.Trim() : IsSystemd ? Service.Trim() : "", IsSystemd ? "" : Folder.Trim().Trim('"'), ports.Count > 0 ? ports[0] : null, _place?.Host, Kind,
        IsActions ? new(StartCommand.Trim(), StopCommand.Trim(), RestartCommand.Trim(), StatusCommand.Trim(), "",
            CanSudo && SudoStart, CanSudo && SudoStop, CanSudo && SudoRestart, CanSudo && SudoStatus) : null, IsSystemd && SystemService,
        string.Join(",", ports.Skip(1)), string.Join('\n', LogSource.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)), Remote && IsActions ? RunAs.Trim() : "");

    /// <summary>폴더 이름과 package.json을 보고 비어 있는 칸만 채운다.</summary>
    public void UseFolder(string folder)
    {
        Folder = folder;
        if (Project == "") Project = Path.GetFileName(folder.TrimEnd('\\'));
        if (Name == "") Name = Path.GetFileName(folder.TrimEnd('\\'));
        if (Command == "") Command = SuggestCommand(folder);
        RaiseAll();
    }

    static string SuggestCommand(string folder)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "package.json")));
            var tool = File.Exists(Path.Combine(folder, "pnpm-lock.yaml")) ? "pnpm" : File.Exists(Path.Combine(folder, "yarn.lock")) ? "yarn" : "npm";
            if (json.RootElement.TryGetProperty("scripts", out var scripts))
                foreach (var name in new[] { "dev", "start" })
                    if (scripts.TryGetProperty(name, out _)) return $"{tool} run {name}";
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { }
        return "";
    }
}

public sealed class ServersViewModel : Observable
{
    public const string Starting = "시작하는 중", Stopping = "중지하는 중";
    readonly ServerManager _manager;
    ServerRow? _selected;
    ServerForm? _form;
    HostForm? _hostForm;
    readonly Dictionary<string, HostViewModel> _hosts = [];
    readonly Dictionary<string, string> _outputs = [];
    readonly System.Windows.Threading.DispatcherTimer _idle = new() { Interval = TimeSpan.FromSeconds(30) };
    (ServerConfig Server, PortEntry Entry)? _conflict;
    string _message = "", _log = "";
    bool _refreshing, _busy;

    public ServersViewModel(ServerManager manager)
    {
        _manager = manager;
        Select = new(p => SelectRow((ServerRow)p!));
        Start = new(async p => await ActAsync((ServerRow)p!, ServerAction.Start));
        Stop = new(async p => await ActAsync((ServerRow)p!, ServerAction.Stop));
        Restart = new(async p => await ActAsync((ServerRow)p!, ServerAction.Restart));
        CancelAsk = new(p => ((ServerRow)p!).EndAsk());
        Close = new(CloseForms);
        CloseLog = new(() => SelectRow(null));
        AddHost = new(() => HostForm = new());
        AddTo = new(p => { Form = ServerForm.From(null, Places(), ((ServerGroup)p!).Host!.Config.Id); });
        EditHost = new(p =>
        {
            var h = ((ServerGroup)p!).Host!.Config;
            HostForm = new() { Id = h.Id, Name = h.Name, Address = h.Address, Port = h.Port.ToString(), User = h.User, SavePassword = h.SavePassword, SudoUsesLogin = h.SudoUsesLogin, HostKey = h.HostKey };
        });
        ForgetKey = new(() => HostForm?.ForgetKey());
        Trust = new(async p => { await ((ServerGroup)p!).Host!.TrustAsync(); await RefreshAsync(); });
        Retry = new(async p => { await ((ServerGroup)p!).Host!.ConnectAsync(); await RefreshAsync(); });
        DeleteHost = new(RemoveHost);
        Toggle = new(async p =>
        {
            var g = (ServerGroup)p!;
            if (g.AllRunning) await StopAsync(g.Rows.Select(r => r.Config).ToList());
            else await StartAsync(g.Rows.Where(r => !r.Running).Select(r => r.Config).ToList());
        });
        FreePort = new(async () => await FreePortAsync());
        Add = new(() => Form = ServerForm.From(null, Places()));
        Edit = new(p => Form = ServerForm.From(((ServerRow)p!).Config, Places()));
        Browse = new(() => { var d = new OpenFolderDialog(); if (d.ShowDialog() == true) Form?.UseFolder(d.FolderName); });
        SaveForm = new(SubmitForm);
        Delete = new(DeleteServer);
        Rebuild();
        // 창을 닫아 두어도 트레이 메뉴의 상태가 너무 오래되지 않게 한다.
        _idle.Tick += async (_, _) => { if (_hosts.Count > 0) await RefreshAsync(); };
        _idle.Start();
    }

    public ObservableCollection<ServerGroup> Groups { get; } = [];
    public Command Select { get; }
    public Command Start { get; }
    public Command Stop { get; }
    public Command Restart { get; }
    public Command Toggle { get; }
    public Command FreePort { get; }
    public Command Add { get; }
    public Command Edit { get; }
    public Command Browse { get; }
    public Command Close { get; }
    public Command CloseLog { get; }
    public Command SaveForm { get; }
    public Command Delete { get; }
    public Command CancelAsk { get; }
    public Command AddHost { get; }
    public Command AddTo { get; }
    public Command EditHost { get; }
    public Command ForgetKey { get; }
    public Command Trust { get; }
    public Command Retry { get; }
    public Command DeleteHost { get; }
    public HostForm? HostForm { get => _hostForm; private set { if (value is not null) Form = null; if (Set(ref _hostForm, value)) FormsChanged(); } }
    /// <summary>입력 화면은 한 번에 하나만 열린다. 열려 있는 동안 목록 대신 보인다.</summary>
    void FormsChanged() { foreach (var n in new[] { nameof(Editing), nameof(EditingHost), nameof(NotEditing), nameof(AnyForm), nameof(PageTitle) }) Raise(n); }
    public void CloseForms() { Form = null; HostForm = null; }
    public bool AnyForm => !NotEditing;
    public string PageTitle => Form?.Title ?? HostForm?.Title ?? "서버";
    public bool EditingHost => HostForm is not null;
    List<ServerForm.Place> Places() => [new(null, "내 PC"), .. _manager.Hosts.Select(h => new ServerForm.Place(h.Id, $"{h.Name} ({h.User}@{h.Address})"))];

    /// <summary>트레이 메뉴용. 원격 서버는 마지막으로 읽은 상태를 쓴다.</summary>
    public ServerView? LastView(ServerConfig s) => s.Host is { } h && _hosts.TryGetValue(h, out var host) ? host.Views.GetValueOrDefault(s.Id) : null;
    public ServerRow? Row(string id) => Rows.FirstOrDefault(r => r.Config.Id == id);

    public ServerManager Manager => _manager;
    public string Message { get => _message; set => Set(ref _message, value); }
    public string Log { get => _log; private set => Set(ref _log, value); }
    LogSource _source = LogSource.Auto;
    /// <summary>골라 볼 수 있는 로그. 등록한 것 다음에 자동으로 찾은 것이 온다.</summary>
    public List<LogSource> LogChoices { get; private set; } = [LogSource.Auto];
    public bool HasLogChoices => LogChoices.Count > 1;
    public LogSource? LogChoice
    {
        get => _source;
        set { if (value is null || value == _source) return; _source = value; Raise(nameof(LogChoice)); ShowLog(); }
    }

    /// <summary>로그 파일 후보를 찾는다. 고르면 AddLog로 등록한다.</summary>
    public async Task<List<string>> FindLogsAsync()
    {
        if (_selected is not { } row) return [];
        try
        {
            Message = "로그 파일을 찾는 중";
            var c = row.Config;
            var shell = c.Host is null ? null : _hosts[c.Host].Shell ?? throw new InvalidOperationException("원격 서버에 연결되어 있지 않습니다");
            var found = await Task.Run(() => shell is null ? ServerManager.FindLogs(c) : RemoteServers.FindLogs(shell, c));
            Message = found.Count > 0 ? "" : "로그 파일을 찾지 못했습니다. 편집에서 로그 위치를 직접 입력해 주세요";
            return found;
        }
        catch (Exception e) { Message = $"로그 파일을 찾지 못했습니다: {e.Message}"; return []; }
    }

    public void AddLog(string path)
    {
        if (_selected is not { } row) return;
        path = LogSource.FollowDates(path);
        var c = _manager.Servers.First(s => s.Id == row.Config.Id);
        var old = c.Logs != "" ? c.Logs : c.Actions?.Log ?? "";
        if (!c.LogSources.Any(l => l.Path == path))
            try { _manager.Save(c with { Logs = old == "" ? path : $"{old}\n{path}", Actions = c.Actions is { } a ? a with { Log = "" } : null }); }
            catch (Exception e) { Message = e.Message; return; }
        Rebuild(c.Id);
        LogChoice = LogChoices.First(l => l.Path == path);
        Message = "이 서버의 로그 위치로 저장했습니다. 편집에서 바꿀 수 있습니다";
    }

    public string LogTitle => _selected is null ? "" : $"{_selected.Name} 로그";
    public bool HasSelection => _selected is not null;
    public bool IsEmpty => _manager.Servers.Count == 0 && _hosts.Count == 0;
    public bool CanFreePort => _conflict is { Entry.ProtectedReason: null };
    public ServerForm? Form { get => _form; private set { if (value is not null) HostForm = null; if (Set(ref _form, value)) FormsChanged(); } }
    public bool Editing => Form is not null;
    public bool NotEditing => !Editing && !EditingHost;
    IEnumerable<ServerRow> Rows => Groups.SelectMany(g => g.Rows);

    void Rebuild(string? select = null)
    {
        select ??= _selected?.Config.Id;
        foreach (var gone in _hosts.Keys.Except(_manager.Hosts.Select(h => h.Id)).ToList()) { _hosts[gone].Disconnect(); _hosts.Remove(gone); }
        foreach (var h in _manager.Hosts) if (!_hosts.ContainsKey(h.Id)) _hosts[h.Id] = new(h, _manager.SaveHost);
        // 시작을 기다리는 중에 설정을 바꿔도 상태가 이어지게 행을 다시 쓴다.
        var rows = Rows.ToDictionary(r => r.Config.Id);
        ServerRow Reuse(ServerConfig s) { if (!rows.TryGetValue(s.Id, out var r)) return new(s); r.Config = s; return r; }
        Groups.Clear();
        foreach (var g in _manager.Servers.Where(s => s.Host is null).GroupBy(s => s.Project == "" ? "기타" : s.Project))
            Groups.Add(new(g.Key, g.Select(Reuse).ToList()));
        foreach (var h in _hosts.Values)
            Groups.Add(new(h.Config.Name, _manager.Servers.Where(s => s.Host == h.Config.Id).Select(Reuse).ToList(), h));
        Raise(nameof(IsEmpty));
        SelectRow(Rows.FirstOrDefault(r => r.Config.Id == select));
        _ = RefreshAsync();
    }

    void SelectRow(ServerRow? row)
    {
        if (_selected is not null) _selected.Selected = false;
        _selected = row;
        if (row is not null) row.Selected = true;
        LogChoices = row is null ? [LogSource.Auto] : [.. row.Config.LogSources, LogSource.Auto];
        _source = LogChoices.Contains(_source) && _source.Path != "" ? _source : LogChoices[0];
        foreach (var n in new[] { nameof(LogTitle), nameof(HasSelection), nameof(LogChoices), nameof(HasLogChoices), nameof(LogChoice) }) Raise(n);
        ShowLog();
    }

    void ShowLog()
    {
        if (_selected is not { } row) { Log = ""; return; }
        Log = row.Remote ? _source.Path == "" ? _outputs.GetValueOrDefault(row.Config.Id, Loading) : Loading : LocalNote(row) ?? _manager.ReadLog(row.Config, _source);
        if (row.Remote) _ = PollAsync(row.Config.Host!, true);
    }

    const string Loading = "로그를 불러오는 중…";
    string? LocalNote(ServerRow row) => _source.Path == "" ? row.LogNote : null;

    public async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            foreach (var id in _hosts.Keys.ToList()) _ = PollAsync(id, false);
            var rows = Rows.Where(r => !r.Remote).ToList();
            var selected = _selected is { Remote: false } ? _selected : null;
            var source = _source;
            var (views, log) = await Task.Run(() =>
                (_manager.Inspect(rows.Select(r => r.Config).ToList()), selected is null ? "" : _manager.ReadLog(selected.Config, source)));
            for (var i = 0; i < rows.Count; i++) rows[i].Update(views[i]);
            foreach (var g in Groups) g.Update();
            if (selected is not null && selected == _selected && source == _source) Log = LocalNote(selected) ?? log;
        }
        catch (Exception e) { Message = $"상태를 읽지 못했습니다: {e.Message}"; }
        finally { _refreshing = false; }
    }

    /// <summary>원격 서버는 느릴 수 있어 연결마다 따로 갱신한다.</summary>
    async Task PollAsync(string id, bool force)
    {
        if (!_hosts.TryGetValue(id, out var host)) return;
        var configs = _manager.Servers.Where(s => s.Host == id).ToList();
        var selected = _selected is { Remote: true } r && r.Config.Host == id ? r : null;
        var source = _source;
        var log = await host.PollAsync(configs, selected?.Config, source, force);
        foreach (var row in Rows.Where(x => x.Config.Host == id))
            row.Update(host.Views.GetValueOrDefault(row.Config.Id) ?? new(new(ServerStatus.Stopped), [], null, host.Connected ? "확인하는 중" : "연결 안 됨"));
        if (selected is null || selected != _selected || source != _source || !host.Connected) return;
        var output = source.Path == "" ? _outputs.GetValueOrDefault(selected.Config.Id, "").TrimEnd() : "";
        if (log is not null) Log = output == "" ? log : $"{output}\n{log}";
        else if (Log == Loading && host.Views.ContainsKey(selected.Config.Id)) Log = output;
    }

    public async Task ActAsync(ServerRow row, ServerAction action)
    {
        var c = row.Config;
        if (row.Acting) return;
        if (c is { Host: null, Kind: ServerKind.Command })
        {
            if (action != ServerAction.Start && !await StopAsync([c])) return;
            if (action != ServerAction.Stop) await StartAsync([c]);
            return;
        }
        if (c.Host is not null && _hosts[c.Host] is { Shell: null } off) Message = $"{off.Config.Name}에 연결되어 있지 않습니다";
        else if (action == ServerAction.Start && row.RemotePortTaken)
        {
            SelectRow(row);
            if (row.Found is not null) row.Ask(ServerAction.Stop, $"{row.TakenPort} 포트를 다른 폴더에서 켠 프로세스가 쓰고 있습니다. 끄면 다시 시작할 수 있습니다", false);
            else Message = $"{row.Name}: {row.TakenPort} 포트를 다른 계정(root 등)이나 Docker가 쓰고 있어 여기서는 끌 수 없습니다";
        }
        else if (c.Host is not null && RemoteServers.NeedsSudo(c, action)) row.Ask(action, $"{_hosts[c.Host].Config.Name}에서 {(c.RunAs != "" ? c.RunAs + " 계정으로" : "관리자 권한으로")} 실행합니다", false);
        else await RunAsync(row, action, null, 0);
    }

    /// <param name="typed">방금 입력한 sudo 비밀번호. 이번 실행에만 쓰고 보관하지 않는다.</param>
    public async Task ConfirmAsync(ServerRow row, string? typed)
    {
        if (row.Asking is not { } action || row.Acting) return;
        if (row.AskPassword && string.IsNullOrEmpty(typed)) { row.Ask(action, "sudo 비밀번호를 입력해 주세요", true, row.AskStep); return; }
        var step = row.AskPassword ? row.AskStep : 0;
        row.EndAsk();
        await RunAsync(row, action, typed, step);
    }

    async Task RunAsync(ServerRow row, ServerAction action, string? sudo, int step)
    {
        var c = row.Config;
        var host = c.Host is null ? null : _hosts[c.Host];
        if (host is { Shell: null }) { Message = $"{host.Config.Name}에 연결되어 있지 않습니다"; return; }
        var verb = action switch { ServerAction.Start => "시작", ServerAction.Stop => "중지", _ => "재시작" };
        var turn = ++row.Turn;
        row.Waiting = null;
        row.Acting = true;
        if (action != ServerAction.Stop) SelectRow(row);
        Message = $"{row.Name}: {verb}하는 중";
        try
        {
            var shell = host?.Shell;
            var found = row.Found;
            var result = await Task.Run(() => shell is null ? _manager.Run(c, action) : RemoteServers.Run(shell, c, action, sudo, step, found));
            if (result.Sudo == SudoState.NeedsPassword && host!.SudoPassword is { } login)
                result = await Task.Run(() => RemoteServers.Run(shell!, c, action, login, result.Step));
            if (c.Host is not null) _outputs[c.Id] = Log = result.Output;
            if (result.Sudo != SudoState.Ok)
            {
                row.Ask(action, result.Sudo == SudoState.WrongPassword ? "sudo 비밀번호가 맞지 않습니다. 다시 입력해 주세요" : $"{host!.Config.Name}의 sudo 비밀번호가 필요합니다", true, result.Step);
                Message = "";
                return;
            }
            if (!result.Ok)
            {
                Message = $"{row.Name}: {verb}하지 못했습니다 (코드 {result.Code})";
                if (row == _selected) LogChoice = LogSource.Auto;
                return;
            }
            // 명령이 성공해도 서버가 떴다고 볼 수는 없어 실제 상태를 다시 확인한다.
            var want = action != ServerAction.Stop;
            // 솔루션은 뜨는 데 몇 분 걸리기도 한다. 기다리는 동안에도 중지는 누를 수 있다.
            row.Waiting = want ? Starting : Stopping;
            row.Acting = false;
            var reached = false;
            var last = new ServerView(new(ServerStatus.Stopped), [], null);
            for (var until = DateTime.UtcNow.AddSeconds(c.Port is null ? 10 : want ? 180 : 90); !reached && DateTime.UtcNow < until; await Task.Delay(reached ? 0 : 1500))
            {
                last = await Task.Run(() => shell is null ? _manager.Inspect([c])[0] : RemoteServers.Inspect(shell, [c])[0]);
                if (turn != row.Turn) return;
                reached = want ? last.Running && c.AllPorts.All(last.Ports.Contains) : !last.Running && !c.AllPorts.Any(last.Ports.Contains);
                if (want && last.State.Status == ServerStatus.Exited) break;
            }
            if (turn != row.Turn) return;
            var left = want ? c.AllPorts.Except(last.Ports).ToList() : c.AllPorts.Intersect(last.Ports).ToList();
            Message = reached ? $"{row.Name}: {verb}했습니다" : $"{row.Name}: {verb} 명령은 끝났지만 {(left.Count > 0 ? $"{string.Join(", ", left)} 포트가 {(want ? "열리지 않았습니다" : "아직 열려 있습니다")}" : want ? "실행 중인 것이 확인되지 않습니다" : "중지된 것이 확인되지 않습니다")}. 로그를 확인해 주세요";
            if (result.NoLinger) Message += $"\nDevTray 연결이 끊기면 이 서버도 꺼질 수 있습니다. 원격 서버에서 한 번만 실행해 주세요: sudo loginctl enable-linger {host!.Config.User}";
        }
        catch (Exception e) { Message = $"{row.Name}: {e.Message}"; }
        finally
        {
            if (turn == row.Turn) { row.Waiting = null; row.Acting = false; }
            if (host is not null) await PollAsync(host.Config.Id, true);
            await RefreshAsync();
        }
    }

    public async Task LoginAsync(HostViewModel host, string password)
    {
        if (password == "") return;
        await host.ConnectAsync(password);
        await RefreshAsync();
    }

    public async Task SubmitHostAsync(string password)
    {
        if (HostForm is not { } f) return;
        if (!int.TryParse(f.Port, out var port)) { f.Fail("포트는 숫자로 입력해 주세요"); return; }
        if (!f.Existing && password == "") { f.Fail("비밀번호를 입력해 주세요"); return; }
        var name = f.Name.Trim() == "" ? f.Address.Trim() : f.Name.Trim();
        var h = new HostConfig(f.Id ?? Guid.NewGuid().ToString("N"), name, f.Address.Trim(), port, f.User.Trim(), f.SavePassword, f.SudoUsesLogin, f.HostKey);
        try
        {
            if (_hosts.TryGetValue(h.Id, out var old))
            {
                // 다른 서버로 저장된 비밀번호를 보내지 않도록 주소나 계정이 바뀌면 다시 입력받는다.
                var same = (old.Config.Address, old.Config.Port, old.Config.User) == (h.Address, h.Port, h.User);
                if (!same && password == "") { f.Fail("주소나 계정을 바꾸면 비밀번호를 다시 입력해야 합니다"); return; }
                if ((old.Config.Address, old.Config.Port) != (h.Address, h.Port)) h = h with { HostKey = null };
                _manager.SaveHost(h);
                if (!h.SavePassword || !same) Credentials.Delete(h.Id);
                old.Update(h);
            }
            else _manager.SaveHost(h);
        }
        catch (Exception e) { f.Fail(e.Message); return; }
        HostForm = null;
        Message = "";
        Rebuild();
        if (_hosts.TryGetValue(h.Id, out var host)) { await host.ConnectAsync(password == "" ? null : password); await RefreshAsync(); }
    }

    void RemoveHost()
    {
        if (HostForm is not { Id: { } id } f) return;
        var count = _manager.Servers.Count(s => s.Host == id);
        if (MessageBox.Show($"{f.Name} 연결과 저장된 비밀번호를 삭제할까요?{(count > 0 ? $" 여기에 등록한 서버 {count}개도 목록에서 사라집니다." : "")} 원격 서버에서 실행 중인 것은 그대로 둡니다.",
                "DevTray", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { Credentials.Delete(id); _manager.DeleteHost(id); }
        catch (Exception e) { f.Fail(e.Message); return; }
        HostForm = null;
        Message = "연결을 삭제했습니다";
        Rebuild();
    }

    void SetConflict((ServerConfig, PortEntry)? conflict) { _conflict = conflict; Raise(nameof(CanFreePort)); }

    public async Task<string> StartAsync(IReadOnlyList<ServerConfig> servers)
    {
        if (_busy) return Message;
        _busy = true;
        SetConflict(null);
        var started = new List<string>();
        var problems = new List<string>();
        foreach (var s in servers)
        {
            try
            {
                if (s.Kind == ServerKind.Actions)
                {
                    var r = await Task.Run(() => _manager.Run(s, ServerAction.Start));
                    if (r.Ok) started.Add(s.Name); else problems.Add($"{s.Name}: {r.Output}");
                    continue;
                }
                if (await Task.Run(() => ServerManager.PortConflict(s)) is { } used)
                {
                    SetConflict((s, used));
                    problems.Add($"{s.Name}: {used.Port} 포트를 {used.Name}이(가) 쓰고 있습니다" + (used.ProtectedReason is { } reason ? $" (보호됨 · {reason})" : ""));
                    continue;
                }
                await Task.Run(() => _manager.Start(s));
                started.Add(s.Name);
            }
            catch (Exception e) { problems.Add($"{s.Name}: {e.Message}"); }
        }
        if (started.Count > 0) problems.Insert(0, $"{string.Join(", ", started)} 서버를 시작했습니다");
        Message = string.Join("\n", problems);
        if (servers.Count == 1) SelectRow(Rows.FirstOrDefault(r => r.Config.Id == servers[0].Id));
        _busy = false;
        await RefreshAsync();
        return Message;
    }

    public async Task<bool> StopAsync(IReadOnlyList<ServerConfig> servers)
    {
        if (_busy) return false;
        _busy = true;
        SetConflict(null);
        var problems = new List<string>();
        foreach (var s in servers)
            try
            {
                if (s.Kind != ServerKind.Actions) await Task.Run(() => _manager.Stop(s));
                else if (await Task.Run(() => _manager.Run(s, ServerAction.Stop)) is { Ok: false } r) problems.Add($"{s.Name}: {r.Output}");
            }
            catch (Exception e) { problems.Add($"{s.Name}: {e.Message}"); }
        Message = problems.Count > 0 ? string.Join("\n", problems) : $"{string.Join(", ", servers.Select(s => s.Name))} 서버를 중지했습니다";
        _busy = false;
        await RefreshAsync();
        return problems.Count == 0;
    }

    async Task FreePortAsync()
    {
        if (_conflict is not { } c) return;
        SetConflict(null);
        try { await Task.Run(() => ProcessTools.KillTree(c.Entry.Pid, c.Entry.Name, c.Entry.Created)); }
        catch (Exception e) { Message = $"{c.Entry.Port} 포트: {e.Message}"; return; }
        await StartAsync([c.Server]);
    }

    void SubmitForm()
    {
        if (Form is not { } f) return;
        var typed = f.Port.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
        var ports = typed.Select(p => int.TryParse(p, out var n) ? n : 0).ToList();
        if (ports.Contains(0) || ports.Count > 10) { f.Fail("포트는 숫자로 입력하고 여러 개면 쉼표로 나눠 주세요. 예: 8080, 8443"); return; }
        var id = f.Id ?? Guid.NewGuid().ToString("N");
        try { _manager.Save(f.Build(id, ports)); }
        catch (Exception e) { if (f.IsActions && f.Script == "") f.ShowDetails = true; f.Fail(e.Message); return; }
        Form = null;
        Message = "저장했습니다";
        Rebuild(id);
    }

    void DeleteServer()
    {
        if (Form is not { Id: { } id } f) return;
        if (MessageBox.Show($"{f.Name} 서버를 목록에서 삭제할까요? 프로젝트 파일이나 실행 중인 서버는 건드리지 않습니다.", "DevTray", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { _manager.Delete(id); }
        catch (Exception e) { f.Fail(e.Message); return; }
        Form = null;
        Message = "목록에서 삭제했습니다";
        Rebuild();
    }
}
