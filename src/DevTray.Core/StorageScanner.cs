using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DevTray.Core;

public enum StorageKind { Model, OllamaModel, Venv, NodeModules, UnityLibrary, Cache }

/// <param name="Path">Ollama 모델이면 ollama에 넘길 이름.</param>
/// <param name="Changed">안에 있는 파일 중 가장 최근에 바뀐 때.</param>
public sealed record StorageItem(StorageKind Kind, string Title, string Path, long Bytes, DateTime Changed);

/// <summary>AI와 개발 도구가 만든 큰 폴더 중 다시 받거나 만들 수 있는 것을 찾는다. 읽기만 한다.</summary>
public sealed class StorageScanner(long minBytes = 50L << 20, long minWeight = 200L << 20)
{
    static readonly HashSet<string> Weights = new(StringComparer.OrdinalIgnoreCase) { ".safetensors", ".ckpt", ".gguf", ".pt", ".pth", ".onnx" };
    static readonly HashSet<string> Shelves = new(StringComparer.OrdinalIgnoreCase)
        { "weights", "models", "checkpoints", "ckpts", "loras", "vae", "unet", "clip", "controlnet", "diffusion_models", "text_encoders" };
    static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
        { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information", "Recovery", "AppData", ".git", "WindowsApps" };
    static readonly string[] Sources = [".py", ".cs", ".ts", ".js", ".cpp", ".c", ".ipynb"];
    static readonly string[] Locks = ["package-lock.json", "yarn.lock", "pnpm-lock.yaml", "bun.lock", "bun.lockb"];
    static readonly EnumerationOptions Deep = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
    static readonly EnumerationOptions Flat = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
    readonly Dictionary<string, StorageItem> _items = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

    public static List<string> DefaultRoots() => DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).Select(d => d.RootDirectory.FullName).ToList();

