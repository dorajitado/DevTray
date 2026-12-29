using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DevTray.Core;
using Microsoft.Win32;

if (args is ["listen", var depth, ..])
{
    // 테스트용 프로세스: 자식을 하나 만들고 포트를 연 뒤 대기한다.
    if (depth == "1") Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "listen 0") { UseShellExecute = false });
    var l = new TcpListener(IPAddress.Loopback, args.Length > 2 ? int.Parse(args[2]) : 0);
    l.Start();
    Thread.Sleep(60000);
    return 0;
}

if (args is ["print"])
{
    Console.OpenStandardOutput().Write([.. "\u001b[32m유니코드\u001b[0m\n"u8, 0xC7, 0xD1, 0xB1, 0xDB, (byte)'\n']); // 둘째 줄은 CP949 "한글"
    Console.Error.WriteLine("stderr-line");
    return 0;
}
if (args is ["stdin"]) { Console.In.ReadToEnd(); Console.WriteLine("stdin-ended"); return 0; }

if (args is ["linux", var account]) return LinuxTests.Run(account, Environment.GetEnvironmentVariable("DEVTRAY_CI_PASSWORD")!);

var failed = 0;
var only = args is ["only", var part] ? part : null;
void Test(string name, Action body)
{
    if (only is not null && !name.Contains(only)) return;
    try { body(); Console.WriteLine($"PASS {name}"); }
    catch (Exception e) { failed++; Console.WriteLine($"FAIL {name}: {e.Message}"); }
}
void Eq<T>(T want, T got) { if (!Equals(want, got)) throw new Exception($"expected <{want}>, got <{got}>"); }
void SeqEq<T>(IEnumerable<T> want, IEnumerable<T> got) => Eq(string.Join("|", want), string.Join("|", got));
void Throws<T>(Action a) where T : Exception
{
    try { a(); } catch (T) { return; }
    throw new Exception($"{typeof(T).Name} expected");
}

var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["HOME1"] = @"C:\Windows", ["NEST"] = "%HOME1%" };

