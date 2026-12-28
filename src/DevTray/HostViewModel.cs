using System.Windows;
using DevTray.Core;

namespace DevTray;

public enum LinkState { Idle, Connecting, Connected, NeedPassword, NeedTrust, KeyChanged, Failed }

/// <summary>원격 서버 연결 하나. 비밀번호는 이 객체와 자격 증명 관리자에만 있다.</summary>
public sealed class HostViewModel(HostConfig config, Action<HostConfig> save) : Observable
{
    IRemoteLink? _link;
    string? _password, _newKey;
    string _error = "";
    LinkState _state = LinkState.Idle;
    DateTime _retryAt, _polledAt;
    bool _polling;
    int _generation;

    public HostConfig Config { get; private set; } = config;
    public IReadOnlyDictionary<string, ServerView> Views { get; private set; } = new Dictionary<string, ServerView>();
    public LinkState State => _state;
    public bool Connected => _state == LinkState.Connected;
    public IRemoteShell? Shell => Connected ? _link : null;
    public string? SudoPassword => Config.SudoUsesLogin ? _password : null;
    public string Address => $"{Config.User}@{Config.Address}{(Config.Port == 22 ? "" : ":" + Config.Port)}";
    public bool NeedsPassword => _state == LinkState.NeedPassword;
    public bool NeedsTrust => _state == LinkState.NeedTrust;
    public bool CanRetry => _state == LinkState.Failed;
    public string MoreLabel => $"{Config.Name} 연결 더 보기";
    public string EditLabel => $"{Config.Name} 연결 편집";
    public string Status => _state switch
    {
        LinkState.Connected => $"{Address} · 연결됨",
        LinkState.Connecting => $"{Address} · 연결하는 중",
        _ => Address,
    };
    public string Problem => _state switch
    {
        LinkState.NeedPassword => _error == "" ? "비밀번호를 입력해 주세요" : _error,
        LinkState.NeedTrust => $"처음 접속하는 서버입니다. 지문이 서버 관리자가 알려준 값과 같은지 확인해 주세요\n{_newKey}",
        LinkState.KeyChanged => $"서버 지문이 바뀌어 접속을 막았습니다. 서버를 다시 설치한 게 아니라면 접속하지 마세요. 맞다면 연결 편집에서 저장된 지문을 지워 주세요\n{_newKey}",
        LinkState.Failed => _error,
        _ => "",
    };
    public bool HasProblem => Problem != "";

    static IRemoteLink Open(HostConfig host, string password)
    {
#if DEBUG
        if (FakeLink.Bash is not null) return FakeLink.Connect(host, password);
#endif
        return RemoteHost.Connect(host, password);
    }

    void Set(LinkState state, string error = "") { (_state, _error) = (state, error); RaiseAll(); }

    /// <param name="typed">방금 입력한 비밀번호. 접속에 성공한 뒤에만 저장한다.</param>
    public async Task ConnectAsync(string? typed = null)
    {
        if (_state is LinkState.Connecting or LinkState.Connected) return;
        var generation = _generation;
        if (typed is not null) _password = typed;
        if (_password is null && Config.SavePassword)
            try { _password = Credentials.Read(Config.Id); }
            catch (System.ComponentModel.Win32Exception e) { Set(LinkState.NeedPassword, $"저장된 비밀번호를 읽지 못했습니다: {e.Message}"); return; }
        if (_password is null) { Set(LinkState.NeedPassword); return; }
        Set(LinkState.Connecting);
        var (host, password) = (Config, _password);
        try
        {
            var link = await Task.Run(() => Open(host, password));
            if (generation != _generation) { link.Dispose(); return; } // 기다리는 동안 설정이 바뀌었다.
            _link?.Dispose();
            _link = link;
            Set(LinkState.Connected);
            if (Config.SavePassword)
                try { if (Credentials.Read(Config.Id) != password) Credentials.Save(Config.Id, Config.User, password); }
                catch (System.ComponentModel.Win32Exception e) { MessageBox.Show($"비밀번호를 저장하지 못했습니다: {e.Message}", "DevTray"); }
        }
        catch (Exception e) when (generation == _generation)
        {
            if (e is HostKeyException k) { _newKey = k.Key; Set(k.Changed ? LinkState.KeyChanged : LinkState.NeedTrust); }
            // 계정이 잠기지 않도록 틀린 비밀번호로 다시 시도하지 않는다.
            else if (e is LoginException) { _password = null; Set(LinkState.NeedPassword, e.Message); }
            else { _retryAt = DateTime.UtcNow.AddSeconds(30); Set(LinkState.Failed, $"접속하지 못했습니다: {e.Message}"); }
        }
        catch (Exception) { }
    }

