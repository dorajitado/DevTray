using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace DevTray.Core;

public enum ServerKind { Command, Actions, Systemd }

/// <summary>시작과 중지가 따로 있는 서버의 명령. Restart, Status, Log는 비워 둘 수 있다.</summary>
public sealed record ServerActions(string Start, string Stop, string Restart = "", string Status = "", string Log = "",
    bool SudoStart = false, bool SudoStop = false, bool SudoRestart = false, bool SudoStatus = false);

/// <summary>볼 수 있는 로그 하나. Path가 비어 있으면 DevTray가 받은 출력과 자동으로 찾은 파일을 뜻한다.</summary>
public sealed partial record LogSource(string Name, string Path)
{
    public static readonly LogSource Auto = new("실행 출력", "");

    /// <summary>한 줄에 하나씩, '이름 = 위치' 또는 위치만 적는다.</summary>
    public static List<LogSource> Parse(string text) => text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(line =>
    {
        var m = Named().Match(line);
        var path = (m.Success ? m.Groups[2].Value : line).Trim('"');
        return new LogSource(m.Success ? m.Groups[1].Value : path.Any(char.IsWhiteSpace) ? path : path[(path.LastIndexOfAny(['/', '\\']) + 1)..], path);
    }).ToList();

    /// <summary>날짜가 들어간 파일 이름은 내일도 맞도록 * 로 바꾼다.</summary>
    public static string FollowDates(string path)
    {
        var name = path.LastIndexOfAny(['/', '\\']) + 1;
        return path[..name] + Date().Replace(path[name..], "*", 1);
    }

    [GeneratedRegex(@"^([^/\\~=]{1,30}?)\s+=\s+(.+)$")] private static partial Regex Named();
    [GeneratedRegex(@"20\d\d([-_.]?)(0[1-9]|1[0-2])\1([0-2]\d|3[01])([-_.]?\d{2,6})?")] private static partial Regex Date();
}

/// <param name="Port">대표 포트.</param>
/// <param name="MorePorts">함께 확인할 포트. 쉼표로 구분한다.</param>
/// <param name="Logs">로그 위치. 한 줄에 하나.</param>
/// <param name="RunAs">원격의 동작별 명령을 실행할 계정. 비어 있으면 접속한 계정.</param>
/// <param name="Command">Systemd이면 서비스 이름. Actions이면 쓰지 않는다.</param>
/// <param name="Host">원격 서버의 연결 ID. 내 PC이면 null.</param>
/// <param name="Sudo">Systemd에서 시스템 서비스인지. 아니면 사용자 서비스.</param>
public sealed record ServerConfig(string Id, string Project, string Name, string Command, string Folder, int? Port,
    string? Host = null, ServerKind Kind = ServerKind.Command, ServerActions? Actions = null, bool Sudo = false,
    string MorePorts = "", string Logs = "", string RunAs = "")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<int> AllPorts => Port is not { } first ? [] :
        [first, .. MorePorts.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(p => int.TryParse(p, out var n) ? n : 0).Where(n => n != first)];
    [System.Text.Json.Serialization.JsonIgnore]
    public List<LogSource> LogSources => LogSource.Parse(Logs != "" ? Logs : Actions?.Log ?? "");
}

public enum ServerStatus { Stopped, Running, Exited }

public sealed record ServerState(ServerStatus Status, int Pid = 0, long Created = 0, int ExitCode = 0);

/// <summary>서버 포트를 DevTray가 켜지 않은 프로세스가 쓰고 있는 상태.</summary>
/// <param name="IsServer">등록한 폴더에서 실행된 프로세스라 이 서버로 볼 수 있는지.</param>
/// <param name="Root">중지할 때 종료할 최상위 프로세스.</param>
public sealed record ExternalServer(PortEntry Listener, bool IsServer, ProcessDetails? Root, string RootName);

/// <summary>원격 서버의 포트를 쓰는, DevTray가 켜지 않은 프로세스.</summary>
/// <param name="Started">PID가 다른 프로세스에 다시 쓰였는지 확인하는 시작 시각.</param>
/// <param name="IsServer">등록한 폴더에서 실행된 프로세스라 이 서버로 볼 수 있는지.</param>
public sealed record RemoteProcess(int Pid, string Started, string CommandLine, string Folder, bool IsServer);

