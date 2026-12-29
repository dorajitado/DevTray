using System.Diagnostics;
using DevTray.Core;

static class StorageTests
{
    public static void Run(Action<string, Action> test)
    {
        void Eq<T>(T want, T got) { if (!EqualityComparer<T>.Default.Equals(want, got)) throw new Exception($"want {want}, got {got}"); }
        var root = Directory.CreateTempSubdirectory("devtray storage ").FullName;
        void Put(string path, int size = 100) { var p = Path.Combine(root, path); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, new byte[size]); }
        try
        {
            test("storage: finds only rebuildable folders and models", () =>
            {
                Put(@"api\venv\pyvenv.cfg"); Put(@"api\venv\Lib\x.pt", 5000); Put(@"api\main.py");
                Put(@"web\node_modules\a\b.js", 3000); Put(@"web\package-lock.json");
                Put(@"vendored\node_modules\a.js", 3000);
                Put(@"Tool\resources\app\node_modules\a.js", 3000); Put(@"Tool\resources\app\package-lock.json"); Put(@"Tool\models\m.onnx", 9000);
                Put(@"game\Library\c.bin", 2500); Put(@"game\Assets\a"); Put(@"game\ProjectSettings\p"); Put(@"other\Library\c.bin", 2500);
                Put(@"ai\weights\Big\ckpts\a.safetensors", 4000); Put(@"ai\weights\Big\b.safetensors", 4000); Put(@"ai\weights\Big\cfg.json");
                Put(@"comfy\models\checkpoints\one.safetensors", 4100); Put(@"comfy\models\checkpoints\two.safetensors", 4200);
                Put(@"src\models\net\model.py"); Put(@"src\models\net\mine.pth", 4300);
                Put(@"hf\models--org--name\blobs\x", 2600); Put(@"small\venv\pyvenv.cfg", 10);
                var found = new StorageScanner(2000, 2000).Scan([root], false).Select(i => $"{i.Kind} {i.Title} {Path.GetRelativePath(root, i.Path)}").Order(StringComparer.Ordinal).ToList();
                var want = new[] { @"Model Big ai\weights\Big", @"Model mine.pth src\models\net\mine.pth", @"Model one.safetensors comfy\models\checkpoints\one.safetensors",
                    @"Model org/name hf\models--org--name", @"Model two.safetensors comfy\models\checkpoints\two.safetensors", @"NodeModules web web\node_modules",
                    @"UnityLibrary game game\Library", @"Venv api api\venv" };
                Eq(string.Join("\n", want), string.Join("\n", found));
            });
            test("storage: reads ollama models", () =>
            {
                var m = Path.Combine(root, @"ollama\manifests\registry.ollama.ai\library\qwen"); Directory.CreateDirectory(m);
                File.WriteAllText(Path.Combine(m, "4b"), """{"layers":[{"size":1000},{"size":24}]}"""); File.WriteAllText(Path.Combine(m, "bad"), "{");
                var got = StorageScanner.OllamaModels(Path.Combine(root, "ollama")); Eq(1, got.Count); Eq("qwen:4b", got[0].Path); Eq(1024L, got[0].Bytes);
            });
            test("storage: links are not followed or deleted", () =>
            {
                Put(@"keep\important.txt"); Put(@"link\venv\pyvenv.cfg");
                using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{root}\\link\\venv\\j\" \"{root}\\keep\"") { CreateNoWindow = true, RedirectStandardOutput = true })!; p.WaitForExit();
                Eq(true, Directory.Exists(Path.Combine(root, @"link\venv\j"))); Eq(100L, StorageScanner.Measure(Path.Combine(root, @"link\venv")).Bytes);
                Eq(true, StorageCleaner.Recycle(Path.Combine(root, @"link\venv"), quiet: true));
                Eq(true, File.Exists(Path.Combine(root, @"keep\important.txt"))); if (PurgeBin(root) == 0) throw new Exception("no recycle record");
            });
            test("storage: goes to recycle bin, busy folder stays whole", () =>
            {
                var dir = Path.Combine(root, @"api\venv"); var before = StorageCleaner.RecycleBinBytes();
                using (File.Open(Path.Combine(dir, @"Lib\x.pt"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    try { StorageCleaner.Recycle(dir, quiet: true); throw new Exception("removed a busy folder"); } catch (IOException) { }
                    Eq(true, File.Exists(Path.Combine(dir, "pyvenv.cfg"))); Eq(5000L, new FileInfo(Path.Combine(dir, @"Lib\x.pt")).Length);
                }
                Eq(true, StorageCleaner.Recycle(dir, quiet: true)); Eq(false, Directory.Exists(dir));
                if (StorageCleaner.RecycleBinBytes() < before + 5000) throw new Exception("not in recycle bin");
                if (PurgeBin(root) == 0) throw new Exception("no recycle record");
            });
            test("storage: notices a process running from the folder", () =>
            {
                var dir = Path.Combine(root, @"run\venv"); Directory.CreateDirectory(dir); File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Path.Combine(dir, "ping.exe"));
                var item = new StorageItem(StorageKind.Venv, "run", dir, 1, DateTime.Now); Eq(null, StorageCleaner.User(item));
                using var p = Process.Start(new ProcessStartInfo(Path.Combine(dir, "ping.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true })!;
                try { Thread.Sleep(300); Eq(p.Id, StorageCleaner.User(item)?.Pid ?? 0); } finally { p.Kill(); p.WaitForExit(); }
            });
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    /// <summary>이 테스트가 휴지통에 넣은 것만 골라 지운다.</summary>
    static int PurgeBin(string root)
    {
        var bin = Path.Combine(Path.GetPathRoot(root)!, "$Recycle.Bin", System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
        var n = 0;
        foreach (var info in Directory.GetFiles(bin, "$I*"))
        {
            if (!System.Text.Encoding.Unicode.GetString(File.ReadAllBytes(info)).Contains(root, StringComparison.OrdinalIgnoreCase)) continue;
            var data = Path.Combine(bin, "$R" + Path.GetFileName(info)[2..]);
            if (Directory.Exists(data))
            {
                // .NET은 휴지통 안의 연결 폴더를 지우지 못한다. rmdir은 연결만 지우고 원본은 건드리지 않는다.
                foreach (var link in new DirectoryInfo(data).EnumerateDirectories("*", SearchOption.AllDirectories).Where(d => d.LinkTarget is not null).ToList())
                    using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c rmdir \"{link.FullName}\"") { CreateNoWindow = true })!) p.WaitForExit();
                Directory.Delete(data, true);
            } else if (File.Exists(data)) File.Delete(data);
            File.Delete(info); n++;
        }
        return n;
    }
}
