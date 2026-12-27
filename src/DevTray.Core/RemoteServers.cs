using System.Text;
using System.Text.RegularExpressions;

namespace DevTray.Core;

public enum ServerAction { Start, Stop, Restart }
public enum SudoState { Ok, NeedsPassword, WrongPassword }

/// <param name="Step">sudo 비밀번호를 받은 뒤 이어서 실행할 단계.</param>
public sealed record ActionResult(int Code, string Output, SudoState Sudo = SudoState.Ok, int Step = 0, bool NoLinger = false)
{
    public bool Ok => Code == 0 && Sudo == SudoState.Ok;
}

/// <summary>
/// 원격 리눅스 서버를 다루는 셸 스크립트. '명령 하나'는 systemd 사용자 서비스로 띄워 SSH가 끊겨도 계속 돌게 한다.
/// </summary>
public static partial class RemoteServers
{
    const int ActionSeconds = 100;
    const string Prologue = """
        export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}"
        SH=$(command -v bash || command -v sh)

        """;

    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    static string Folder(string folder) => folder is "" or "~" ? "\"$HOME\"" : folder.StartsWith("~/") ? "\"$HOME\"/" + Quote(folder[2..]) : Quote(folder);
    static string Unit(ServerConfig s) => s.Kind == ServerKind.Systemd ? s.Command : $"devtray-{s.Id}.service";
    static string Systemctl(ServerConfig s) => s is { Kind: ServerKind.Systemd, Sudo: true } ? "systemctl" : "systemctl --user";

    /// <summary>실행할 명령. 화면에 보여주는 것과 같다.</summary>
    public static List<(string Command, bool Sudo)> Steps(ServerConfig s, ServerAction action)
    {
        var verb = action.ToString().ToLowerInvariant();
        if (s is { Kind: ServerKind.Actions, Actions: { } a })
            return action switch
            {
                ServerAction.Start => [(a.Start, a.SudoStart)],
                ServerAction.Stop => [(a.Stop, a.SudoStop)],
                _ => a.Restart != "" ? [(a.Restart, a.SudoRestart)] : [(a.Stop, a.SudoStop), (a.Start, a.SudoStart)],
            };
        if (s.Kind == ServerKind.Systemd) return [($"{Systemctl(s)} {verb} {Quote(s.Command)}", s.Sudo)];
        return action switch
        {
            ServerAction.Start => [(s.Command, false)],
            ServerAction.Stop => [($"systemctl --user stop {Unit(s)}", false)],
            _ => [($"systemctl --user stop {Unit(s)}", false), (s.Command, false)],
        };
    }

    public static bool NeedsSudo(ServerConfig s, ServerAction action) => Steps(s, action).Any(x => x.Sudo);
    public static string Preview(ServerConfig s, ServerAction action) => string.Join("\n", Steps(s, action).Select(x => (x.Sudo ? "sudo " : "") + x.Command));

    /// <param name="sudoPassword">null이면 비밀번호 없이 허용된 명령인지 먼저 시도한다.</param>
    public static ActionResult Run(IRemoteShell shell, ServerConfig s, ServerAction action, string? sudoPassword = null, int from = 0)
    {
        var steps = Steps(s, action);
        var output = new StringBuilder();
        var noLinger = false;
        for (var i = from; i < steps.Count; i++)
        {
            var (command, sudo) = steps[i];
            var launch = s.Kind == ServerKind.Command && (action == ServerAction.Start || action == ServerAction.Restart && i == 1);
            var withPassword = sudo && sudoPassword is not null;
            var line = sudo ? (withPassword ? "LC_MESSAGES=C sudo -k -S -p '' " : "LC_MESSAGES=C sudo -n ") + command : command;
            var (code, text) = shell.Run(launch ? LaunchScript(s) : ActionScript(s, line, withPassword), withPassword ? sudoPassword : null, ActionSeconds + 10);
            if (launch && text.Contains("@no-linger")) (noLinger, text) = (true, text.Replace("@no-linger\n", ""));
            output.Append(text);
            if (sudo && code != 0)
            {
                // sudo가 명령을 실행하기 전에 멈춘 경우라 같은 단계를 다시 실행해도 된다.
                if (!withPassword && PasswordRequired().IsMatch(text)) return new(code, output.ToString(), SudoState.NeedsPassword, i);
                if (withPassword && PasswordRejected().IsMatch(text)) return new(code, output.ToString(), SudoState.WrongPassword, i);
            }
            if (code is 124 or 137) output.Append($"\n{ActionSeconds}초 안에 끝나지 않아 멈췄습니다: {command}\n");
            if (code != 0) return new(code, output.ToString(), Step: i);
        }
        return new(0, output.ToString(), NoLinger: noLinger);
    }

