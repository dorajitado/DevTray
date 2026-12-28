using System.Diagnostics;
using DevTray.Core;

/// <summary>SSH 대신 Git Bash에서 원격 스크립트를 실행한다. sudo, systemctl 등은 흉내만 내는 스크립트다.</summary>
sealed class BashShell : IRemoteShell
{
    public static readonly string Exe = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(p => p != "")
        .SelectMany(p => new[] { Path.Combine(p, "bash.exe"), Path.Combine(p, "..", "bin", "bash.exe") })
        .FirstOrDefault(p => File.Exists(p) && !p.Contains("System32", StringComparison.OrdinalIgnoreCase) && !p.Contains("WindowsApps")) ?? "";
    public readonly string Home = Directory.CreateTempSubdirectory("devtray remote ").FullName;
    public string UnixHome => "/" + char.ToLower(Home[0]) + Home[2..].Replace('\\', '/');

    public BashShell()
    {
        void Fake(string name, string body) => File.WriteAllText(Path.Combine(Home, "bin", name), "#!/bin/bash\n" + body.Replace("\r", "") + "\n");
        Directory.CreateDirectory(Path.Combine(Home, "bin"));
        File.WriteAllText(Path.Combine(Home, ".bash_profile"), "export PATH=\"$HOME/bin:$PATH\"\n");
        Fake("ss", "[ -f \"$HOME/ports\" ] && while read p i; do echo \"LISTEN 0 128 0.0.0.0:$p 0.0.0.0:* ${i:+users:((\\\"x\\\",pid=$i,fd=3))}\"; done <\"$HOME/ports\"; exit 0");
        Fake("loginctl", "[ \"$1\" = show-user ] && echo Linger=no; exit 0");
        Fake("journalctl", "echo \"journal $*\"");
        Fake("sudo", """
            if [ "$1" = -n ]; then shift; [ -f "$HOME/nopass" ] || { echo 'sudo: a password is required' >&2; exit 1; }
            else shift 4; read -r pw; [ "$pw" = "s3cret '\$x" ] || { echo 'Sorry, try again.' >&2; echo 'sudo: no password was provided' >&2; echo 'sudo: 1 incorrect password attempt' >&2; exit 1; }; fi
            who=root
            while :; do case $1 in -H) shift;; -u) who=$2; shift 2;; --) shift; break;; *) break;; esac; done
            [ "$1" = true ] || [ "$1" = sh ] || echo "$who: $*" >>"$HOME/sudo.log"
            "$@"
            """);
        Fake("systemctl", """
            scope=system; [ "$1" = --user ] && { scope=user; shift; }
            f="$HOME/$scope-$2"
            case $1 in
              start|restart) echo active >"$f";;
              stop) [ -f "$f.pid" ] && kill "$(cat "$f.pid")" 2>/dev/null; echo inactive >"$f";;
              show) if [ -f "$f" ]; then echo LoadState=loaded; echo "ActiveState=$(cat "$f")"; echo ExecMainStatus=3; else echo LoadState=not-found; echo ActiveState=inactive; echo ExecMainStatus=0; fi;;
            esac
            """);
        Fake("systemd-run", """
            while [ "$1" != -- ]; do case $1 in --unit=*) u=${1#--unit=};; WorkingDirectory=*) cd "${1#*=}";; esac; shift; done; shift
            echo active >"$HOME/user-$u"
            "$@" >/dev/null 2>&1 </dev/null &
            echo $! >"$HOME/user-$u.pid"
            """);
    }

    public (int Code, string Output) Run(string script, string? input = null, int timeoutSeconds = 30)
    {
        var psi = new ProcessStartInfo(Exe) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardInputEncoding = new System.Text.UTF8Encoding(false) };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("export HOME=" + RemoteServers.Quote(UnixHome) + " PATH=" + RemoteServers.Quote(UnixHome) + "/bin:/usr/bin:$PATH; exec sh -c " + RemoteServers.Quote(script));
        using var p = Process.Start(psi)!;
        if (input is not null) p.StandardInput.Write(input + "\n");
        p.StandardInput.Close();
        var (o, e) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        if (!p.WaitForExit(timeoutSeconds * 1000)) { p.Kill(true); throw new TimeoutException(); }
        return (p.ExitCode, o.Result + e.Result);
    }
}