    public List<StorageItem> Scan(IEnumerable<string> roots, bool includeCaches = true, CancellationToken cancel = default)
    {
        var tops = roots.Select(Path.GetFullPath).ToList();
        if (includeCaches) AddCaches();
        // 첫 두 단계만 나눠 맡겨도 드라이브 하나를 고르게 훑는다.
        var jobs = tops.SelectMany(r => Children(r, r)).ToList();
        foreach (var r in tops) Visit(r, r, false, cancel);
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancel }, j => Visit(j.Dir, j.Root, true, cancel));
        return _items.Values.Where(i => i.Bytes >= minBytes).OrderByDescending(i => i.Bytes).ToList();
    }

    static IEnumerable<(string Dir, string Root)> Children(string dir, string root) =>
        Directory.EnumerateDirectories(dir, "*", Flat).Where(d => !Skipped.Contains(Path.GetFileName(d))).Select(d => (d, root));

    void Visit(string dir, string root, bool deep, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (_known.Contains(dir)) return;
        var name = Path.GetFileName(dir);
        var parent = Path.GetDirectoryName(dir) ?? "";
        // 홈 폴더의 .vscode, .ollama 등은 도구가 직접 관리하는 폴더라 알려진 캐시만 본다.
        if (name.StartsWith('.') && parent.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)) return;
        if (File.Exists(Path.Combine(dir, "pyvenv.cfg"))) { Add(StorageKind.Venv, Path.GetFileName(parent), dir); return; }
        if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
        {
            // 잠금 파일이 없으면 똑같이 다시 설치할 수 없거나 프로그램에 딸려 온 것이라 다루지 않는다.
            if (Locks.Any(l => File.Exists(Path.Combine(parent, l)))) Add(StorageKind.NodeModules, Path.GetFileName(parent), dir);
            return;
        }
        if (name == "Library" && Directory.Exists(Path.Combine(parent, "Assets")) && Directory.Exists(Path.Combine(parent, "ProjectSettings")))
        { Add(StorageKind.UnityLibrary, Path.GetFileName(parent), dir); return; }
        if (name.StartsWith("models--")) { Add(StorageKind.Model, name[8..].Replace("--", "/"), dir); return; }
        // Electron 앱처럼 설치된 프로그램 안은 건드리지 않는다.
        if (File.Exists(Path.Combine(dir, "resources", "app.asar")) || Directory.Exists(Path.Combine(dir, "resources", "app"))) return;

        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", Flat))
            if (f.Length >= minWeight && Weights.Contains(f.Extension)) AddWeight(f, root);
        if (deep) foreach (var (d, _) in Children(dir, root)) Visit(d, root, true, cancel);
    }

    /// <summary>weights나 models 바로 아래의 폴더 하나를 모델 하나로 본다. 소스 코드가 섞여 있으면 파일만 고른다.</summary>
    void AddWeight(FileInfo file, string root)
    {
        var parts = Path.GetRelativePath(root, file.FullName).Split(Path.DirectorySeparatorChar);
        var i = Array.FindIndex(parts, Shelves.Contains);
        while (i >= 0 && i + 1 < parts.Length - 1 && Shelves.Contains(parts[i + 1])) i++;
        var target = i < 0 ? file.FullName : Path.Combine(root, Path.Combine(parts[..(i + 2)]));
        if (target != file.FullName)
        {
            lock (_items) if (_items.ContainsKey(target)) return;
            if (Directory.EnumerateFiles(target, "*", Deep).Any(f => Sources.Contains(Path.GetExtension(f).ToLowerInvariant()))) target = file.FullName;
        }
        if (target == file.FullName) Put(new(StorageKind.Model, file.Name, target, file.Length, file.LastWriteTime));
        else Add(StorageKind.Model, Path.GetFileName(target), target);
    }

    void AddCaches()
    {
        string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (title, path) in new[]
        {
            ("pip 캐시", Env("PIP_CACHE_DIR", Path.Combine(local, @"pip\cache"))), ("uv 캐시", Env("UV_CACHE_DIR", Path.Combine(local, @"uv\cache"))),
            ("npm 캐시", Env("npm_config_cache", Path.Combine(local, "npm-cache"))), ("Yarn 캐시", Path.Combine(local, @"Yarn\Cache")),
            ("NuGet 패키지", Env("NUGET_PACKAGES", Path.Combine(home, @".nuget\packages"))), ("Gradle 캐시", Path.Combine(home, @".gradle\caches")),
            ("Playwright 브라우저", Path.Combine(local, "ms-playwright")), ("PyTorch Hub", Path.Combine(Env("TORCH_HOME", Path.Combine(home, @".cache\torch")), "hub")),
        })
            if (Directory.Exists(path)) { _known.Add(path); Add(StorageKind.Cache, title, path); }

        var hub = Env("HF_HUB_CACHE", Path.Combine(Env("HF_HOME", Path.Combine(home, @".cache\huggingface")), "hub"));
        if (Directory.Exists(hub)) foreach (var d in Directory.EnumerateDirectories(hub, "models--*", Flat)) Add(StorageKind.Model, Path.GetFileName(d)[8..].Replace("--", "/"), d);
        var lm = Path.Combine(home, @".lmstudio\models");
        if (Directory.Exists(lm)) foreach (var d in Directory.EnumerateDirectories(lm, "*", Flat).SelectMany(d => Directory.EnumerateDirectories(d, "*", Flat))) Add(StorageKind.Model, Path.GetFileName(d), d);

        var ollama = Env("OLLAMA_MODELS", Path.Combine(home, @".ollama\models"));
        _known.Add(ollama.TrimEnd('\\'));
        foreach (var m in OllamaModels(ollama)) Put(m);
    }

    public static List<StorageItem> OllamaModels(string folder)
    {
        var root = Path.Combine(folder, "manifests");
        var found = new List<StorageItem>();
        if (!Directory.Exists(root)) return found;
        foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", Deep))
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(f.FullName));
                var bytes = json.RootElement.GetProperty("layers").EnumerateArray().Sum(l => l.GetProperty("size").GetInt64());
                var p = Path.GetRelativePath(root, f.FullName).Split('\\'); // 저장소 \ 만든이 \ 모델 \ 태그
                if (p.Length != 4) continue;
                var name = (p[0] == "registry.ollama.ai" ? p[1] == "library" ? "" : p[1] + "/" : $"{p[0]}/{p[1]}/") + $"{p[2]}:{p[3]}";
                found.Add(new(StorageKind.OllamaModel, name, name, bytes, f.LastWriteTime));
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException) { }
        return found;
    }

    void Add(StorageKind kind, string title, string dir)
    {
        lock (_items) if (_items.ContainsKey(dir)) return;
        var (bytes, changed) = Measure(dir);
        Put(new(kind, title, dir, bytes, changed));
    }

    void Put(StorageItem item) { lock (_items) _items[item.Path] = item; }

    public static (long Bytes, DateTime Changed) Measure(string dir)
    {
        const FileAttributes cloudOnly = (FileAttributes)0x400000; // OneDrive에만 있는 파일은 디스크를 쓰지 않는다.
        var (bytes, last) = (0L, DateTimeOffset.MinValue);
        foreach (var (size, time) in new FileSystemEnumerable<(long, DateTimeOffset)>(dir, (ref FileSystemEntry e) => (e.Length, e.LastWriteTimeUtc), Deep)
                 { ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && (e.Attributes & cloudOnly) == 0 })
        {
            bytes += size;
            if (time > last) last = time;
        }
        return (bytes, last == DateTimeOffset.MinValue ? Directory.GetLastWriteTime(dir) : last.LocalDateTime);
    }
}