    [GeneratedRegex(@"^sudo[^:\n]*: .*(password|authentication) is required", RegexOptions.Multiline)] private static partial Regex PasswordRequired();
    [GeneratedRegex(@"^sudo[^:\n]*: .*(incorrect password|incorrect authentication|no password was provided|authentication failed|maximum \d+)|^Sorry, try again", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex PasswordRejected();

    // 스크립트가 띄운 서버가 출력을 물려받으면 SSH 채널이 닫히지 않으므로 파일로 받는다.
    static string ActionScript(ServerConfig s, string command, bool keepInput) => Prologue + $"""
        o=$(mktemp) || exit 1
        timeout -k 5 {ActionSeconds} "$SH" -lc {Quote($"cd {Folder(s.Folder)} || exit 1\n{command}")} >"$o" 2>&1{(keepInput ? "" : " </dev/null")}
        rc=$?
        tail -c 60000 "$o"
        rm -f "$o"
        exit $rc
        """;

    // 명령은 파일로 넘겨 systemd가 $와 %를 바꾸지 않게 한다.
    static string LaunchScript(ServerConfig s) => Prologue + $"""
        if ! command -v systemd-run >/dev/null; then echo '이 서버에는 systemd가 없습니다. 등록 방식을 동작별 명령으로 바꿔 주세요.'; exit 1; fi
        cd {Folder(s.Folder)} || exit 1
        umask 077
        d="$HOME/.cache/devtray"
        mkdir -p "$d" || exit 1
        printf '%s\n' {Quote($"exec >\"$HOME/.cache/devtray/{s.Id}.log\" 2>&1\nexport PYTHONUNBUFFERED=1 NO_COLOR=1\numask 022\n{s.Command}")} >"$d/{s.Id}.sh" || exit 1
        systemctl --user reset-failed {Unit(s)} 2>/dev/null
        loginctl enable-linger >/dev/null 2>&1
        systemd-run --user --quiet --unit={Unit(s)} -p WorkingDirectory="$PWD" -- "$SH" -l "$d/{s.Id}.sh" 2>&1 || exit 1
        [ "$(loginctl show-user "$(id -un)" -p Linger 2>/dev/null)" = Linger=yes ] || echo @no-linger
        """;

    /// <summary>한 번의 SSH 명령으로 모든 서버의 상태를 읽는다.</summary>
    public static List<ServerView> Inspect(IRemoteShell shell, IReadOnlyList<ServerConfig> servers)
    {
        if (servers.Count == 0) return [];
        var sb = new StringBuilder(Prologue);
        sb.Append("""
            L=" $( (ss -ltnH 2>/dev/null || netstat -ltn 2>/dev/null) | awk '{print $4}' | sed 's/.*://' | tr '\n' ' ') "

            """);
        for (var i = 0; i < servers.Count; i++)
        {
            var s = servers[i];
            sb.Append($"echo '@@{i}'\n");
            if (s.Port is { } port) sb.Append($"case \"$L\" in *' {port} '*) echo port=1;; esac\n");
            if (s.Kind != ServerKind.Actions) sb.Append($"{Systemctl(s)} show {Quote(Unit(s))} -p LoadState -p ActiveState -p ExecMainStatus 2>&1\n");
            else if (s.Port is null)
                sb.Append($"timeout -k 2 5 \"$SH\" -lc {Quote($"cd {Folder(s.Folder)} || exit 1\n{(s.Actions!.SudoStatus ? "LC_MESSAGES=C sudo -n " : "")}{s.Actions.Status}")} >/dev/null 2>&1 </dev/null; echo rc=$?\n");
        }
        var (_, text) = shell.Run(sb.ToString());
        var parts = Regex.Split(text.Replace("\r", ""), @"^@@(\d+)\n", RegexOptions.Multiline);
        var views = servers.Select(_ => new ServerView(new(ServerStatus.Stopped), [], null, "확인 불가")).ToList();
        for (var k = 1; k + 1 < parts.Length; k += 2) if (int.Parse(parts[k]) is var i && i < servers.Count) views[i] = Parse(servers[i], parts[k + 1]);
        return views;
    }

    static ServerView Parse(ServerConfig s, string text)
    {
        var v = text.Split('\n').Select(l => l.Split('=', 2)).Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[1]);
        var listening = v.ContainsKey("port");
        IReadOnlyList<int> ports = listening ? [s.Port!.Value] : [];
        ServerView View(ServerStatus status, int exit = 0, string? note = null) => new(new(status, ExitCode: exit), ports, null, note);
        if (s.Kind == ServerKind.Actions)
            return View(s.Port is not null ? listening ? ServerStatus.Running : ServerStatus.Stopped : v.GetValueOrDefault("rc") == "0" ? ServerStatus.Running : ServerStatus.Stopped);
        if (!v.TryGetValue("ActiveState", out var active)) return View(ServerStatus.Stopped, note: "확인 불가");
        if (s.Kind == ServerKind.Systemd && v.GetValueOrDefault("LoadState") == "not-found") return View(ServerStatus.Stopped, note: "서비스 없음");
        return active switch
        {
            "active" or "activating" or "reloading" => View(ServerStatus.Running),
            "deactivating" => View(ServerStatus.Running, note: "중지하는 중"),
            "failed" => View(ServerStatus.Exited, int.TryParse(v.GetValueOrDefault("ExecMainStatus"), out var code) && code != 0 ? code : 1),
            _ => View(ServerStatus.Stopped, note: s.Kind == ServerKind.Command && listening ? "포트 사용 중" : null),
        };
    }

    /// <summary>로그의 마지막 부분. 볼 로그가 등록되지 않았으면 null.</summary>
    public static string? ReadLog(IRemoteShell shell, ServerConfig s)
    {
        var log = s.Actions?.Log ?? "";
        if (s.Kind == ServerKind.Actions && log == "") return null;
        var read = s.Kind switch
        {
            ServerKind.Command => $"tail -n 300 \"$HOME/.cache/devtray/{s.Id}.log\" 2>/dev/null",
            ServerKind.Systemd => $"journalctl {(s.Sudo ? "" : "--user ")}-u {Quote(s.Command)} -n 300 --no-pager 2>&1",
            _ => $"cd {Folder(s.Folder)} || exit 1\nif [ -f {Folder(log)} ]; then tail -n 300 {Folder(log)} 2>&1; else timeout -k 2 5 \"$SH\" -lc {Quote(log)} 2>&1 | tail -n 300; fi",
        };
        return ServerManager.StripAnsi(shell.Run(Prologue + "(\n" + read + "\n) | tail -c 100000").Output.Replace("\r", ""));
    }
}