/// <param name="Ports">서버가 실제로 연 포트.</param>
/// <param name="Note">정해진 상태 이름 대신 보여줄 말.</param>
public sealed record ServerView(ServerState State, IReadOnlyList<int> Ports, ExternalServer? External, string? Note = null, RemoteProcess? Found = null)
{
    public bool Owned => State.Status == ServerStatus.Running;
    public bool Running => Owned || External is { IsServer: true } || Found is { IsServer: true };
}

/// <summary>
/// 등록한 서버를 실행하고 종료한다. 출력은 파이프가 아니라 파일로 보내므로 DevTray가 끝나도 서버는 계속 돌 수 있고,
/// 다음에 실행하면 PID와 생성 시각으로 다시 찾아 연결한다.
/// </summary>
public sealed partial class ServerManager : IDisposable
{
    sealed record Saved(int Pid, long Created);
    sealed record Live(int Pid, long Created, SafeProcessHandle Handle);

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    readonly string _folder;
    readonly object _lock = new();
    readonly Dictionary<string, Live> _live = [];
    readonly Dictionary<string, int> _exited = [];
    readonly Dictionary<string, (DateTime At, bool Running)> _checked = [];
    List<ServerConfig> _servers;
    List<HostConfig> _hosts;

    static ServerManager() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public ServerManager(string folder)
    {
        _folder = folder;
        _servers = Read<List<ServerConfig>>("servers.json") ?? [];
        _hosts = Read<List<HostConfig>>("hosts.json") ?? [];
        foreach (var (id, s) in Read<Dictionary<string, Saved>>("running.json") ?? [])
            if (ProcessTools.Attach(s.Pid, s.Created) is { } h) _live[id] = new(s.Pid, s.Created, h);
    }

    public IReadOnlyList<ServerConfig> Servers { get { lock (_lock) return _servers.ToList(); } }
    public IReadOnlyList<HostConfig> Hosts { get { lock (_lock) return _hosts.ToList(); } }

    /// <summary>비밀번호는 받지 않는다. hosts.json에는 주소와 계정만 들어간다.</summary>
    public void SaveHost(HostConfig host)
    {
        if (host.Address == "" || host.User == "" || host.Name == "") throw new ArgumentException("이름, 주소, 계정을 입력해 주세요.");
        if (host.Address.Any(char.IsWhiteSpace) || host.User.Any(char.IsWhiteSpace)) throw new ArgumentException("주소와 계정에는 공백을 넣을 수 없습니다.");
        if (host.Port is < 1 or > 65535) throw new ArgumentException("포트는 1~65535 사이여야 합니다.");
        lock (_lock)
        {
            var next = _hosts.ToList();
            var i = next.FindIndex(h => h.Id == host.Id);
            if (i < 0) next.Add(host); else next[i] = host;
            Write("hosts.json", next);
            _hosts = next;
        }
    }

    /// <summary>연결과 그 연결에 등록한 서버를 목록에서 지운다. 원격 서버에서는 아무것도 바꾸지 않는다.</summary>
    public void DeleteHost(string id)
    {
        lock (_lock)
        {
            var servers = _servers.Where(s => s.Host != id).ToList();
            Write("servers.json", servers);
            _servers = servers;
            var hosts = _hosts.Where(h => h.Id != id).ToList();
            Write("hosts.json", hosts);
            _hosts = hosts;
        }
    }

    public bool AnyRunning => Servers.Any(s => GetState(s.Id).Status == ServerStatus.Running);

    public void Save(ServerConfig server)
    {
        Validate(server);
        if (server.Host is null && !Directory.Exists(server.Folder)) throw new ArgumentException("폴더를 찾을 수 없습니다.");
        if (server.AllPorts.Any(p => p is < 1 or > 65535)) throw new ArgumentException("포트는 1~65535 사이여야 합니다.");
        lock (_lock)
        {
            var next = _servers.ToList();
            var i = next.FindIndex(s => s.Id == server.Id);
            if (i < 0) next.Add(server); else next[i] = server;
            Write("servers.json", next);
            _servers = next;
        }
    }