Test("split keeps quoted semicolon, drops empty", () => SeqEq([@"C:\a", "\"C:\\b;c\"", "D:\\"], PathList.Split("C:\\a;;\"C:\\b;c\";D:\\;")));
Test("split keeps unclosed quote", () => SeqEq(["C:\\a", "\"C:\\b;C:\\c"], PathList.Split("C:\\a;\"C:\\b;C:\\c")));
Test("split empty", () => Eq(0, PathList.Split("").Count));
Test("normalize", () =>
{
    Eq(PathList.Normalize(@"C:\Windows", vars), PathList.Normalize("\"%nest%/\"", vars));
    Eq("C:", PathList.Normalize(@"c:\", vars));
});
Test("analyze", () => SeqEq(
    [PathIssue.None, PathIssue.Duplicate, PathIssue.Missing, PathIssue.UnknownVariable, PathIssue.NotChecked, PathIssue.InSystemPath, PathIssue.None],
    PathList.Analyze([@"C:\Windows", @"%HOME1%\", @"C:\no-such-dir-devtray", @"%NOPE%\bin", @"\\server\share", @"C:\Windows\System32", @"C:\"], vars, [@"c:\windows\system32\"])));
Test("diff", () =>
{
    var d = PathList.Diff(["a", "b", "c"], ["c", "a", "x"]);
    SeqEq(["b"], d.Removed); SeqEq(["x"], d.Added); Eq(true, d.Reordered);
    Eq(false, PathList.Diff(["a", "b", "c"], ["a", "c"]).Reordered);
    SeqEq(["a"], PathList.Diff(["a", "b", "a"], ["a", "b"]).Removed);
});
Test("port ranges", () =>
{
    Eq(true, PortRanges.TryParse(PortRanges.Default, out var r)); Eq(true, r.Contains(3000)); Eq(false, r.Contains(135));
    foreach (var bad in new[] { "", "a", "10-5", "0", "70000", "1-2-3", "-5" }) Eq(false, PortRanges.TryParse(bad, out _));
});

var root = $@"Software\DevTrayTest-{Guid.NewGuid():N}";
var dir = Path.Combine(Path.GetTempPath(), $"devtray-test-{Guid.NewGuid():N}");
try
{
    var reg = new EnvRegistry(root);
    var store = new BackupStore(dir);
    var svc = new EnvService(reg, store, w => MachineWrite.Decode(w.Encode()).Apply(reg));
    const string original = @"%USERPROFILE%\bin;C:\a";
    Test("save preserves raw value and kind", () =>
    {
        reg.Set(EnvTarget.User, "Path", original, RegistryValueKind.ExpandString);
        svc.Save(EnvTarget.User, "Path", original, @"C:\a;%USERPROFILE%\bin");
        Eq(new EnvValue("Path", @"C:\a;%USERPROFILE%\bin", RegistryValueKind.ExpandString), reg.Get(EnvTarget.User, "Path")!);
        Eq(original, store.List()[0].Value);
    });
    Test("restore, and restore is undoable", () =>
    {
        svc.Restore(store.List()[0]);
        Eq(original, reg.Get(EnvTarget.User, "Path")!.Value);
        Eq(2, store.List().Count);
        svc.Restore(store.List()[0]);
        Eq(@"C:\a;%USERPROFILE%\bin", reg.Get(EnvTarget.User, "Path")!.Value);
    });
    Test("conflict is refused without backup", () =>
    {
        var n = store.List().Count;
        Throws<EnvConflictException>(() => svc.Save(EnvTarget.User, "Path", "stale", "x"));
        Eq(n, store.List().Count);
    });
    Test("create, delete, restore deleted", () =>
    {
        svc.Save(EnvTarget.User, "FOO", null, "1");
        Eq(RegistryValueKind.String, reg.Get(EnvTarget.User, "FOO")!.Kind);
        svc.Save(EnvTarget.User, "FOO", "1", null);
        Eq(null, reg.Get(EnvTarget.User, "FOO"));
        svc.Restore(store.List()[0]);
        Eq("1", reg.Get(EnvTarget.User, "FOO")!.Value);
    });
    Test("Path cannot be deleted, bad name refused", () =>
    {
        Throws<InvalidOperationException>(() => svc.Save(EnvTarget.User, "PATH", reg.Get(EnvTarget.User, "Path")!.Value, null));
        Throws<ArgumentException>(() => svc.Save(EnvTarget.User, "A=B", null, "1"));
    });
    Test("machine write goes through request and checks hash", () =>
    {
        svc.Save(EnvTarget.Machine, "BAR", null, "한글 값");
        Eq("한글 값", reg.Get(EnvTarget.Machine, "BAR")!.Value);
        Throws<EnvConflictException>(() => new MachineWrite("BAR", MachineWrite.Hash("old"), "x", RegistryValueKind.String).Apply(reg));
    });
    Test("cancelled elevation leaves no backup", () =>
    {
        var n = store.List().Count;
        var cancelled = new EnvService(reg, store, _ => throw new OperationCanceledException());
        Throws<OperationCanceledException>(() => cancelled.Save(EnvTarget.Machine, "BAR", "한글 값", "y"));
        Eq(n, store.List().Count);
    });
    Test("corrupt backup is skipped", () =>
    {
        var n = store.List().Count;
        File.WriteAllText(Path.Combine(dir, "bad.json"), "{");
        Eq(n, store.List().Count);
    });
}
finally
{
    Registry.CurrentUser.DeleteSubKeyTree(root, false);
    if (Directory.Exists(dir)) Directory.Delete(dir, true);
}

Test("scan finds own IPv4 and IPv6 listeners", () =>
{
    foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
    {
        var l = new TcpListener(ip, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        var e = PortScanner.Scan().Single(p => p.Port == port);
        l.Stop();
        Eq(Environment.ProcessId, e.Pid); Eq("DevTray", e.ProtectedReason);
        Eq(true, e.CommandLine?.Contains("DevTray.Tests"));
    }
});
Test("system processes are protected", () =>
{
    var scan = PortScanner.Scan();
    Eq(true, scan.Where(p => p.Pid == 4 || p.Name == "svchost.exe").All(p => p.ProtectedReason is not null));
    Throws<InvalidOperationException>(() => ProcessTools.KillTree(4, "System", 0));
});
Test("kill tree stops parent and child, refuses stale identity", () =>
{
    using var parent = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "listen 1") { UseShellExecute = false })!;
    try
    {
        PortEntry? e = null;
        List<ProcessNode> kids = [];
        for (var i = 0; i < 50; i++, Thread.Sleep(100))
        {
            e = PortScanner.Scan().FirstOrDefault(p => p.Pid == parent.Id);
            if (e is not null && (kids = ProcessTools.Descendants(e.Pid, e.Created)).Any(k => k.Name == "DevTray.Tests.exe")) break;
        }
        if (e is null) throw new Exception("listener not found");
        Throws<InvalidOperationException>(() => ProcessTools.KillTree(e.Pid, e.Name, e.Created - 1));
        Eq(false, parent.HasExited);
        Eq(true, ProcessTools.KillTree(e.Pid, e.Name, e.Created) >= 2);
        Eq(true, parent.WaitForExit(3000));
        Eq(false, ProcessTools.Snapshot().Any(p => p.Pid == kids.First(k => k.Name == "DevTray.Tests.exe").Pid && p.Name == "DevTray.Tests.exe"));
    }
    finally { if (!parent.HasExited) parent.Kill(true); }
});

var serverDir = Path.Combine(Path.GetTempPath(), $"devtray servers {Guid.NewGuid():N}");
var me = $"\"{Environment.ProcessPath}\"";
ServerConfig Server(string id, string command, int? port = null) => new(id, "p", id, command, Path.GetTempPath(), port);
void Until(Func<bool> done, string what)
{
    for (var i = 0; i < 80; i++, Thread.Sleep(100)) if (done()) return;
    throw new Exception("timeout: " + what);
}
try
{
    using var m = new ServerManager(serverDir);
    Test("server: quoted chained command, log decoding, exit code", () =>
    {
        var s = Server("a", $"{me} print && echo \"x & y\" && exit 3");
        m.Start(s);
        Until(() => m.GetState("a").Status == ServerStatus.Exited, "exit");
        Eq(3, m.GetState("a").ExitCode);
        var lines = m.ReadLog("a").Split('\n').Select(l => l.Trim()).ToList();
        foreach (var want in new[] { "유니코드", "한글", "stderr-line", "\"x & y\"" }) if (!lines.Contains(want)) throw new Exception($"missing {want}: {string.Join("|", lines)}");
    });
    Test("server: stdin stays open", () =>
    {
        m.Start(Server("in", $"{me} stdin"));
        Thread.Sleep(1500);
        Eq(ServerStatus.Running, m.GetState("in").Status); Eq("", m.ReadLog("in"));
        m.Stop("in");
    });
    Test("server: survives manager, reattaches, stops whole tree", () =>
    {
        List<ProcessNode> tree = [];
        using (var first = new ServerManager(Path.Combine(serverDir, "re")))
        {
            first.Save(Server("s", $"{me} listen 1"));
            first.Start(first.Servers[0]);
            var st = first.GetState("s");
            Until(() => (tree = ProcessTools.Descendants(st.Pid, st.Created)).Count(p => p.Name == "DevTray.Tests.exe") == 2, "tree");
        }
        using var second = new ServerManager(Path.Combine(serverDir, "re"));
        Eq(ServerStatus.Running, second.GetState("s").Status);
        Throws<InvalidOperationException>(() => second.Delete("s"));
        second.Stop("s");
        Eq(ServerStatus.Stopped, second.GetState("s").Status);
        Until(() => !ProcessTools.Snapshot().Any(p => tree.Any(t => t.Pid == p.Pid && t.Name == p.Name)), "tree stopped");
    });
    Test("server: detects and stops server started outside", () =>
    {
        var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        var home = Path.Combine(serverDir, "my app"); Directory.CreateDirectory(home);
        var s = Server("x", "x", port) with { Folder = home };
        Eq(false, m.Inspect([s])[0].Running);
        using var outside = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"listen 1 {port}") { UseShellExecute = false, WorkingDirectory = home })!;
        try
        {
            Until(() => m.Inspect([s])[0].Running, "detect by working folder");
            var v = m.Inspect([s])[0];
            Eq(false, v.Owned); Eq(outside.Id, v.External!.Listener.Pid); Eq(outside.Id, v.External.Root!.Pid);
            // 다른 폴더로 등록한 서버라면 실행 중이 아니라 포트 충돌이다.
            var other = m.Inspect([s with { Folder = home + " 2" }])[0];
            Eq(false, other.Running); Eq(false, other.External!.IsServer);
            m.Stop(s with { Folder = home + " 2" });
            Eq(false, outside.HasExited);
            m.Stop(s);
            Eq(true, outside.WaitForExit(3000));
            Eq(false, m.Inspect([s])[0].Running);
        }
        finally { if (!outside.HasExited) outside.Kill(true); }
    });
    Test("server: port conflict and validation", () =>
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        Eq(Environment.ProcessId, ServerManager.PortConflict(Server("c", "x", port))!.Pid);
        l.Stop();
        Eq(null, ServerManager.PortConflict(Server("c", "x", port)));
        Throws<ArgumentException>(() => m.Save(Server("c", "x", 70000)));
        Throws<ArgumentException>(() => m.Save(Server("c", "a\nb")));
        Throws<ArgumentException>(() => m.Save(Server("c", "x") with { Folder = @"C:\no-such-devtray" }));
    });
}
finally { if (Directory.Exists(serverDir)) Directory.Delete(serverDir, true); }

Test("server: local script actions", () =>
{
    var dir = Directory.CreateTempSubdirectory("devtray act ").FullName;
    try
    {
        File.WriteAllText(Path.Combine(dir, "app.cmd"), "@if %1==status (if exist on (exit 0) else exit 1)\r\n@if %1==start echo x>on\r\n@if %1==stop del on\r\n@echo did %1\r\n");
        using var m = new ServerManager(Path.Combine(dir, "data"));
        var s = new ServerConfig("s", "p", "s", "", dir, null, null, ServerKind.Actions, new("app.cmd start", "app.cmd stop", Status: "app.cmd status"));
        m.Save(s);
        Eq(false, m.Inspect([s])[0].Running);
        Eq(true, m.Run(s, ServerAction.Start).Ok); Eq(true, m.ReadLog(s).Contains("did start")); Eq(true, m.Inspect([s])[0].Running);
        Eq(true, m.Run(s, ServerAction.Restart).Ok); Eq(true, m.Inspect([s])[0].Running);
        Eq(true, m.Run(s, ServerAction.Stop).Ok); Eq(false, m.Inspect([s])[0].Running);
        Eq(5, m.Run(s with { Actions = new("exit 5", "x") }, ServerAction.Start).Code);
    }
    finally { Directory.Delete(dir, true); }
});
RemoteTests.Run(Test);
StorageTests.Run(Test);
Test("process label finds script", () =>
{
    string? S(string line) => ProcessLabel.Script(ProcessLabel.Split(line));
    Eq(@"D:\a b\generate.py", S(@"C:\py\python.exe -u ""D:\a b\generate.py"" ""[{\""image\"": 1}]"""));
    Eq("uvicorn", S("python -X utf8 -m uvicorn main:app"));
    Eq(null, S("python -c \"print(1)\"")); Eq(null, S("python")); Eq(null, S(""));
    Eq("server.js", S("node --require x server.js --port 1"));
    Eq(new ProcessLabel("gen.py", @"D:\p"), ProcessLabel.For(0, "python3.11.exe", null, @"python3.11.exe D:\p\gen.py"));
    Eq("x.exe", ProcessLabel.For(0, "x.exe", null, "x.exe a.py").Title);
});
Test("vram alert fires once per crossing", () =>
{
    var a = new VramAlert();
    var t = new DateTime(2026, 1, 1);
    SeqEq([false, true, false, false, false, false, true], new[] { (80.0, 0), (91, 1), (95, 2), (88, 3), (91, 4), (80, 5), (92, 20) }
        .Select(x => a.ShouldNotify(x.Item1, 90, t.AddMinutes(x.Item2))));
    a.ShouldNotify(50, 90, t.AddMinutes(21));
    Eq(false, a.ShouldNotify(95, 90, t.AddMinutes(22)));
});
using (var gpu = new GpuSampler())
{
    if (!gpu.Available) Console.WriteLine("SKIP gpu: NVIDIA GPU 없음");
    else Test("gpu: matches nvidia-smi", () =>
    {
        using var smi = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total,memory.used,temperature.gpu,power.limit --format=csv,noheader,nounits") { RedirectStandardOutput = true })!;
        var want = smi.StandardOutput.ReadLine()!.Split(',', StringSplitOptions.TrimEntries);
        var got = gpu.Read(null).Gpus[0];
        Eq(want[0], got.Name); Eq(ulong.Parse(want[1]), got.TotalBytes >> 20);
        if (Math.Abs((long)(got.UsedBytes >> 20) - long.Parse(want[2])) > 300) throw new Exception($"used {got.UsedBytes >> 20} vs {want[2]}");
        if (Math.Abs(got.Temperature!.Value - double.Parse(want[3], System.Globalization.CultureInfo.InvariantCulture)) > 5) throw new Exception("temperature");
        Eq(Math.Round(double.Parse(want[4], System.Globalization.CultureInfo.InvariantCulture)), Math.Round(got.WattLimit!.Value));
        var list = gpu.Read(0).Processes!;
        if (list.Count == 0 || list.Any(p => p.Bytes > (long)got.TotalBytes)) throw new Exception("process list");
        if (list.Where(p => p.Name == "dwm.exe").Any(p => p.ProtectedReason is null)) throw new Exception("dwm not protected");
        Console.WriteLine("  " + string.Join(", ", list.Take(4).Select(p => $"{p.Name} {p.Bytes >> 20}MB")) + $" / used {got.UsedBytes >> 20}MB");
    });
}

using (var windows = new GpuSampler(useNvml: false))
using (var nvml = new GpuSampler())
{
    var n = nvml.Available ? nvml.Read(0) : default;
    if (n.Gpus is not [{ Temperature: not null }, ..] || !windows.Available) Console.WriteLine("SKIP gpu: 비교할 NVIDIA GPU 없음");
    else Test("gpu: windows counters agree with nvml", () =>
    {
        windows.Read(null);
        Thread.Sleep(1000);
        var w = windows.Read(0);
        var (a, b) = (w.Gpus[0], n.Gpus[0]);
        Console.WriteLine($"  windows {a.UsedBytes >> 20}/{a.TotalBytes >> 20}MB {a.LoadPercent}% | nvml {b.UsedBytes >> 20}/{b.TotalBytes >> 20}MB {b.LoadPercent}%");
        Eq(b.Name, a.Name); Eq(false, a.Shared); Eq(null, a.Temperature); Eq(true, a.LoadPercent is >= 0 and <= 100);
        if (Math.Abs((double)a.TotalBytes - b.TotalBytes) > 512 << 20) throw new Exception("total");
        if (Math.Abs((double)a.UsedBytes - b.UsedBytes) > 700 << 20) throw new Exception("used");
        Eq(true, w.Processes!.Count > 0);
    });
    Eq(true, new GpuAdapter("Intel(R) Arc(TM) 140V GPU", "x", 128 << 20, 16UL << 30).UsesSharedMemory);
    Eq(false, new GpuAdapter("Intel(R) Arc(TM) A750 Graphics", "x", 8UL << 30, 16UL << 30).UsesSharedMemory);
}

Console.WriteLine(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
return failed == 0 ? 0 : 1;
