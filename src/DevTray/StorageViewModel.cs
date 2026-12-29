using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using DevTray.Core;

namespace DevTray;

public sealed class StorageRow(StorageItem item, double percent, Action changed) : Observable
{
    bool _on;
    public StorageItem Item => item;
    public double Percent => percent;
    public string Title => item.Kind switch
    {
        StorageKind.Venv => $"{item.Title} · Python 가상환경",
        StorageKind.NodeModules => $"{item.Title} · node_modules",
        StorageKind.UnityLibrary => $"{item.Title} · Unity 임포트 캐시",
        StorageKind.OllamaModel => $"{item.Title} · Ollama 모델",
        StorageKind.Model => $"{item.Title} · AI 모델",
        _ => item.Title,
    };
    public string Detail => item.Kind == StorageKind.OllamaModel ? "Ollama가 관리하는 모델" : item.Path;
    public string Size => StorageViewModel.Format(item.Bytes);
    int Days => Math.Max(0, (int)(DateTime.Now - item.Changed).TotalDays);
    public string Age => Days == 0 ? "오늘 변경" : $"{Days}일 전 변경";
    public bool Old => Days >= 90;
    public string Hint => item.Kind switch
    {
        StorageKind.Venv => "패키지를 다시 설치해야 함",
        StorageKind.NodeModules => "npm install로 복구",
        StorageKind.UnityLibrary => "열 때 다시 만듦 (느림)",
        StorageKind.Cache => "필요할 때 다시 받음",
        StorageKind.OllamaModel => "다시 받아야 함",
        _ => "다시 받을 수 있는지 확인",
    };
    public string OpenLabel => $"{item.Title} 폴더 열기";
    public bool CanOpen => item.Kind != StorageKind.OllamaModel;
    public bool On { get => _on; set { if (Set(ref _on, value)) changed(); } }
}

/// <summary>AI와 개발 도구가 쓰는 용량을 찾아 보여주고, 고른 것만 휴지통으로 보낸다.</summary>
public sealed class StorageViewModel : Observable
{
    CancellationTokenSource? _scan;
    string _message = "";
    bool _asking, _working, _scanned;

    public StorageViewModel()
    {
        Scan = new(async () => await ScanAsync());
        Ask = new(() => { Message = ""; Asking = true; });
        Cancel = new(() => Asking = false);
        Clean = new(async () => await CleanAsync());
        OpenBin = new(() => Process.Start("explorer.exe", "shell:RecycleBinFolder"));
        OpenFolder = new(p => Process.Start("explorer.exe", $"/select,\"{((StorageRow)p!).Item.Path}\""));
    }

    public ObservableCollection<StorageRow> Rows { get; } = [];
    public Command Scan { get; }
    public Command Ask { get; }
    public Command Cancel { get; }
    public Command Clean { get; }
    public Command OpenBin { get; }
    public Command OpenFolder { get; }
    public nint Owner { get; set; }
    public string Message { get => _message; private set => Set(ref _message, value); }
    public bool Busy => _scan is not null || _working;
    public bool Idle => !Busy;
    public string ScanText => _scan is not null ? "멈추기" : "다시 찾기";
    List<StorageRow> Selected => Rows.Where(r => r.On).ToList();
    public bool HasSelection => Selected.Count > 0;
    public bool CanAsk => HasSelection && !_asking && Idle;
    public bool Asking { get => _asking && HasSelection; private set { _asking = value; RaiseAll(); } }
    public string Summary => _scan is not null ? "찾는 중입니다. 드라이브 전체를 훑어 1분쯤 걸릴 수 있습니다" : !_scanned ? "" : $"{Rows.Count}개 · {Format(Rows.Sum(r => r.Item.Bytes))}";
    public string Drives => string.Join("   ", DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).Select(d => $"{d.Name[..2]} {Format(d.AvailableFreeSpace)} 남음"));
    public string Bin => $"휴지통 {Format(StorageCleaner.RecycleBinBytes())}";
    public string SelectionText
    {
        get
        {
            var s = Selected;
            if (s.Count == 0) return "정리할 항목을 고르세요. 찾기만 하고 자동으로 지우지 않습니다";
            var text = $"{s.Count}개 · {Format(s.Sum(r => r.Item.Bytes))} 선택";
            if (!Asking) return text;
            var ollama = s.Count(r => r.Item.Kind == StorageKind.OllamaModel);
            return text + (ollama == 0 ? "\n휴지통으로 보냅니다. 비우기 전에는 되돌릴 수 있습니다"
                : ollama == s.Count ? "\nOllama 모델은 휴지통 없이 바로 지워집니다. 되돌리려면 다시 받아야 합니다"
                : $"\nOllama 모델 {ollama}개는 휴지통 없이 바로 지워지고, 나머지는 휴지통으로 갑니다");
        }
    }

    public static string Format(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";

    public async Task ShownAsync() { if (!_scanned && _scan is null) await ScanAsync(); else RaiseAll(); }

    async Task ScanAsync()
    {
        if (_scan is not null) { _scan.Cancel(); return; }
        if (_working) return;
        _scan = new();
        _asking = false;
        Rows.Clear();
        Message = "";
        RaiseAll();
        try
        {
            var token = _scan.Token;
            var roots = Environment.GetEnvironmentVariable("DEVTRAY_STORAGE_ROOT") is { Length: > 0 } test ? [test] : StorageScanner.DefaultRoots();
            var found = await Task.Run(() => new StorageScanner().Scan(roots, cancel: token));
            foreach (var i in found) Rows.Add(new(i, 100.0 * i.Bytes / found[0].Bytes, RaiseAll));
            _scanned = true;
            if (found.Count == 0) Message = "50 MB가 넘는 항목을 찾지 못했습니다";
        }
        catch (OperationCanceledException) { Message = "찾기를 멈췄습니다"; }
        catch (Exception e) { Message = $"찾지 못했습니다: {e.Message}"; }
        finally { _scan.Dispose(); _scan = null; RaiseAll(); }
    }

    async Task CleanAsync()
    {
        var picked = Selected;
        _asking = false;
        _working = true;
        Message = "정리하는 중";
        RaiseAll();
        var (binned, removed, problems) = (0L, 0L, new List<string>());
        foreach (var row in picked)
        {
            var i = row.Item;
            try
            {
                if (await Task.Run(() => StorageCleaner.User(i)) is { } user) { problems.Add($"{i.Title}: {user.Name} (PID {user.Pid})이(가) 쓰고 있어 건너뛰었습니다"); continue; }
                if (i.Kind == StorageKind.OllamaModel) { await Task.Run(() => StorageCleaner.RemoveOllama(i.Path)); removed += i.Bytes; }
                else if (await Task.Run(() => StorageCleaner.Recycle(i.Path, Owner))) binned += i.Bytes;
                else { problems.Add($"{i.Title}: 취소했습니다"); continue; }
                Rows.Remove(row);
            }
            catch (Exception e) { problems.Add($"{i.Title}: {e.Message}"); }
        }
        if (removed > 0) problems.Insert(0, $"Ollama 모델 {Format(removed)}를 지웠습니다");
        if (binned > 0) problems.Insert(0, $"{Format(binned)}를 정리했습니다. 휴지통을 비워야 빈 공간이 늘어납니다");
        _working = false;
        Message = string.Join("\n", problems);
        RaiseAll();
    }
}