    static void Validate(ServerConfig s)
    {
        if (s.Name.Trim() == "") throw new ArgumentException("이름을 입력해 주세요.");
        var a = s.Actions;
        string[] commands = s.Kind == ServerKind.Actions ? [a?.Start ?? "", a?.Stop ?? "", a?.Restart ?? "", a?.Status ?? "", a?.Log ?? ""] : [s.Command];
        if (commands.Append(s.Folder).Any(c => c.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)) throw new ArgumentException("명령은 한 줄로 입력해 주세요.");
        if (s.Kind == ServerKind.Actions)
        {
            if (a is null || a.Start == "" || a.Stop == "") throw new ArgumentException("시작과 중지 명령을 입력해 주세요.");
            if (s.Port is null && a.Status == "") throw new ArgumentException("실행 중인지 알 수 있도록 포트나 상태 확인 명령 중 하나를 입력해 주세요.");
            var sudo = new[] { (a.SudoStart, a.Start), (a.SudoStop, a.Stop), (a.SudoRestart, a.Restart), (a.SudoStatus, a.Status) };
            if (sudo.Any(x => x.Item1 && x.Item2.AsSpan().IndexOfAny(";&|<>`$()") >= 0))
                throw new ArgumentException("sudo로 실행할 명령에는 &&, |, ;, $ 같은 기호를 쓸 수 없습니다. 스크립트 파일로 만들어 주세요.");
            if (sudo.Any(x => x.Item1 && Regex.IsMatch(x.Item2, @"^(sudo\s|-)"))) throw new ArgumentException("sudo를 켰다면 명령에서 sudo는 빼 주세요.");
        }
        else if (s.Command == "") throw new ArgumentException(s.Kind == ServerKind.Systemd ? "서비스 이름을 입력해 주세요." : "명령을 입력해 주세요.");
        else if (s.Kind == ServerKind.Systemd && !Regex.IsMatch(s.Command, @"^[A-Za-z0-9_@][A-Za-z0-9:_.@\\-]*$")) throw new ArgumentException("서비스 이름이 올바르지 않습니다. 예: nginx.service");
        if (s.Logs.AsSpan().IndexOfAny('\r', '\0') >= 0 || s.Logs.Length > 4000) throw new ArgumentException("로그 위치가 올바르지 않습니다.");
        if (s.RunAs != "" && !Regex.IsMatch(s.RunAs, @"^[A-Za-z_][A-Za-z0-9_.-]*$")) throw new ArgumentException("실행 계정에는 리눅스 계정 이름만 입력해 주세요. 예: tomcat");
        if (s.Host is null && s.Kind == ServerKind.Systemd) throw new ArgumentException("systemd 서비스는 원격 서버에서만 쓸 수 있습니다.");
    }

    public void Delete(string id)
    {
        lock (_lock)
        {
            if (GetState(id).Status == ServerStatus.Running) throw new InvalidOperationException("실행 중인 서버는 먼저 중지해 주세요.");
            var next = _servers.Where(s => s.Id != id).ToList();
            Write("servers.json", next);
            _servers = next;
            _exited.Remove(id);
            if (File.Exists(LogPath(id))) File.Delete(LogPath(id));
        }
    }

    public ServerState GetState(string id)
    {
        lock (_lock)
        {
            if (_live.TryGetValue(id, out var p))
            {
                if (ProcessTools.ExitCode(p.Handle) is not { } code) return new(ServerStatus.Running, p.Pid, p.Created);
                Forget(id);
                _exited[id] = code;
            }
            return _exited.TryGetValue(id, out var exit) ? new(ServerStatus.Exited, ExitCode: exit) : new(ServerStatus.Stopped);
        }
    }

    /// <summary>직접 켠 서버와 밖에서 켠 서버를 모두 확인한다.</summary>
    public List<ServerView> Inspect(IReadOnlyList<ServerConfig> servers)
    {
        var states = servers.Select(s => GetState(s.Id)).ToList();
        var listeners = servers.Where((s, i) => s.Port is not null || states[i].Status == ServerStatus.Running).Any() ? PortScanner.Scan() : [];
        return servers.Select((s, i) =>
        {
            if (s.Kind == ServerKind.Actions)
            {
                var open = s.AllPorts.Where(p => listeners.Any(l => l.Port == p)).ToList();
                var on = s.Port is not null ? open.Count > 0 : CheckStatus(s);
                return new ServerView(new(on ? ServerStatus.Running : ServerStatus.Stopped), open, null);
            }
            if (states[i].Status == ServerStatus.Running)
            {
                var pids = ProcessTools.Descendants(states[i].Pid, states[i].Created).Select(p => p.Pid).ToHashSet();
                return new ServerView(states[i], listeners.Where(p => pids.Contains(p.Pid)).Select(p => p.Port).Distinct().ToList(), null);
            }
            var used = s.AllPorts.Select(p => listeners.FirstOrDefault(l => l.Port == p)).FirstOrDefault(l => l is not null);
            return used is null ? new ServerView(states[i], [], null) : new(states[i], s.AllPorts.Where(p => listeners.Any(l => l.Port == p)).ToList(), Identify(s, used));
        }).ToList();
    }

