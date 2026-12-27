#if DEBUG
using System.Diagnostics;
using DevTray.Core;

namespace DevTray;

/// <summary>SSH 서버 없이 화면을 시험할 때 쓴다. DEVTRAY_FAKE_SSH=bash.exe 경로, DEVTRAY_FAKE_HOME=홈 폴더(/c/... 형식). 비밀번호는 login-pw.</summary>
sealed class FakeLink : IRemoteLink
{
    public static string? Bash => Environment.GetEnvironmentVariable("DEVTRAY_FAKE_SSH");
    static readonly string Home = Environment.GetEnvironmentVariable("DEVTRAY_FAKE_HOME") ?? "";
    public bool Connected => true;

    public static FakeLink Connect(HostConfig host, string password)
    {
        const string key = "ssh-ed25519 SHA256:FAKE";
        if (host.HostKey != key) throw new HostKeyException(key, host.HostKey is not null);
        return password == "login-pw" ? new() : throw new LoginException();
    }

    public (int Code, string Output) Run(string script, string? input = null, int timeoutSeconds = 30)
    {
        var psi = new ProcessStartInfo(Bash!) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"export HOME={RemoteServers.Quote(Home)} PATH={RemoteServers.Quote(Home)}/bin:/usr/bin:$PATH; exec sh -c {RemoteServers.Quote(script)}");
        using var p = Process.Start(psi)!;
        if (input is not null) p.StandardInput.Write(input + "\n");
        p.StandardInput.Close();
        var (o, e) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        p.WaitForExit(timeoutSeconds * 1000);
        return (p.ExitCode, o.Result + e.Result);
    }

    public void Dispose() { }
}
#endif
