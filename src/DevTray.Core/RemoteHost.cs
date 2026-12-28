using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace DevTray.Core;

/// <param name="HostKey">사용자가 확인한 서버 지문. 아직 확인하지 않았으면 null.</param>
public sealed record HostConfig(string Id, string Name, string Address, int Port, string User, bool SavePassword, bool SudoUsesLogin, string? HostKey = null);

public interface IRemoteShell
{
    /// <summary>sh 스크립트를 실행한다. input은 명령줄에 남지 않도록 표준 입력으로만 보낸다.</summary>
    (int Code, string Output) Run(string script, string? input = null, int timeoutSeconds = 30);
}

/// <summary>처음 보는 서버이거나 지문이 바뀌었다. 비밀번호는 아직 보내지 않은 상태다.</summary>
public sealed class HostKeyException(string key, bool changed) : Exception("서버 지문을 확인해야 합니다.")
{
    public string Key => key;
    public bool Changed => changed;
}

public sealed class LoginException() : Exception("로그인하지 못했습니다. 계정과 비밀번호를 확인해 주세요.");

public interface IRemoteLink : IRemoteShell, IDisposable { bool Connected { get; } }

/// <summary>SSH 연결 하나를 유지한다.</summary>
public sealed class RemoteHost : IRemoteLink
{
    readonly SshClient _client;

    RemoteHost(SshClient client) => _client = client;
    public bool Connected => _client.IsConnected;

    public static RemoteHost Connect(HostConfig host, string password)
    {
        var interactive = new KeyboardInteractiveAuthenticationMethod(host.User);
        interactive.AuthenticationPrompt += (_, e) => { foreach (var p in e.Prompts) if (!p.IsEchoed) p.Response = password; };
        var info = new ConnectionInfo(host.Address, host.Port, host.User, new PasswordAuthenticationMethod(host.User, password), interactive)
            { Timeout = TimeSpan.FromSeconds(10) };
        var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
        HostKeyException? problem = null;
        client.HostKeyReceived += (_, e) =>
        {
            var key = $"{e.HostKeyName} SHA256:{e.FingerPrintSHA256}";
            e.CanTrust = key == host.HostKey;
            if (!e.CanTrust) problem = new(key, host.HostKey is not null);
        };
        try { client.Connect(); return new(client); }
        catch (Exception e)
        {
            client.Dispose();
            if (problem is not null) throw problem;
            if (e is SshAuthenticationException) throw new LoginException();
            throw;
        }
    }

    public (int Code, string Output) Run(string script, string? input = null, int timeoutSeconds = 30)
    {
        // 솔루션 로그에는 EUC-KR이 섞이기도 한다. Latin1(바이트 그대로)로 주고받고 줄마다 풀어 읽는다.
        var command = "sh -c " + RemoteServers.Quote(input is null ? "exec </dev/null\n" + script : script);
        using var c = _client.CreateCommand(Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(command)), Encoding.Latin1);
        c.CommandTimeout = TimeSpan.FromSeconds(timeoutSeconds);
        var running = c.BeginExecute();
        if (input is not null)
            using (var stdin = c.CreateInputStream()) stdin.Write(Encoding.UTF8.GetBytes(input + "\n"));
        c.EndExecute(running);
        return (c.ExitStatus ?? -1, ServerManager.DecodeText(Encoding.Latin1.GetBytes(c.Result + c.Error)));
    }

    public void Dispose() => _client.Dispose();
}