    /// <summary>상태 확인 명령의 종료 코드가 0이면 실행 중으로 본다. 화면이 자주 갱신되므로 5초 동안 결과를 다시 쓴다.</summary>
    bool CheckStatus(ServerConfig s)
    {
        lock (_checked) if (_checked.TryGetValue(s.Id, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(5)) return c.Running;
        var running = RunCommand(s.Actions!.Status, s.Folder, LogPath(s.Id) + ".status", 5) == 0;
        lock (_checked) _checked[s.Id] = (DateTime.UtcNow, running);
        return running;
    }

    /// <summary>끝날 때까지 기다린다. 시간 안에 끝나지 않으면 자식까지 종료하고 null을 돌려준다.</summary>
    int? RunCommand(string command, string folder, string log, int seconds)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var p = Launch(command, folder, log);
        using var handle = p.Handle;
        for (var until = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < until; Thread.Sleep(50))
            if (ProcessTools.ExitCode(handle) is { } code) return code;
        ProcessTools.KillOwnedTree(p.Pid, p.Created);
        return null;
    }

    /// <summary>내 PC에서 동작별 명령을 실행한다.</summary>
    public ActionResult Run(ServerConfig s, ServerAction action)
    {
        foreach (var (command, _) in RemoteServers.Steps(s, action))
        {
            var code = RunCommand(command, s.Folder, LogPath(s.Id), 100);
            lock (_checked) _checked.Remove(s.Id);
            if (code is null) return new(-1, $"100초 안에 끝나지 않아 멈췄습니다: {command}");
            if (code != 0) return new(code.Value, $"명령이 오류로 끝났습니다 (코드 {code}): {command}");
        }
        return new(0, "");
    }

    static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
        { "cmd.exe", "powershell.exe", "pwsh.exe", "bash.exe", "sh.exe", "wsl.exe", "conhost.exe", "WindowsTerminal.exe", "OpenConsole.exe", "explorer.exe" };

    static ExternalServer Identify(ServerConfig server, PortEntry used)
    {
        if (used.ProtectedReason is not null || !RunsIn(server.Folder, used.Pid, used.CommandLine)) return new(used, false, null, used.Name);
        // 실행기(venv의 python, npm 등)까지 올라가되, 사용자가 열어 둔 터미널이나 편집기는 건드리지 않는다.
        var nodes = ProcessTools.Snapshot().ToDictionary(p => p.Pid);
        var root = new ProcessDetails(used.Pid, used.Path, used.CommandLine, used.Created);
        var name = used.Name;
        while (nodes.TryGetValue(root.Pid, out var node) && nodes.TryGetValue(node.ParentPid, out var parent)
               && !Shells.Contains(parent.Name) && ProcessTools.GetDetails(parent.Pid) is { } d && d.Created <= root.Created
               && ProcessTools.ProtectedReason(parent.Pid, parent.Name, d.Path) is null
               && (parent.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && RunsIn(server.Folder, d.Pid, d.CommandLine)))
            (root, name) = (d, parent.Name);
        return new(used, true, root, name);
    }

