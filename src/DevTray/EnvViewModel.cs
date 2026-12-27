using System.Collections.ObjectModel;
using System.Windows;
using DevTray.Core;
using Microsoft.Win32;

namespace DevTray;

public sealed class PathRow(string text, Action changed) : Observable
{
    string _text = text;
    PathIssue _issue;
    public string Text { get => _text; set { if (Set(ref _text, value)) changed(); } }
    public PathIssue Issue { get => _issue; set { if (Set(ref _issue, value)) { Raise(nameof(Tag)); Raise(nameof(IsError)); } } }
    public bool IsError => Issue is PathIssue.Missing or PathIssue.UnknownVariable;
    public string Tag => Issue switch
    {
        PathIssue.Missing => "경로 없음",
        PathIssue.Duplicate => "중복",
        PathIssue.InSystemPath => "시스템에 있음",
        PathIssue.UnknownVariable => "변수 없음",
        PathIssue.NotChecked => "네트워크",
        _ => "",
    };
}

public sealed record DiffLine(string Text, string Kind);

public sealed class EnvVariable : Observable
{
    readonly EnvViewModel _owner;
    string _text = "";
    int _analysis;

    public EnvVariable(EnvViewModel owner, EnvTarget target, string name, string? original)
    {
        (_owner, Target, Name, Original) = (owner, target, name, original);
        Reset();
    }

    public EnvTarget Target { get; }
    public string Name { get; }
    public string? Original { get; private set; }
    public bool IsPath => EnvService.IsPathList(Name);
    public bool IsText => !IsPath;
    public ObservableCollection<PathRow> Rows { get; } = [];
    public string Text { get => _text; set { if (Set(ref _text, value)) Changed(); } }
    public string Title => $"{(Target == EnvTarget.User ? "사용자 변수" : "시스템 변수")} › {Name}";
    public bool CanDelete => EnvService.CanDelete(Name);
    public bool IsDirty => Draft != Original;
    public string Label => IsDirty ? $"● {Name}" : Name;
    public string Preview => IsSecret ? "값 숨김" : (Original ?? "새 변수").ReplaceLineEndings(" ");
    public string Diagnosis { get; private set; } = "";
    bool IsSecret => new[] { "KEY", "TOKEN", "SECRET", "PASSWORD", "PASSWD", "CREDENTIAL" }
        .Any(w => Name.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>항목을 고치지 않았으면 빈 항목까지 원래 문자열 그대로 유지한다.</summary>
    public string Draft => !IsPath ? Text
        : Original is not null && Entries.SequenceEqual(PathList.Split(Original)) ? Original : PathList.Join(Entries);
    public List<string> Entries => Rows.SelectMany(r => PathList.Split(r.Text)).ToList();

    public void Reset()
    {
        _text = Original ?? "";
        Rows.Clear();
        if (IsPath) foreach (var e in PathList.Split(_text)) Rows.Add(new(e, Changed));
        Changed();
    }

    public void Saved(string value) { Original = value; Reset(); }
    public void Add(string text) { foreach (var e in PathList.Split(text)) Rows.Add(new(e.Trim(), Changed)); Changed(); }
    public void Remove(PathRow row) { Rows.Remove(row); Changed(); }
    public void Move(PathRow row, int by)
    {
        var i = Rows.IndexOf(row);
        if (i < 0 || i + by < 0 || i + by >= Rows.Count) return;
        Rows.Move(i, i + by);
        Changed();
    }

    void Changed() { RaiseAll(); _owner.DraftChanged(); if (IsPath) _ = AnalyzeAsync(); }

    async Task AnalyzeAsync()
    {
        var version = ++_analysis;
        var rows = Rows.ToList();
        var texts = rows.Select(r => r.Text).ToList();
        List<PathIssue> issues;
        try { issues = await Task.Run(() => _owner.Analyze(this, texts)); }
        catch (Exception e) { Diagnosis = $"진단 실패: {e.Message}"; Raise(nameof(Diagnosis)); return; }
        if (version != _analysis) return;
        for (var i = 0; i < rows.Count; i++) rows[i].Issue = issues[i];
        Diagnosis = $"경로 없음 {rows.Count(r => r.IsError)} · 중복 {issues.Count(i => i is PathIssue.Duplicate or PathIssue.InSystemPath)}";
        Raise(nameof(Diagnosis));
    }
}

public sealed class EnvViewModel : Observable
{
    readonly EnvService _service;
    readonly Dictionary<EnvTarget, List<EnvVariable>> _loaded = [];
    EnvTarget _target;
    EnvVariable? _selected;
    string _message = "", _newName = "", _newEntry = "", _confirmLabel = "";
    bool _deleting, _saving;