static class RemoteTests
{
    public static void Run(Action<string, Action> test)
    {
        void Eq<T>(T want, T got) { if (!EqualityComparer<T>.Default.Equals(want, got)) throw new Exception($"want {want}, got {got}"); }
        void Has(string text, string part) { if (!text.Contains(part)) throw new Exception($"missing '{part}' in: {text}"); }
        var id = "devtray-test-" + Guid.NewGuid().ToString("N");
        test("remote: credential store round trip", () =>
        {
            try
            {
                Eq(null, Credentials.Read(id));
                Credentials.Save(id, "u", "pä스 word"); Eq("pä스 word", Credentials.Read(id));
                Credentials.Save(id, "u", "second"); Eq("second", Credentials.Read(id));
            }
            finally { Credentials.Delete(id); }
            Eq(null, Credentials.Read(id)); Credentials.Delete(id);
        });
        test("remote: config round trip keeps old entries, no password on disk", () =>
        {
            var dir = Directory.CreateTempSubdirectory("devtray cfg ").FullName;
            try
            {
                File.WriteAllText(Path.Combine(dir, "servers.json"), """[{"Id":"old","Project":"p","Name":"n","Command":"c","Folder":"C:\\","Port":80}]""");
                using var m = new ServerManager(dir);
                Eq(ServerKind.Command, m.Servers[0].Kind); Eq(null, m.Servers[0].Host);
                m.SaveHost(new("h", "dev", "10.0.0.1", 22, "deploy", true, false));
                var act = new ServerConfig("a", "", "app", "", "~/app", 9000, "h", ServerKind.Actions, new("./app.sh start", "./app.sh stop", SudoStart: true));
                m.Save(act);
                using (var again = new ServerManager(dir)) { Eq(act, again.Servers[1]); Eq("deploy", again.Hosts[0].User); }
                void Bad(ServerConfig s) { try { m.Save(s); } catch (ArgumentException) { return; } throw new Exception("accepted " + s); }
                var more = act with { Id = "b", MorePorts = "9001,9002", Logs = "logs/a.log\n접속 로그 = /x/y_*.log", RunAs = "tomcat" };
                m.Save(more);
                using (var again = new ServerManager(dir)) { Eq(more, again.Servers[2]); Eq("9000,9001,9002", string.Join(",", again.Servers[2].AllPorts)); }
                Eq("a.log|logs/a.log;접속 로그|/x/y_*.log", string.Join(";", more.LogSources.Select(l => l.Name + "|" + l.Path)));
                Eq("docker logs --since=1h x", LogSource.Parse("docker logs --since=1h x")[0].Path);
                Eq("/l/2026/app-*.log", LogSource.FollowDates("/l/2026/app-2026-12-28.log")); Eq("/l/s_*.log", LogSource.FollowDates("/l/s_20261228.log")); Eq("/l/app.log", LogSource.FollowDates("/l/app.log"));
                Bad(more with { MorePorts = "70000" }); Bad(more with { RunAs = "a b" }); Bad(more with { RunAs = "-x" });
                m.Delete("b");
                Bad(act with { Port = null });
                Bad(act with { Actions = act.Actions! with { Start = "a && b" } });
                Bad(act with { Actions = act.Actions! with { Start = "sudo a" } });
                Bad(act with { Kind = ServerKind.Systemd, Command = "a;reboot" });
                Bad(act with { Kind = ServerKind.Systemd, Command = "--root=/x" });
                m.DeleteHost("h"); Eq(1, m.Servers.Count);
            }
            finally { Directory.Delete(dir, true); }
        });
        if (!File.Exists(BashShell.Exe)) { Console.WriteLine("SKIP remote scripts: Git Bash 없음"); return; }
        var sh = new BashShell();
        try
        {
            string At(string f) => Path.Combine(sh.Home, f);
            Directory.CreateDirectory(At("my app's"));
            File.WriteAllText(At("my app's/app.sh"), """
                #!/bin/bash
                case $1 in
                  start) echo 9000 >"$HOME/ports"; sleep 25 & echo "started 한글";;
                  stop) rm -f "$HOME/ports"; echo stopped;;
                  status) [ -f "$HOME/ports" ];;
                  *) echo bad; exit 7;;
                esac
                """.Replace("\r", ""));
            var app = new ServerConfig("app", "", "app", "", "~/my app's", 9000, "h", ServerKind.Actions, new("./app.sh start", "./app.sh stop", Status: "./app.sh status", Log: "app log.txt"));
            var cmd = new ServerConfig("one", "", "one", "echo \"cwd=$(basename \"$PWD\") '$HOME' 100% ${NOPE:-dflt}\"; sleep 20", "~/my app's", 8000, "h");
            var unit = new ServerConfig("ng", "", "nginx", "nginx.service", "", null, "h", ServerKind.Systemd, Sudo: true);
            ServerView See(ServerConfig s) => RemoteServers.Inspect(sh, [s])[0];
            const string pw = "s3cret '$x";
            test("remote: script actions, daemon does not block, port and status", () =>
            {
                Eq(false, See(app).Running);
                var t = Stopwatch.StartNew();
                var r = RemoteServers.Run(sh, app, ServerAction.Start);
                if (!r.Ok) throw new Exception(r.Output); Has(r.Output, "started 한글");
                if (t.Elapsed.TotalSeconds > 15) throw new Exception("blocked by daemon");
                Eq(true, See(app).Running); Eq(9000, See(app).Ports[0]); Eq(true, See(app with { Port = null }).Running);
                Eq(false, See(app with { Port = 900 }).Running);
                Eq(true, RemoteServers.Run(sh, app, ServerAction.Restart).Ok); Eq(true, See(app).Running);
                Eq(true, RemoteServers.Run(sh, app, ServerAction.Stop).Ok); Eq(false, See(app).Running); Eq(false, See(app with { Port = null }).Running);
                Eq(7, RemoteServers.Run(sh, app with { Actions = app.Actions! with { Start = "./app.sh nope" } }, ServerAction.Start).Code);
                File.WriteAllText(At("my app's/app log.txt"), "\u001b[31mline\u001b[0m\n"); Eq("line", RemoteServers.ReadLog(sh, app)!.Trim());
                Has(RemoteServers.ReadLog(sh, app with { Actions = app.Actions! with { Log = "echo from-command" } })!, "from-command");
            });
            test("remote: single command as user service", () =>
            {
                Eq(ServerStatus.Stopped, See(cmd).State.Status);
                var r = RemoteServers.Run(sh, cmd, ServerAction.Start);
                if (!r.Ok) throw new Exception(r.Output); Eq(true, r.NoLinger); Eq("", r.Output.Trim());
                Eq(true, See(cmd).Running);
                var log = "";
                for (var i = 0; i < 20 && log == ""; i++) { Thread.Sleep(300); log = RemoteServers.ReadLog(sh, cmd)!.Trim(); }
                Eq($"cwd=my app's '{sh.UnixHome}' 100% dflt", log);
                Eq(true, RemoteServers.Run(sh, cmd, ServerAction.Stop).Ok); Eq(false, See(cmd).Running);
                File.WriteAllText(At("user-devtray-one.service"), "failed\n"); Eq(new ServerState(ServerStatus.Exited, ExitCode: 3), See(cmd).State);
                Eq(false, RemoteServers.Run(sh, cmd with { Folder = "/no/such" }, ServerAction.Start).Ok);
            });
            test("remote: server started outside is matched by folder, shows its log file and stops as a group", () =>
            {
                File.WriteAllText(At("my app's/bg.sh"), "echo \"8000 $$\" >\"$HOME/ports\"\necho from-own-file\nsleep 40\necho never\n");
                var (code, text) = sh.Run($"cd ~/\"my app's\" && (set -m; sh ./bg.sh >srv.out 2>&1 </dev/null &); sleep 1.5; cat ~/ports");
                Eq(0, code);
                var v = See(cmd);
                if (v.Found is not { } f) throw new Exception("not found: " + text);
                Eq(true, f.IsServer); Eq(true, v.Running); Eq(false, v.Owned); Has(f.CommandLine, "bg.sh");
                Has(RemoteServers.ReadLog(sh, cmd, v)!, "from-own-file");
                Eq(false, See(cmd with { Folder = "~/bin" }).Running); Eq(f.Pid, See(cmd with { Folder = "~/bin" }).Found!.Pid);
                Eq(98, RemoteServers.Run(sh, cmd, ServerAction.Start).Code);
                Eq(true, RemoteServers.Run(sh, cmd, ServerAction.Stop, found: f with { Started = "1" }).Ok); Eq(f.Pid, See(cmd).Found!.Pid);
                var r = RemoteServers.Run(sh, cmd, ServerAction.Stop, found: f); if (!r.Ok) throw new Exception(r.Output);
                if (sh.Run($"kill -0 {f.Pid} 2>/dev/null").Code == 0) throw new Exception("still alive");
                File.WriteAllText(At("ports"), "8000\n");
                v = See(cmd); Eq("포트 사용 중", v.Note); Eq(null, v.Found); Has(RemoteServers.ReadLog(sh, cmd, v)!, "Docker");
                File.Delete(At("ports"));
            });
            test("remote: sudo asks only when needed, resumes at step, password stays off command line", () =>
            {
                Eq("서비스 없음", See(unit).Note);
                var r = RemoteServers.Run(sh, unit, ServerAction.Restart);
                Eq(SudoState.NeedsPassword, r.Sudo); Eq(false, File.Exists(At("sudo.log")));
                Eq(SudoState.WrongPassword, RemoteServers.Run(sh, unit, ServerAction.Restart, "nope").Sudo);
                if (!(r = RemoteServers.Run(sh, unit, ServerAction.Restart, pw)).Ok) throw new Exception(r.Output);
                Eq(true, See(unit).Running); Eq("root: systemctl restart nginx.service", File.ReadAllText(At("sudo.log")).Trim());
                File.Delete(At("sudo.log")); File.WriteAllText(At("nopass"), "");
                Eq(true, RemoteServers.Run(sh, unit, ServerAction.Stop).Ok); Eq(false, See(unit).Running);
                File.Delete(At("nopass"));
                var half = app with { Actions = new("./app.sh start", "./app.sh stop", SudoStart: true) };
                r = RemoteServers.Run(sh, half, ServerAction.Restart); Eq(SudoState.NeedsPassword, r.Sudo); Eq(1, r.Step);
                Eq(true, RemoteServers.Run(sh, half, ServerAction.Restart, pw, r.Step).Ok); Eq(true, See(half).Running);
                Eq("./app.sh stop\nsudo ./app.sh start", RemoteServers.Preview(half, ServerAction.Restart));
                Has(RemoteServers.ReadLog(sh, unit)!, "journal -u nginx.service");
            });
            test("remote: several ports, some open", () =>
            {
                var many = app with { MorePorts = "9001,9002" };
                File.WriteAllText(At("ports"), "9000\n9002\n");
                Eq("9000,9002", string.Join(",", See(many).Ports)); Eq(true, See(many).Running);
                Eq(98, RemoteServers.Run(sh, cmd with { MorePorts = "9002" }, ServerAction.Start).Code);
                File.Delete(At("ports")); Eq(false, See(many).Running); Eq(0, See(many).Ports.Count);
            });
            test("remote: log locations, dated files, commands and search", () =>
            {
                Directory.CreateDirectory(At("sol/bin")); Directory.CreateDirectory(At("sol/my logs"));
                File.WriteAllText(At("sol/my logs/app-2026-12-27.log"), "older\n"); File.SetLastWriteTime(At("sol/my logs/app-2026-12-27.log"), DateTime.Now.AddDays(-1));
                File.WriteAllText(At("sol/my logs/app-2026-12-28.log"), "newer\n");
                File.WriteAllBytes(At("sol/my logs/euc.log"), [0xC7, 0xD1, 0xB1, 0xDB, 10]);
                var sol = cmd with { Folder = "~/sol/bin", Logs = "../my logs/app-*.log" };
                string Read(string path) => RemoteServers.ReadLog(sh, sol, null, new("x", path))!;
                Has(RemoteServers.ReadLog(sh, sol)!, "newer"); Has(Read("~/sol/my logs/app-*.log"), "app-2026-12-28.log"); Eq("older", Read("../my logs/app-2026-12-27.log").Trim());
                Has(Read("echo cmd-$((1+1))"), "cmd-2"); Has(Read("../none.log"), "찾지 못했"); Has(Read("../none-*.log"), "찾지 못했");
                var found = RemoteServers.FindLogs(sh, sol);
                Eq(3, found.Count); if (!found.Any(f => f.EndsWith("/sol/my logs/app-2026-12-28.log"))) throw new Exception(string.Join("\n", found));
            });
            test("remote: run as another account", () =>
            {
                File.Delete(At("sudo.log"));
                var own = app with { RunAs = "tomcat" };
                Eq("sudo -u tomcat ./app.sh stop\nsudo -u tomcat ./app.sh start", RemoteServers.Preview(own, ServerAction.Restart));
                Eq(SudoState.NeedsPassword, RemoteServers.Run(sh, own, ServerAction.Start).Sudo);
                Eq("확인 불가", See(own with { Port = null }).Note);
                var r = RemoteServers.Run(sh, own, ServerAction.Start, pw); if (!r.Ok) throw new Exception(r.Output);
                Has(File.ReadAllText(At("sudo.log")), "tomcat: "); Eq(true, See(own).Running);
                File.WriteAllText(At("nopass"), ""); Eq(true, See(own with { Port = null }).Running); Has(RemoteServers.ReadLog(sh, own)!, "line");
                r = RemoteServers.Run(sh, own, ServerAction.Stop); if (!r.Ok) throw new Exception(r.Output);
                Eq(false, See(own).Running); File.Delete(At("nopass")); File.Delete(At("sudo.log"));
            });
            test("remote: many servers in one call stay separate", () =>
            {
                File.Delete(At("system-nginx.service")); Eq(true, RemoteServers.Run(sh, app, ServerAction.Start).Ok);
                var v = RemoteServers.Inspect(sh, [app, unit, cmd, app with { Port = 1 }]);
                Eq("True,False,False,False", string.Join(",", v.Select(x => x.Running)));
            });
        }
        finally { try { Directory.Delete(sh.Home, true); } catch (IOException) { } }
    }
}