    static bool RunsIn(string folder, int pid, string? commandLine)
    {
        var target = folder.Replace('/', '\\').TrimEnd('\\');
        if (ProcessTools.WorkingFolder(pid) is { } cwd && Within(cwd.TrimEnd('\\'), target)) return true;
        var text = (commandLine ?? "").Replace('/', '\\');
        for (var i = text.IndexOf(target, StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(target, i + 1, StringComparison.OrdinalIgnoreCase))
            if (i + target.Length == text.Length || text[i + target.Length] is '\\' or '"' or ' ') return true;
        return false;
    }

    static bool Within(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>직접 켠 서버든 밖에서 켠 서버든 중지한다.</summary>
    public void Stop(ServerConfig server)
    {
        var view = Inspect([server])[0];
        if (view.Owned) Stop(server.Id);
        else if (view.External is { IsServer: true, Root: { } root } e) ProcessTools.KillTree(root.Pid, e.RootName, root.Created);
    }

    /// <summary>설정한 포트를 이미 쓰고 있는 프로세스.</summary>
    public static PortEntry? PortConflict(ServerConfig server) =>
        server.Port is not null ? PortScanner.Scan().FirstOrDefault(p => server.AllPorts.Contains(p.Port)) : null;

    public void Start(ServerConfig server)
    {
        lock (_lock)
        {
            if (GetState(server.Id).Status == ServerStatus.Running) return;
            if (!Directory.Exists(server.Folder)) throw new InvalidOperationException($"폴더를 찾을 수 없습니다: {server.Folder}");
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath(server.Id))!);
            var pid = Launch(server.Command, server.Folder, LogPath(server.Id));
            _exited.Remove(server.Id);
            _live[server.Id] = pid;
            SaveRunning();
        }
    }

    public void Stop(string id)
    {
        lock (_lock)
        {
            if (GetState(id) is not { Status: ServerStatus.Running } s) return;
            ProcessTools.KillOwnedTree(s.Pid, s.Created);
            Forget(id);
        }
    }

    void Forget(string id)
    {
        if (_live.Remove(id, out var p)) p.Handle.Dispose();
        SaveRunning();
    }

    void SaveRunning() => Write("running.json", _live.ToDictionary(p => p.Key, p => new Saved(p.Value.Pid, p.Value.Created)));

    public string LogPath(string id) => Path.Combine(_folder, "logs", id + ".log");

    /// <summary>로그의 마지막 부분. 색상 코드를 지우고, UTF-8이 아닌 줄은 한국어 코드 페이지로 읽는다.</summary>
    public string ReadLog(string id, int maxLines = 300) => ReadFile(LogPath(id), maxLines);