    public async Task TrustAsync()
    {
        if (_newKey is null || _state != LinkState.NeedTrust) return;
        Config = Config with { HostKey = _newKey };
        save(Config);
        await ConnectAsync();
    }

    public void Update(HostConfig config)
    {
        var moved = (config.Address, config.Port) != (Config.Address, Config.Port);
        Config = moved ? config with { HostKey = null } : config;
        _password = null;
        Disconnect();
    }

    public void Disconnect()
    {
        _generation++;
        _link?.Dispose();
        _link = null;
        Views = new Dictionary<string, ServerView>();
        Set(LinkState.Idle);
    }

    /// <summary>연결을 유지하고 서버 상태를 읽는다. 자주 불러도 5초에 한 번만 실제로 읽는다.</summary>
    /// <summary>읽는 도중에 다시 읽어 달라는 요청이 왔다. 끝나면 기다리지 않고 한 번 더 읽는다.</summary>
    bool _again;

    public async Task<string?> PollAsync(IReadOnlyList<ServerConfig> servers, ServerConfig? log, LogSource? source, bool force = false)
    {
        if (_state == LinkState.Connected && _link is { Connected: false }) { _retryAt = default; Set(LinkState.Failed, "연결이 끊겼습니다. 다시 접속합니다"); }
        if (_state == LinkState.Idle || _state == LinkState.Failed && DateTime.UtcNow >= _retryAt) await ConnectAsync();
        if (force && _polling) _again = true;
        if (Shell is not { } shell || _polling || !force && DateTime.UtcNow - _polledAt < TimeSpan.FromSeconds(5)) return null;
        _polling = true;
        var generation = _generation;
        try
        {
            var (views, text) = await Task.Run(() =>
            {
                var seen = RemoteServers.Inspect(shell, servers);
                return (seen, log is null ? null : RemoteServers.ReadLog(shell, log, servers.Zip(seen).FirstOrDefault(p => p.First.Id == log.Id).Second, source));
            });
            if (generation != _generation) return null;
            Views = servers.Zip(views).ToDictionary(p => p.First.Id, p => p.Second);
            return text;
        }
        catch (Exception e) when (generation == _generation)
        {
            _link?.Dispose();
            _retryAt = DateTime.UtcNow.AddSeconds(5);
            Set(LinkState.Failed, $"서버 상태를 읽지 못했습니다: {e.Message}");
            return null;
        }
        catch (Exception) { return null; }
        finally { _polling = false; _polledAt = _again ? default : DateTime.UtcNow; _again = false; }
    }
}

public sealed class HostForm : Observable
{
    public string? Id { get; init; }
    public bool Existing => Id is not null;
    public string Title => Existing ? "연결 편집" : "서버 연결 추가";
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public string Port { get; set; } = "22";
    public string User { get; set; } = "";
    public bool SavePassword { get; set; } = true;
    public bool SudoUsesLogin { get; set; }
    public string? HostKey { get; set; }
    public bool HasKey => HostKey is not null;
    public string PasswordHint => Existing ? "비워 두면 바꾸지 않습니다" : "";
    public string Error { get; private set; } = "";
    public void Fail(string error) { Error = error; Raise(nameof(Error)); }
    public void ForgetKey() { HostKey = null; RaiseAll(); }
}
