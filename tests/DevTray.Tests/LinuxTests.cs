using DevTray.Core;

/// <summary>실제 리눅스에 SSH로 접속해 확인한다. GitHub Actions의 우분투에서 임시 계정으로만 실행한다.</summary>
static class LinuxTests
{
    public static int Run(string user, string password)
    {
        var failed = 0;
        void Test(string name, Action body)
        {
            try { body(); Console.WriteLine($"PASS linux: {name}"); }
            catch (Exception e)
            {
                failed++;
                var where = string.Join(" < ", (e.StackTrace ?? "").Split('\n').Select(l => l.Split(":line ")).Where(l => l.Length > 1).Select(l => l[1].Trim()));
                var text = $"{e.GetType().Name} (line {where}): {e.Message}";
                Console.WriteLine($"FAIL linux: {name}: {text}");
                // GitHub 실행 화면에 바로 보이는 주석으로도 남긴다.
                Console.WriteLine($"::error title={name.Replace(",", " /")}::{text.Replace("%", "%25").Replace("\r", "").Replace("\n", "%0A")}");
            }
        }
        void True(bool ok, object? detail) { if (!ok) throw new Exception($"{detail}"); }
        var host = new HostConfig("ci", "ci", "127.0.0.1", 22, user, false, false);
        try { RemoteHost.Connect(host, password).Dispose(); Console.WriteLine("FAIL linux: unknown host key accepted"); return 1; }
        catch (HostKeyException e) { host = host with { HostKey = e.Key }; Console.WriteLine($"PASS linux: fingerprint {e.Key}"); }
        Test("wrong password", () => { try { RemoteHost.Connect(host, password + "x").Dispose(); } catch (LoginException) { return; } throw new Exception("accepted"); });
        using var ssh = RemoteHost.Connect(host, password);
        void Sh(string script) { var r = ssh.Run(script); True(r.Code == 0, r.Output); }
        ServerView See(ServerConfig s) => RemoteServers.Inspect(ssh, [s])[0];
        ServerView Wait(ServerConfig s, Func<ServerView, bool> ok)
        {
            var v = See(s);
            for (var i = 0; i < 20 && !ok(v); i++) { Thread.Sleep(500); v = See(s); }
            True(ok(v), $"{v}\n{RemoteServers.ReadLog(ssh, s, v)}");
            return v;
        }
        void Do(ServerConfig s, ServerAction a, RemoteProcess? found = null, string? sudo = null)
        {
            var r = RemoteServers.Run(ssh, s, a, sudo, 0, found);
            True(r.Ok, $"{a}: {r.Code} {r.Sudo} {r.Output}");
        }
        bool PortFree(int port) => ssh.Run($"ss -ltn | grep -q ':{port} ' && exit 1; exit 0").Code == 0;

        Sh("""
            mkdir -p ~/app/sub && cd ~/app
            printf '#!/bin/sh\ncase $1 in start) nohup python3 -u -m http.server $2 >app.log 2>&1 & echo launched;; stop) pkill -u $(id -u) -f "http.server $2";; esac\n' >run.sh
            chmod +x run.sh
            """);
        var front = new ServerConfig("front", "", "front", "python3 -m http.server 8101", "~/app", 8101, "ci");
        var fork = new ServerConfig("fork", "", "fork", "./run.sh start 8102", "~/app", 8102, "ci");
        Test("Korean output in UTF-8 and EUC-KR", () =>
        {
            var r = ssh.Run("echo '한글 명령'; printf '\\307\\321\\261\\333\\n'; echo 오류 >&2; exit 4");
            True(r is { Code: 4, Output: "한글 명령\n한글\n오류\n" }, $"{r.Code} {r.Output}");
        });
        Test("foreground command", () =>
        {
            Do(front, ServerAction.Start); True(Wait(front, v => v.Running && v.Ports.Count == 1).Owned, "not owned");
            Sh("curl -s http://127.0.0.1:8101/ >/dev/null");
            Thread.Sleep(500); var log = RemoteServers.ReadLog(ssh, front, See(front))!; True(log.Contains("GET /"), log);
            Do(front, ServerAction.Restart); Wait(front, v => v.Owned && v.Ports.Count == 1);
            Do(front, ServerAction.Stop); Wait(front, v => !v.Running); True(PortFree(8101), "still listening");
        });
        Test("script that starts the server in background", () =>
        {
            Do(fork, ServerAction.Start); Wait(fork, v => v.Owned && v.Ports.Count == 1);
            Thread.Sleep(1500); True(See(fork).Owned, "lost after the script ended");
            Sh("curl -s http://127.0.0.1:8102/ >/dev/null");
            Thread.Sleep(500); var log = RemoteServers.ReadLog(ssh, fork, See(fork))!; True(log.Contains("launched") && log.Contains("GET /"), log);
            Do(fork, ServerAction.Stop); Wait(fork, v => !v.Running); True(PortFree(8102), "still listening");
        });
        Test("server started outside", () =>
        {
            Sh("cd ~/app && ./run.sh start 8102");
            var v = Wait(fork, x => x.Found is not null);
            True(v is { Running: true, Owned: false }, v);
            Sh("curl -s http://127.0.0.1:8102/ >/dev/null");
            Thread.Sleep(500); var log = RemoteServers.ReadLog(ssh, fork, v)!; True(log.Contains("GET /"), log);
            True(!See(fork with { Folder = "~/app/sub" }).Running, "matched another folder");
            True(RemoteServers.Run(ssh, fork, ServerAction.Start).Code == 98, "started on a used port");
            Do(fork, ServerAction.Restart, v.Found); v = Wait(fork, x => x.Owned && x.Ports.Count == 1);
            Do(fork, ServerAction.Stop); Wait(fork, x => !x.Running); True(PortFree(8102), "still listening");
        });
        Test("command that ends", () =>
        {
            Do(fork with { Command = "echo done" }, ServerAction.Start); Wait(fork, v => v.State is { Status: ServerStatus.Exited, ExitCode: 0 });
            Do(fork with { Command = "echo bad; exit 3" }, ServerAction.Start); var v = Wait(fork, x => x.State is { Status: ServerStatus.Exited, ExitCode: 3 });
            True(RemoteServers.ReadLog(ssh, fork, v)!.Contains("bad"), "no log");
        });
        Test("sudo password, system service and a port of another account", () =>
        {
            var root = new ServerConfig("root", "", "root", "devtray-ci.service", "", null, "ci", ServerKind.Systemd, Sudo: true);
            True(RemoteServers.Run(ssh, root, ServerAction.Start).Sudo == SudoState.NeedsPassword, "no password asked");
            True(RemoteServers.Run(ssh, root, ServerAction.Start, "wrong").Sudo == SudoState.WrongPassword, "wrong password not noticed");
            Do(root, ServerAction.Start, sudo: password); Wait(root, v => v.Running);
            var taken = Wait(front with { Port = 8103 }, v => v.Ports.Count == 1);
            True(taken is { Running: false, Found: null, Note: "포트 사용 중" }, taken);
            Do(root, ServerAction.Stop, sudo: password); Wait(root, v => !v.Running);
        });
        Test("start and stop scripts", () =>
        {
            var act = new ServerConfig("act", "", "act", "", "~/app", 8104, "ci", ServerKind.Actions, new("./run.sh start 8104", "./run.sh stop 8104", Log: "app.log"));
            Do(act, ServerAction.Start); Wait(act, v => v.Running); Do(act, ServerAction.Restart); Wait(act, v => v.Running);
            Do(act, ServerAction.Stop); Wait(act, v => !v.Running);
        });
        Test("several ports from one script, dated logs in another folder", () =>
        {
            Sh("""
                mkdir -p ~/sol/bin ~/sol/logs && cd ~/sol/bin
                printf '#!/bin/sh\ncd ../logs; for p in 8105 8106; do nohup python3 -u -m http.server $p >server-$(date +%%F).$p.log 2>&1 & done\n' >startup.sh
                printf '#!/bin/sh\npkill -u $(id -u) -f "http.server 810[56]"\n' >shutdown.sh
                chmod +x *.sh
                """);
            var sol = new ServerConfig("sol", "", "sol", "", "~/sol/bin", 8105, "ci", ServerKind.Actions, new("./startup.sh", "./shutdown.sh"), MorePorts: "8106", Logs: "../logs/server-*.8106.log");
            Do(sol, ServerAction.Start); Wait(sol, v => v.Ports.Count == 2);
            Sh("curl -s http://127.0.0.1:8106/ >/dev/null"); Thread.Sleep(500);
            var log = RemoteServers.ReadLog(ssh, sol)!; True(log.Contains("GET /"), log);
            log = RemoteServers.ReadLog(ssh, sol, See(sol), LogSource.Auto)!; True(log.Contains("[로그 파일]"), log);
            var found = RemoteServers.FindLogs(ssh, sol); True(found.Count == 2 && found.All(f => f.Contains("/sol/logs/server-")), string.Join(",", found));
            Sh("pkill -u $(id -u) -f '[h]ttp.server 8106'"); Wait(sol, v => v.Running && v.Ports.SequenceEqual([8105]));
            Do(sol, ServerAction.Stop); Wait(sol, v => !v.Running);
            True(RemoteServers.ReadLog(ssh, sol)!.Contains("GET /"), "log gone after stop");
        });
        Test("solution run by its own account", () =>
        {
            var own = new ServerConfig("own", "", "own", "", "/opt/sol", 8107, "ci", ServerKind.Actions, new("./start.sh", "./stop.sh"), Logs: "/opt/sol/private/app.log", RunAs: "solacct");
            Do(own, ServerAction.Start); Wait(own, v => v.Ports.Count == 1);
            var who = ssh.Run("ps -o user= -p $(pgrep -f 'http.server 8107' | head -n 1)").Output.Trim(); True(who == "solacct", who);
            Sh("curl -s http://127.0.0.1:8107/ >/dev/null"); Thread.Sleep(500);
            var log = RemoteServers.ReadLog(ssh, own)!; True(log.Contains("GET /"), log);
            True(RemoteServers.FindLogs(ssh, own).Contains("/opt/sol/private/app.log"), "log not found");
            log = RemoteServers.ReadLog(ssh, own with { RunAs = "" })!; True(log.Contains("권한"), log);
            log = RemoteServers.ReadLog(ssh, own with { RunAs = "", Logs = "/opt/sol/secret.log" })!; True(log.Contains("읽을 권한이 없습니다"), log);
            Do(own, ServerAction.Stop); Wait(own, v => !v.Running);
        });
        Console.WriteLine(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
        return failed;
    }
}