public static partial class StorageCleaner
{
    /// <summary>그 폴더의 파일로 실행 중이거나 그 폴더를 쓰는 프로세스.</summary>
    public static ProcessNode? User(StorageItem item, IReadOnlyList<ProcessNode>? processes = null)
    {
        if (item.Kind == StorageKind.OllamaModel) return null;
        var path = item.Path.TrimEnd('\\');
        bool In(string? s) => s is not null && s.Contains(path, StringComparison.OrdinalIgnoreCase);
        var project = Path.GetDirectoryName(path)!;
        return (processes ?? ProcessTools.Snapshot()).FirstOrDefault(p => p.Pid != Environment.ProcessId && ProcessTools.GetDetails(p.Pid) is { } d
            && (In(d.Path) || In(d.CommandLine)
                || item.Kind == StorageKind.UnityLibrary && p.Name.Equals("Unity.exe", StringComparison.OrdinalIgnoreCase)
                    && d.CommandLine?.Replace('/', '\\').Contains(project, StringComparison.OrdinalIgnoreCase) == true));
    }

    /// <summary>휴지통으로 보낸다. 휴지통에 들어가지 않는 크기면 Windows가 영구 삭제할지 묻는다.</summary>
    /// <returns>사용자가 취소했으면 false.</returns>
    public static bool Recycle(string path, nint owner = 0, bool quiet = false)
    {
        path = Path.GetFullPath(path);
        const ushort undo = 0x40, noConfirm = 0x10, warnPermanent = 0x4000, silent = 0x4 | 0x400;
        var op = new FileOperation { Owner = owner, Func = 3, From = path + "\0\0", Flags = (ushort)(undo | noConfirm | warnPermanent | (quiet ? silent : 0)) };
        var (code, aborted) = (0, false);
        var t = new Thread(() => { code = SHFileOperationW(ref op); aborted = op.Aborted; });
        t.SetApartmentState(ApartmentState.STA); // 셸 창은 STA에서만 제대로 뜬다.
        t.Start();
        t.Join();
        var left = Directory.Exists(path) || File.Exists(path);
        if (!left) return true;
        if (aborted || code == 1223) return false;
        throw new IOException($"다른 프로그램이 쓰고 있거나 권한이 없어 옮기지 못했습니다 (코드 {code})");
    }

    /// <summary>여러 모델이 파일을 나눠 쓰므로 직접 지우지 않고 ollama에 맡긴다. 휴지통을 거치지 않는다.</summary>
    public static void RemoveOllama(string name, string? exe = null)
    {
        exe ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Ollama\ollama.exe");
        var psi = new ProcessStartInfo(File.Exists(exe) ? exe : "ollama") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        psi.ArgumentList.Add("rm");
        psi.ArgumentList.Add(name);
        using var p = Process.Start(psi)!;
        var (o, e) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        if (!p.WaitForExit(60000)) { p.Kill(true); throw new TimeoutException("ollama가 응답하지 않습니다"); }
        if (p.ExitCode != 0) throw new IOException($"Ollama에서 지우지 못했습니다. Ollama가 켜져 있는지 확인해 주세요. {ServerManager.StripAnsi(e.Result).Trim()}");
    }

    public static long RecycleBinBytes()
    {
        var info = new BinInfo { Size = Marshal.SizeOf<BinInfo>() };
        return SHQueryRecycleBinW(null, ref info) == 0 ? info.Bytes : 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOperation
    {
        public nint Owner;
        public uint Func;
        [MarshalAs(UnmanagedType.LPWStr)] public string From;
        [MarshalAs(UnmanagedType.LPWStr)] public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public nint Mappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Title;
    }

    [StructLayout(LayoutKind.Sequential)] struct BinInfo { public int Size; public long Bytes, Count; }
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref FileOperation op);
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBinW(string? root, ref BinInfo info);
}