    public EnvViewModel(EnvService service)
    {
        _service = service;
        Up = new(p => Selected?.Move((PathRow)p!, -1));
        Down = new(p => Selected?.Move((PathRow)p!, 1));
        Remove = new(p => Selected?.Remove((PathRow)p!));
        AddEntry = new(() => { if (NewEntry.Trim() != "") Selected?.Add(NewEntry); NewEntry = ""; });
        Browse = new(() => { var d = new OpenFolderDialog(); if (d.ShowDialog() == true) Selected?.Add(d.FolderName.Contains(';') ? $"\"{d.FolderName}\"" : d.FolderName); });
        Undo = new(() => { Selected?.Reset(); Message = "변경 사항을 되돌렸습니다"; });
        Review = new(() => ShowReview(false));
        Delete = new(() => ShowReview(true));
        CancelReview = new(CloseReview);
        Confirm = new(async () => await SaveAsync());
        AddVariable = new(CreateVariable);
        Refresh = new(() =>
        {
            if (HasDrafts && !Ask("저장하지 않은 변경 사항을 버리고 새로고침할까요?")) return;
            Reload();
            Message = "새로고침했습니다";
        });
        Reload();
    }

    public ObservableCollection<EnvVariable> Variables { get; } = [];
    public ObservableCollection<DiffLine> Diff { get; } = [];
    public Command Up { get; }
    public Command Down { get; }
    public Command Remove { get; }
    public Command AddEntry { get; }
    public Command Browse { get; }
    public Command Undo { get; }
    public Command Review { get; }
    public Command Delete { get; }
    public Command CancelReview { get; }
    public Command Confirm { get; }
    public Command AddVariable { get; }
    public Command Refresh { get; }

    public bool IsUser { get => _target == EnvTarget.User; set { if (value) Show(EnvTarget.User); } }
    public bool IsMachine { get => _target == EnvTarget.Machine; set { if (value) Show(EnvTarget.Machine); } }
    public EnvVariable? Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) { CloseReview(); Message = ""; NewEntry = ""; Raise(nameof(HasSelection)); } }
    }
    public bool HasSelection => Selected is not null;
    public string Message { get => _message; set => Set(ref _message, value); }
    public string NewName { get => _newName; set => Set(ref _newName, value); }
    public string NewEntry { get => _newEntry; set => Set(ref _newEntry, value); }
    public string ConfirmLabel { get => _confirmLabel; set => Set(ref _confirmLabel, value); }
    public bool Reviewing => Diff.Count > 0;
    public bool HasDrafts => _loaded.Values.Any(l => l.Any(v => v.IsDirty));

    static bool Ask(string text) =>
        MessageBox.Show(text, "DevTray", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    public void Reload()
    {
        try
        {
            foreach (var t in Enum.GetValues<EnvTarget>())
                _loaded[t] = _service.Registry.GetAll(t).Select(v => new EnvVariable(this, t, v.Name, v.Value)).ToList();
        }
        catch (Exception e) { Message = $"환경 변수를 읽지 못했습니다: {e.Message}"; return; }
        Show(_target, Selected?.Name);
    }

    void Show(EnvTarget target, string? select = null)
    {
        _target = target;
        Variables.Clear();
        foreach (var v in _loaded.GetValueOrDefault(target, [])) Variables.Add(v);
        Selected = Variables.FirstOrDefault(v => v.Name.Equals(select ?? "Path", StringComparison.OrdinalIgnoreCase)) ?? Variables.FirstOrDefault();
        Raise(nameof(IsUser));
        Raise(nameof(IsMachine));
    }

    public List<PathIssue> Analyze(EnvVariable v, List<string> entries)
    {
        var system = v.Target == EnvTarget.User ? _service.Registry.Get(EnvTarget.Machine, v.Name)?.Value : null;
        return PathList.Analyze(entries, _service.CurrentVariables(), system is null ? null : PathList.Split(system));
    }

    public void DraftChanged() { CloseReview(); Message = ""; }

    void CloseReview() { Diff.Clear(); Raise(nameof(Reviewing)); }

    void CreateVariable()
    {
        var name = NewName.Trim();
        if (name == "" || name.Contains('=')) { Message = "변수 이름을 올바르게 입력해 주세요"; return; }
        var v = Variables.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (v is null)
        {
            v = new(this, _target, name, null);
            _loaded[_target].Add(v);
            Variables.Add(v);
        }
        NewName = "";
        Selected = v;
    }

    void ShowReview(bool delete)
    {
        if (Selected is not { } v || _saving) return;
        CloseReview();
        if (delete && v.Original is null) { Discard(v); return; }
        if (!delete && !v.IsDirty) { Message = "저장할 변경 사항이 없습니다"; return; }
        _deleting = delete;
        if (delete) Diff.Add(new($"− {v.Name} 변수 전체", "removed"));
        else if (v.IsPath)
        {
            var d = PathList.Diff(PathList.Split(v.Original ?? ""), v.Entries);
            foreach (var x in d.Removed) Diff.Add(new("− " + x, "removed"));
            foreach (var x in d.Added) Diff.Add(new("+ " + x, "added"));
            if (d.Reordered) Diff.Add(new("순서 변경됨", ""));
        }
        else
        {
            if (v.Original is not null) Diff.Add(new("− " + v.Original, "removed"));
            Diff.Add(new("+ " + v.Draft, "added"));
        }
        ConfirmLabel = (v.Target == EnvTarget.Machine ? "관리자 권한으로 " : "") + (delete ? "백업하고 삭제" : "백업하고 저장");
        Raise(nameof(Reviewing));
    }

    void Discard(EnvVariable v) { _loaded[v.Target].Remove(v); Variables.Remove(v); Selected = Variables.FirstOrDefault(); }

    async Task SaveAsync()
    {
        if (Selected is not { } v || !Reviewing || _saving) return;
        var (value, delete) = (v.Draft, _deleting);
        _saving = true;
        CloseReview();
        try
        {
            await Task.Run(() => _service.Save(v.Target, v.Name, v.Original, delete ? null : value));
            if (delete) Discard(v); else v.Saved(value);
            Message = delete ? "백업 후 삭제했습니다" : "백업 후 저장했습니다. 새로 여는 프로그램부터 적용됩니다";
        }
        catch (OperationCanceledException) { Message = "관리자 권한 요청이 취소되어 저장하지 않았습니다"; }
        catch (Exception e) { Message = $"저장하지 못했습니다: {e.Message}"; }
        finally { _saving = false; }
    }
}