    /// <summary>로그 위치를 등록했으면 그 파일을, 아니면 명령의 출력을 읽는다.</summary>
    public string ReadLog(ServerConfig s, LogSource? source = null)
    {
        source ??= s.LogSources.FirstOrDefault() ?? LogSource.Auto;
        if (source.Path == "") return ReadLog(s.Id);
        try
        {
            var path = Path.Combine(s.Folder, source.Path);
            if (path.AsSpan().IndexOfAny('*', '?') < 0) return File.Exists(path) ? ReadFile(path, 300, true) : $"파일을 찾지 못했습니다: {path}";
            var newest = new DirectoryInfo(Path.GetDirectoryName(path)!).EnumerateFiles(Path.GetFileName(path)).MaxBy(f => f.LastWriteTimeUtc);
            return newest is null ? $"파일을 찾지 못했습니다: {path}" : $"[로그 파일] {newest.FullName}\n{ReadFile(newest.FullName, 300, true)}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return $"로그를 읽지 못했습니다: {e.Message}"; }
    }

    /// <summary>등록한 폴더와 그 옆에서 최근 30일 안에 쓴 로그 파일을 찾는다.</summary>
    public static List<string> FindLogs(ServerConfig s)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
        return new DirectoryInfo(s.Folder).EnumerateFiles("*.log", options).Take(5000)
            .Where(f => !f.FullName.Contains("\\node_modules\\") && f.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-30))
            .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).Take(15).ToList();
    }

    public static string StripAnsi(string text) => Ansi().Replace(text, "");

    /// <summary>UTF-8이 아닌 줄은 한국어 코드 페이지로 읽는다.</summary>
    internal static string DecodeText(ReadOnlySpan<byte> bytes) => string.Join('\n', Decode(bytes));

    static string ReadFile(string path, int maxLines, bool explain = false)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var from = Math.Max(0, f.Length - 128 * 1024);
            f.Position = from;
            var bytes = new byte[f.Length - from];
            var count = f.ReadAtLeast(bytes, bytes.Length, false);
            var lines = Decode(bytes.AsSpan(0, count));
            if (from > 0) lines.RemoveAt(0);
            return string.Join('\n', lines.TakeLast(maxLines));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return explain ? $"로그를 읽지 못했습니다: {e.Message}" : ""; }
    }

    static List<string> Decode(ReadOnlySpan<byte> bytes)
    {
        var strict = new UTF8Encoding(false, true);
        var lines = new List<string>();
        while (true)
        {
            var end = bytes.IndexOf((byte)'\n');
            var line = end < 0 ? bytes : bytes[..end];
            string text;
            try { text = strict.GetString(line); }
            catch (DecoderFallbackException) { text = Encoding.GetEncoding(949).GetString(line); }
            lines.Add(Ansi().Replace(text, "").TrimEnd('\r'));
            if (end < 0) return lines;
            bytes = bytes[(end + 1)..];
        }
    }

    [GeneratedRegex(@"\x1b(\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(\x07|\x1b\\)|[@-Z\\^_])")] private static partial Regex Ansi();

    T? Read<T>(string file)
    {
        var path = Path.Combine(_folder, file);
        if (!File.Exists(path)) return default;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path)); }
        catch (JsonException)
        {
            File.Copy(path, path + ".broken", true); // 다음 저장 때 덮어쓰기 전에 원본을 남긴다.
            return default;
        }
    }

    void Write<T>(string file, T value)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, file);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, Indented));
        File.Move(path + ".tmp", path, true);
    }

    static Live Launch(string command, string folder, string log)
    {
        using var output = File.OpenHandle(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete | FileShare.Inheritable);
        using var input = File.OpenHandle(@"\\.\NUL", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Inheritable);
        var env = FreshEnvironment();
        env["PYTHONUNBUFFERED"] = "1"; // 파일로 보내면 Python이 출력을 모아 두어 로그가 늦게 보인다.
        env["NO_COLOR"] = "1";
        env["DEVTRAY_COMMAND"] = command;
        var block = string.Concat(env.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key}={p.Value}\0")) + "\0";

        // 입력이 끊기면 스스로 꺼지는 개발 서버가 있어, 안쪽 cmd의 입력을 보이지 않는 콘솔(CON)에 연결한다.
        // 명령은 지연 확장(!)으로 넘겨 바깥 cmd가 &&나 따옴표를 해석하지 않게 한다.
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var line = new StringBuilder($"\"{cmd}\" /d /v:on /s /c \"\"{cmd}\" /d /v:off /s /c \"!DEVTRAY_COMMAND!\" <CON\"");
        var si = new StartupInfo
        {
            Size = Marshal.SizeOf<StartupInfo>(), Flags = 0x100,
            Input = input.DangerousGetHandle(), Output = output.DangerousGetHandle(), Error = output.DangerousGetHandle(),
        };
        const uint noWindow = 0x08000000, unicodeEnvironment = 0x400;
        if (!CreateProcessW(cmd, line, 0, 0, true, noWindow | unicodeEnvironment, block.ToCharArray(), folder, ref si, out var pi))
            throw new Win32Exception();
        CloseHandle(pi.Thread);
        var handle = new SafeProcessHandle(pi.Process, true);
        return new(pi.Pid, ProcessTools.CreatedAt(handle) ?? throw new Win32Exception(), handle);
    }

    /// <summary>새로 연 터미널과 같은 환경 변수. DevTray가 시작된 뒤 바뀐 PATH도 반영된다.</summary>
    static Dictionary<string, string> FreshEnvironment()
    {
        using var token = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!CreateEnvironmentBlock(out var block, token.Token, false)) throw new Win32Exception();
        try
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var p = block; Marshal.PtrToStringUni(p) is { Length: > 0 } entry; p += (entry.Length + 1) * 2)
                if (entry.IndexOf('=', 1) is > 0 and var i) env[entry[..i]] = entry[(i + 1)..];
            return env;
        }
        finally { DestroyEnvironmentBlock(block); }
    }

    public void Dispose() { lock (_lock) { foreach (var p in _live.Values) p.Handle.Dispose(); _live.Clear(); } }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation { public nint Process, Thread; public int Pid, Tid; }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string app, StringBuilder line, nint processAttributes, nint threadAttributes, bool inherit,
        uint flags, char[] env, string folder, ref StartupInfo si, out ProcessInformation pi);
    [DllImport("kernel32")] static extern bool CloseHandle(nint h);
    [DllImport("userenv", SetLastError = true)] static extern bool CreateEnvironmentBlock(out nint block, nint token, bool inherit);
    [DllImport("userenv")] static extern bool DestroyEnvironmentBlock(nint block);
}
