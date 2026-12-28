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
        # /etc/environment나 su 때문에 다른 계정의 값이 들어와 있으면 systemctl --user가 거부된다.
        [ -n "$XDG_RUNTIME_DIR" ] && [ -O "$XDG_RUNTIME_DIR" ] || { export XDG_RUNTIME_DIR="/run/user/$(id -u)"; unset DBUS_SESSION_BUS_ADDRESS; }
        SH=$(command -v bash || command -v sh)

        """;

    // 포트를 쓰는 프로세스를 찾고 끄는 함수. 다른 계정의 프로세스는 PID가 보이지 않는다.
    const string Functions = """
        listeners() { ss -ltnp 2>/dev/null || netstat -ltnp 2>/dev/null; }
        owner() { listeners | awk -v p=":$1" 'substr($4, length($4) - length(p) + 1) == p' | grep -oE 'pid=[0-9]+|[0-9]+/' | head -n 1 | tr -dc 0-9; }
        # 상태 그룹 세션 터미널 시작시각
        stat() { sed 's/.*) //' "/proc/$1/stat" 2>/dev/null | awk '{print $1, $3, $4, $5, $20}'; }
        alive() { set -- "$2" $(stat "$1"); [ -n "$2" ] && [ "$2" != Z ] && [ "$6" = "$1" ]; }
        members() { for r in /sys/fs/cgroup /sys/fs/cgroup/systemd /sys/fs/cgroup/unified; do [ -n "$1" ] && cat "$r$1/cgroup.procs" 2>/dev/null; done | sort -un; }
        group() { systemctl --user show "$1" -p ControlGroup 2>/dev/null | sed -n 's/^ControlGroup=//p'; }
        # 로그 파일로 보이는 열린 파일: 표준 출력, 표준 오류, 그다음 *.log
        logof() {
          for f in "/proc/$1/fd/1" "/proc/$1/fd/2" /proc/$1/fd/*; do
            t=$(readlink "$f" 2>/dev/null) && [ -f "$t" ] && [ -r "$t" ] || continue
            case "$f:$t" in *"/.cache/devtray/"*) ;; */fd/1:*|*/fd/2:*|*.log) printf '%s\n' "$t"; return 0;; esac
          done
          return 1
        }
        openlogs() {
          for f in /proc/$1/fd/*; do
            t=$(readlink "$f" 2>/dev/null) && [ -f "$t" ] && [ -r "$t" ] || continue
            case "$f:$t" in *"/.cache/devtray/"*) ;; */fd/1:*|*/fd/2:*|*.log|*.out|*.txt|*.err) printf '%s\n' "$t";; esac
          done
        }
        # 등록한 폴더($2)에서 실행된 프로세스인지 함께 알려준다
        describe() {
          p=$(owner "$1"); [ -n "$p" ] && [ -r "/proc/$p/cmdline" ] || return 0
          c=$(tr '\000\n' '  ' <"/proc/$p/cmdline"); w=$(readlink "/proc/$p/cwd" 2>/dev/null)
          echo "pid=$p"; echo "started=$(stat "$p" | awk '{print $5}')"; echo "cmd=$c"; echo "cwd=$w"
          [ -n "$2" ] || return 0
          if [ "$2" = / ] || [ "$2" = "$(cd "$HOME" && pwd -P)" ]; then [ "$w" = "$2" ] && echo here=1; return 0; fi
          case "$w/" in "$2"/*) echo here=1; return 0;; esac
          case " $c" in *[\ =\"\']"$2"/*) echo here=1;; esac
        }
        # Ctrl+C처럼 같은 묶음을 함께 끈다. 사용자가 열어 둔 터미널의 셸은 남긴다.
        stopproc() {
          alive "$1" "$2" || return 0
          set -- "$1" "$2" $(stat "$1"); t="-$4"
          set -- "$1" "$2" "$4" "$5" $(stat "$4")
          if [ "$3" -le 1 ] || [ "$3" = "$(stat $$ | awk '{print $2}')" ] || { [ "$3" = "$4" ] && [ "$3" != "$1" ] && [ "${8:-0}" != 0 ]; }; then t=$1; fi
          kill -s TERM -- "$t" 2>&1 || return 1
          n=0; while alive "$1" "$2" && [ $n -lt 20 ]; do sleep 0.5; n=$((n+1)); done
          alive "$1" "$2" || return 0
          kill -s KILL -- "$t" 2>&1; sleep 0.5; ! alive "$1" "$2"
        }

        """;

    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    static string Folder(string folder) => folder is "" or "~" ? "\"$HOME\"" : folder.StartsWith("~/") ? "\"$HOME\"/" + Quote(folder[2..]) : Quote(folder);
    static string Unit(ServerConfig s) => s.Kind == ServerKind.Systemd ? s.Command : $"devtray-{s.Id}.service";
    static string Systemctl(ServerConfig s) => s is { Kind: ServerKind.Systemd, Sudo: true } ? "systemctl" : "systemctl --user";

    /// <summary>실행할 명령. 화면에 보여주는 것과 같다.</summary>
    public static List<(string Command, bool Sudo)> Steps(ServerConfig s, ServerAction action)
    {
        var verb = action.ToString().ToLowerInvariant();
        if (s is { Kind: ServerKind.Actions, RunAs: not "", Actions: { } own })
            return Steps(s with { RunAs = "", Actions = own with { SudoStart = true, SudoStop = true, SudoRestart = true } }, action);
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
    public static string Preview(ServerConfig s, ServerAction action) => string.Join("\n", Steps(s, action).Select(x => (x.Sudo ? s.RunAs != "" ? $"sudo -u {s.RunAs} " : "sudo " : "") + x.Command));

    /// <param name="found">함께 끌, DevTray가 켜지 않은 프로세스.</param>
    /// <param name="sudoPassword">null이면 비밀번호 없이 허용된 명령인지 먼저 시도한다.</param>
    public static ActionResult Run(IRemoteShell shell, ServerConfig s, ServerAction action, string? sudoPassword = null, int from = 0, RemoteProcess? found = null)
    {
        var steps = Steps(s, action);
        var output = new StringBuilder();
        var noLinger = false;
        for (var i = from; i < steps.Count; i++)
        {
            var (command, sudo) = steps[i];
            var launch = s.Kind == ServerKind.Command && (action == ServerAction.Start || action == ServerAction.Restart && i == 1);
            var withPassword = sudo && sudoPassword is not null;
            // 전용 계정으로 실행할 때는 그 계정의 로그인 환경(JAVA_HOME 등)과 폴더 권한을 쓴다.
            if (s.RunAs != "") command = $"-H -u {s.RunAs} -- $(command -v bash || command -v sh) -lc {Quote($"cd {Folder(s.Folder)} || exit 1\n{command}")}";
            var line = sudo ? (withPassword ? "LC_MESSAGES=C sudo -k -S -p '' " : "LC_MESSAGES=C sudo -n ") + command : command;
            var (code, text) = shell.Run(launch ? LaunchScript(s) : s.Kind == ServerKind.Command ? StopScript(s, found) : ActionScript(s, line, withPassword), withPassword ? sudoPassword : null, ActionSeconds + 10);
            if (launch && text.Contains("@no-linger")) (noLinger, text) = (true, text.Replace("@no-linger\n", ""));
            output.Append(text);
            if (sudo && code != 0)
            {
                // sudo가 명령을 실행하기 전에 멈춘 경우라 같은 단계를 다시 실행해도 된다.
                if (!withPassword && PasswordRequired().IsMatch(text)) return new(code, output.ToString(), SudoState.NeedsPassword, i);
                if (withPassword && PasswordRejected().IsMatch(text)) return new(code, output.ToString(), SudoState.WrongPassword, i);
            }
            if (code is 124 or 137) output.Append($"\n{ActionSeconds}초 안에 끝나지 않아 멈췄습니다: {steps[i].Command}\n");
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
        timeout -k 5 {ActionSeconds} "$SH" -lc {Quote((s.RunAs != "" ? "" : $"cd {Folder(s.Folder)} || exit 1\n") + command)} >"$o" 2>&1{(keepInput ? "" : " </dev/null")}
        rc=$?
        tail -c 60000 "$o"
        rm -f "$o"
        exit $rc
        """;

    // 명령은 파일로 넘겨 systemd가 $와 %를 바꾸지 않게 한다.
    static string StopScript(ServerConfig s, RemoteProcess? found) => Prologue + Functions + $"""
        systemctl --user stop {Unit(s)} 2>&1; rc=$?
        [ $rc = 5 ] && rc=0
        {(found is null ? "exit $rc" : $"stopproc {found.Pid} {Quote(found.Started)}")}
        """;

    const string PrintFourth = "{print $4}";

    // --remain-after-exit: 명령이 서버를 백그라운드로 띄우고 끝나도 systemd가 그 서버를 끄지 않고 계속 묶어 둔다.
    static string LaunchScript(ServerConfig s) => Prologue + Functions + $"""
        if ! command -v systemd-run >/dev/null; then echo '이 서버에는 systemd가 없습니다. 등록 방식을 동작별 명령으로 바꿔 주세요.'; exit 1; fi
        cd {Folder(s.Folder)} || exit 1
        umask 077
        d="$HOME/.cache/devtray"
        mkdir -p "$d" || exit 1
        printf '%s\n' {Quote($"exec >\"$HOME/.cache/devtray/{s.Id}.log\" 2>&1\nexport PYTHONUNBUFFERED=1 NO_COLOR=1\numask 022\n{s.Command}")} >"$d/{s.Id}.sh" || exit 1
        systemctl --user stop {Unit(s)} 2>/dev/null
        systemctl --user reset-failed {Unit(s)} 2>/dev/null
        for q in {string.Join(' ', s.AllPorts)}; do
          if listeners | awk '{PrintFourth}' | grep -q ":$q\$"; then echo "$q 포트를 이미 다른 프로세스가 쓰고 있어 시작하지 않았습니다."; describe "$q" '' | sed -n 's/^cmd=//p'; exit 98; fi
        done
        loginctl enable-linger >/dev/null 2>&1
        systemd-run --user --quiet --remain-after-exit --unit={Unit(s)} -p WorkingDirectory="$PWD" -- "$SH" -l "$d/{s.Id}.sh" 2>&1 || exit 1
        [ "$(loginctl show-user "$(id -un)" -p Linger 2>/dev/null)" = Linger=yes ] || echo @no-linger
        """;

    /// <summary>한 번의 SSH 명령으로 모든 서버의 상태를 읽는다.</summary>
    public static List<ServerView> Inspect(IRemoteShell shell, IReadOnlyList<ServerConfig> servers)
    {
        if (servers.Count == 0) return [];
        var sb = new StringBuilder(Prologue + Functions);
        sb.Append("""
            L=" $(listeners | awk '{print $4}' | sed 's/.*://' | tr '\n' ' ') "

            """);
        for (var i = 0; i < servers.Count; i++)
        {
            var s = servers[i];
            sb.Append($"echo '@@{i}'\n");
            foreach (var port in s.AllPorts) sb.Append($"case \"$L\" in *' {port} '*) echo open={port};; esac\n");
            if (s.Kind != ServerKind.Actions)
                sb.Append($"{Systemctl(s)} show {Quote(Unit(s))} -p LoadState -p ActiveState -p SubState -p ExecMainStatus 2>&1\n");
            if (s.Kind == ServerKind.Command)
            {
                sb.Append($"[ -n \"$(members \"$(group {Unit(s)})\")\" ] && echo alive=1\n");
                if (s.Port is not null) sb.Append($"for q in {string.Join(' ', s.AllPorts)}; do case \"$L\" in *\" $q \"*) describe \"$q\" \"$(cd {Folder(s.Folder)} 2>/dev/null && pwd -P)\"; break;; esac; done\n");
            }
            else if (s.Kind == ServerKind.Actions && s.Port is null)
                sb.Append((s.RunAs == "" ? "" : $"sudo -n -u {s.RunAs} true 2>/dev/null || echo nosudo=1\n") + $"timeout -k 2 5 {(s.RunAs == "" ? "" : $"sudo -n -H -u {s.RunAs} -- ")}\"$SH\" -lc {Quote($"cd {Folder(s.Folder)} || exit 1\n{(s.Actions!.SudoStatus ? "LC_MESSAGES=C sudo -n " : "")}{s.Actions.Status}")} >/dev/null 2>&1 </dev/null; echo rc=$?\n");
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
        IReadOnlyList<int> ports = text.Split('\n').Where(l => l.StartsWith("open=")).Select(l => int.Parse(l[5..])).ToList();
        var listening = ports.Count > 0;
        ServerView View(ServerStatus status, int exit = 0, string? note = null) => new(new(status, ExitCode: exit), ports, null, note);
        if (s.Kind == ServerKind.Actions && s.Port is null && v.ContainsKey("nosudo")) return View(ServerStatus.Stopped, note: "확인 불가");
        if (s.Kind == ServerKind.Actions)
            return View(s.Port is not null ? listening ? ServerStatus.Running : ServerStatus.Stopped : v.GetValueOrDefault("rc") == "0" ? ServerStatus.Running : ServerStatus.Stopped);
        if (!v.TryGetValue("ActiveState", out var active)) return View(ServerStatus.Stopped, note: "확인 불가");
        if (s.Kind == ServerKind.Systemd && v.GetValueOrDefault("LoadState") == "not-found") return View(ServerStatus.Stopped, note: "서비스 없음");
        if (s.Kind == ServerKind.Command && !(active is "active" or "activating" or "deactivating" && (v.GetValueOrDefault("SubState") != "exited" || v.ContainsKey("alive"))))
        {
            // DevTray가 띄운 작업은 끝났다. 같은 포트를 쓰는 프로세스가 있으면 그것을 보여준다.
            var found = int.TryParse(v.GetValueOrDefault("pid"), out var pid)
                ? new RemoteProcess(pid, v.GetValueOrDefault("started", ""), v.GetValueOrDefault("cmd", "").Trim(), v.GetValueOrDefault("cwd", ""), v.ContainsKey("here")) : null;
            if (listening) return new(new(ServerStatus.Stopped), ports, null, found is { IsServer: true } ? "실행 중 (밖에서 켬)" : "포트 사용 중", found);
            if (active == "active") return View(ServerStatus.Exited);
        }
        return active switch
        {
            "active" or "activating" or "reloading" => View(ServerStatus.Running),
            "deactivating" => View(ServerStatus.Running, note: "중지하는 중"),
            "failed" => View(ServerStatus.Exited, int.TryParse(v.GetValueOrDefault("ExecMainStatus"), out var code) && code != 0 ? code : 1),
            _ => View(ServerStatus.Stopped),
        };
    }

    /// <summary>로그의 마지막 부분. 볼 로그를 찾지 못했으면 null.</summary>
    /// <param name="source">null이면 등록한 첫 로그. 없으면 자동으로 찾는다.</param>
    public static string? ReadLog(IRemoteShell shell, ServerConfig s, ServerView? view = null, LogSource? source = null)
    {
        source ??= s.LogSources.FirstOrDefault() ?? LogSource.Auto;
        var read = source.Path != "" ? FileLog(s, source.Path) : s.Kind switch
        {
            ServerKind.Command => CommandLog(s, view),
            ServerKind.Systemd => $"journalctl {(s.Sudo ? "" : "--user ")}-u {Quote(s.Command)} -n 300 --no-pager 2>&1",
            _ => s.Port is null ? "" : $"pids=\"{Owners(s)}\"\n{FindOpen}{ShowFound}",
        };
        if (read == "") return null;
        var text = ServerManager.StripAnsi(shell.Run(AsAccount(s, "(\n" + read + "\n) | tail -c 100000")).Output.Replace("\r", ""));
        return source.Path == "" && s.Kind == ServerKind.Actions && text.Trim() == "" ? null : text;
    }

    /// <summary>서버가 열어 둔 파일과 등록한 폴더 주변의 최근 로그 파일. 새로 쓴 것부터 나온다.</summary>
    public static List<string> FindLogs(IRemoteShell shell, ServerConfig s)
    {
        var folder = s.Kind == ServerKind.Systemd ? "" : $"""
            d=$(cd {Folder(s.Folder)} 2>/dev/null && pwd -P)
            # 스크립트는 bin에, 로그는 그 옆 logs에 있는 경우가 많다.
            case $d in */bin|*/sbin|*/script|*/scripts) d=$(dirname "$d");; esac
            [ -n "$d" ] && [ "$d" != / ] && timeout -k 1 8 find "$d" -maxdepth 4 \( -name node_modules -o -name .git -o -name .cache \) -prune -o -type f \( -name '*.log' -o -name '*.out' -o -name '*.log.20*' \) ! -name '*.gz' -mtime -30 -print 2>/dev/null | head -n 500 | while IFS= read -r f; do [ -r "$f" ] && printf '%s\n' "$f"; done >"$t"

            """;
        var script = $"""
            t=$(mktemp) || exit 1
            {folder}for p in {Owners(s)} {(s.Kind == ServerKind.Actions ? "" : $"$(members \"$({Systemctl(s)} show {Quote(Unit(s))} -p ControlGroup 2>/dev/null | sed -n 's/^ControlGroup=//p')\")")}; do openlogs "$p"; done | sort -u
            echo @@
            [ -s "$t" ] && tr '\n' '\000' <"$t" | xargs -0 ls -td -- 2>/dev/null | head -n 20
            rm -f "$t"
            """;
        return shell.Run(AsAccount(s, script)).Output.Replace("\r", "").Split('\n').Where(l => l.StartsWith('/')).Distinct().Take(20).ToList();
    }

    /// <summary>전용 계정을 비밀번호 없이 쓸 수 있으면 그 계정으로, 아니면 접속한 계정으로 읽는다.</summary>
    static string AsAccount(ServerConfig s, string script)
    {
        var body = Prologue + Functions + script;
        return s.RunAs == "" ? body : $"if sudo -n -u {s.RunAs} true 2>/dev/null; then sudo -n -H -u {s.RunAs} -- sh -c {Quote(body)}; else\n{body}\nfi";
    }

    static string Owners(ServerConfig s) => string.Join(' ', s.AllPorts.Select(p => $"$(owner {p})"));

    /// <summary>* 와 ? 만 셸이 풀게 하고 나머지는 글자 그대로 넘긴다.</summary>
    static string Glob(string path) => (path.StartsWith("~/") ? "\"$HOME\"/" : "") + Regex.Replace(path.StartsWith("~/") ? path[2..] : path, @"[^*?]+", m => Quote(m.Value));

    static string FileLog(ServerConfig s, string path)
    {
        var glob = path.AsSpan().IndexOfAny('*', '?') >= 0;
        return $"""
            {(s.Kind == ServerKind.Systemd ? "" : $"cd {Folder(s.Folder)} 2>/dev/null")}
            f={(glob ? $"$(ls -td -- {Glob(path)} 2>/dev/null | head -n 1)" : Folder(path))}
            if [ -f "$f" ] && [ ! -r "$f" ]; then echo "읽을 권한이 없습니다: $f"
            elif [ -f "$f" ]; then {(glob ? "echo \"[로그 파일] $f\"; " : "")}tail -n 300 "$f" 2>&1
            else {(path.Any(char.IsWhiteSpace) ? $"timeout -k 2 5 \"$SH\" -lc {Quote(path)} 2>&1 | tail -n 300" : $"echo {Quote($"파일을 찾지 못했거나 폴더를 볼 권한이 없습니다: {path}")}")}
            fi
            """;
    }

    const string FindOpen = "l=''; for p in $pids; do l=$(logof \"$p\") && break; done\n";
    const string ShowFound = "[ -z \"$l\" ] || { echo \"[로그 파일] $l\"; tail -n 300 \"$l\"; }";

    /// <summary>DevTray가 받은 출력에 더해, 서버가 따로 쓰는 로그 파일이 있으면 그 내용도 보여준다.</summary>
    static string CommandLog(ServerConfig s, ServerView? view)
    {
        var own = $"tail -n 300 \"$HOME/.cache/devtray/{s.Id}.log\" 2>/dev/null\n";
        if (view?.Found is { } found)
            return $"echo {Quote($"[DevTray 밖에서 켠 프로세스] PID {found.Pid} · {found.Folder}\n{found.CommandLine}")}\npids={found.Pid}\n{FindOpen}"
                + "if [ -n \"$l\" ]; then echo \"[로그 파일] $l\"; tail -n 300 \"$l\"; else echo '로그 파일을 찾지 못했습니다. 재시작하면 DevTray가 직접 켜고 로그도 보여줍니다.'; fi";
        if (view is { Running: false, Ports.Count: > 0 })
            return own + $"echo '{view.Ports[0]} 포트를 다른 계정(root 등)이나 Docker가 쓰고 있어 어떤 프로세스인지 볼 수 없습니다. 이 서버라면 등록 방식을 동작별 명령이나 systemd 서비스로 바꿔 주세요.'";
        // 포트를 연 프로세스를 먼저 보되, DevTray가 띄운 것만 본다.
        return own + $"m=$(members \"$(group {Unit(s)})\")\npids=''; for p in {Owners(s)}; do case \" $(echo $m) \" in *\" $p \"*) pids=\"$pids $p\";; esac; done\npids=\"$pids $m\"\n{FindOpen}{ShowFound}";
    }
}