public sealed class BackupRow(EnvBackup backup) : Observable
{
    bool _asking;
    public EnvBackup Backup => backup;
    public string Title => $"{(backup.Target == EnvTarget.User ? "사용자" : "시스템")} › {backup.Name}";
    public string Time => backup.Time.ToString("yyyy-MM-dd HH:mm:ss");
    public string Detail => Asking ? (backup.Value is null ? "이 변수를 삭제해 변경 전 상태로 되돌릴까요?" : "변경 전 값으로 되돌릴까요? 현재 값도 백업됩니다")
        : backup.Value is null ? "변경 전에는 없던 변수" : EnvService.IsPathList(backup.Name) ? $"경로 {PathList.Split(backup.Value).Count}개" : "변경 전 값 저장됨";
    public bool Asking { get => _asking; set { if (Set(ref _asking, value)) RaiseAll(); } }
    public bool NotAsking => !Asking;
}

public sealed class BackupsViewModel : Observable
{
    readonly EnvService _service;
    readonly EnvViewModel _env;
    string _message = "";

    public BackupsViewModel(EnvService service, EnvViewModel env)
    {
        (_service, _env) = (service, env);
        Ask = new(p => { foreach (var r in Rows) r.Asking = r == p; });
        Cancel = new(p => ((BackupRow)p!).Asking = false);
        Restore = new(async p => await RestoreAsync((BackupRow)p!));
    }

    public ObservableCollection<BackupRow> Rows { get; } = [];
    public Command Ask { get; }
    public Command Cancel { get; }
    public Command Restore { get; }
    public string Message { get => _message; set => Set(ref _message, value); }
    public bool IsEmpty => Rows.Count == 0;

    public void Reload()
    {
        Rows.Clear();
        try { foreach (var b in _service.Backups.List()) Rows.Add(new(b)); }
        catch (Exception e) { Message = $"백업을 읽지 못했습니다: {e.Message}"; }
        Raise(nameof(IsEmpty));
    }

    async Task RestoreAsync(BackupRow row)
    {
        row.Asking = false;
        if (_env.HasDrafts) { Message = "환경 변수 화면에 저장하지 않은 변경 사항이 있습니다. 먼저 저장하거나 되돌려 주세요"; return; }
        try
        {
            await Task.Run(() => _service.Restore(row.Backup));
            Message = $"{row.Title} 값을 {row.Time} 변경 전으로 되돌렸습니다";
            _env.Reload();
        }
        catch (OperationCanceledException) { Message = "관리자 권한 요청이 취소되어 복원하지 않았습니다"; }
        catch (Exception e) { Message = $"복원하지 못했습니다: {e.Message}"; }
        Reload();
    }
}
