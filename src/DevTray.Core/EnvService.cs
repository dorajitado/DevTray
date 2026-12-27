using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace DevTray.Core;

public enum EnvTarget { User, Machine }

public sealed record EnvValue(string Name, string Value, RegistryValueKind Kind);

public sealed class EnvConflictException() : Exception("다른 프로그램이 이 변수를 바꿨습니다. 새로고침한 뒤 다시 시도해 주세요.");

/// <summary>환경 변수가 저장된 레지스트리. 테스트에서는 다른 키를 넘겨 실제 환경 변수를 건드리지 않는다.</summary>
public sealed class EnvRegistry(string? testRoot = null)
{
    public bool IsTest => testRoot is not null;

    RegistryKey Open(EnvTarget target, bool write)
    {
        var (hive, path) = testRoot is not null ? (Registry.CurrentUser, $@"{testRoot}\{target}")
            : target == EnvTarget.User ? (Registry.CurrentUser, "Environment")
            : (Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment");
        return (IsTest ? hive.CreateSubKey(path, write) : hive.OpenSubKey(path, write))
            ?? throw new InvalidOperationException("환경 변수 레지스트리를 열 수 없습니다.");
    }

    static EnvValue? Read(RegistryKey key, string name)
    {
        // %USERPROFILE% 같은 표기를 풀지 않고 원문 그대로 읽는다.
        if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string value) return null;
        return new(name, value, key.GetValueKind(name));
    }

    public EnvValue? Get(EnvTarget target, string name) { using var key = Open(target, false); return Read(key, name); }

    public List<EnvValue> GetAll(EnvTarget target)
    {
        using var key = Open(target, false);
        return key.GetValueNames().Where(n => n != "").Select(n => Read(key, n)).OfType<EnvValue>()
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Set(EnvTarget target, string name, string? value, RegistryValueKind kind)
    {
        using var key = Open(target, true);
        if (value is null) key.DeleteValue(name, false);
        else key.SetValue(name, value, kind);
    }
}

/// <param name="Value">변경 전 값. 변경으로 새로 만들어진 변수면 null.</param>
public sealed record EnvBackup(string Id, DateTime Time, EnvTarget Target, string Name, string? Value, RegistryValueKind Kind);

public sealed class BackupStore(string folder)
{
    public EnvBackup Add(EnvTarget target, string name, string? value, RegistryValueKind kind)
    {
        Directory.CreateDirectory(folder);
        var now = DateTime.Now;
        var backup = new EnvBackup($"{now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}"[..27], now, target, name, value, kind);
        var file = FileOf(backup);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(file + ".tmp", file);
        return backup;
    }

    public void Remove(EnvBackup backup) => File.Delete(FileOf(backup));

    public List<EnvBackup> List()
    {
        if (!Directory.Exists(folder)) return [];
        return Directory.GetFiles(folder, "*.json").Select(f =>
        {
            try { return JsonSerializer.Deserialize<EnvBackup>(File.ReadAllText(f)); }
            catch (Exception e) when (e is JsonException or IOException) { return null; }
        }).OfType<EnvBackup>().OrderByDescending(b => b.Id, StringComparer.Ordinal).ToList();
    }

    string FileOf(EnvBackup b) => Path.Combine(folder, b.Id + ".json");
}

/// <summary>관리자 권한 프로세스에 넘기는 시스템 변수 변경 요청.</summary>
public sealed record MachineWrite(string Name, string ExpectedHash, string? Value, RegistryValueKind Kind)
{
    public string Encode() => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this));
    public static MachineWrite Decode(string text) =>
        JsonSerializer.Deserialize<MachineWrite>(Convert.FromBase64String(text)) ?? throw new FormatException();
    public static string Hash(string? value) =>
        value is null ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>요청을 만든 뒤 값이 바뀌지 않았을 때만 적용한다.</summary>
    public void Apply(EnvRegistry registry)
    {
        if (Hash(registry.Get(EnvTarget.Machine, Name)?.Value) != ExpectedHash) throw new EnvConflictException();
        registry.Set(EnvTarget.Machine, Name, Value, Kind);
        if (!registry.IsTest) EnvService.Broadcast();
    }
}

public sealed class EnvService(EnvRegistry registry, BackupStore backups, Action<MachineWrite> writeMachine)
{
    static readonly HashSet<string> Undeletable = new(StringComparer.OrdinalIgnoreCase)
    {
        "Path", "PATHEXT", "ComSpec", "SystemRoot", "windir", "OS", "TEMP", "TMP", "DriverData", "PSModulePath",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION",
    };

    public EnvRegistry Registry => registry;
    public BackupStore Backups => backups;
    public static bool CanDelete(string name) => !Undeletable.Contains(name);
    public static bool IsPathList(string name) =>
        name.Equals("Path", StringComparison.OrdinalIgnoreCase) || name.Equals("PSModulePath", StringComparison.OrdinalIgnoreCase);

    /// <summary>현재 값을 백업한 뒤 저장한다. 읽은 뒤 값이 바뀌었으면 저장하지 않는다.</summary>
    public void Save(EnvTarget target, string name, string? expected, string? value)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('=') || name.Contains('\0'))
            throw new ArgumentException("변수 이름이 올바르지 않습니다.");
        if (value is null && !CanDelete(name)) throw new InvalidOperationException($"{name} 변수는 삭제할 수 없습니다.");
        var current = registry.Get(target, name);
        if (current?.Value != expected) throw new EnvConflictException();
        var kind = current?.Kind ?? RegistryValueKind.String;
        if (value?.Contains('%') == true && (current is null || IsPathList(name))) kind = RegistryValueKind.ExpandString;
        Write(target, name, current, value, kind);
    }

    public void Restore(EnvBackup b)
    {
        if (b.Value is null && !CanDelete(b.Name)) throw new InvalidOperationException($"{b.Name} 변수는 삭제할 수 없습니다.");
        var current = registry.Get(b.Target, b.Name);
        if (current?.Value == b.Value && (current is null || current.Kind == b.Kind))
            throw new InvalidOperationException("이미 이 백업과 같은 값입니다.");
        Write(b.Target, b.Name, current, b.Value, b.Kind);
    }

    void Write(EnvTarget target, string name, EnvValue? current, string? value, RegistryValueKind kind)
    {
        var backup = backups.Add(target, name, current?.Value, current?.Kind ?? kind);
        try
        {
            if (target == EnvTarget.Machine) writeMachine(new(name, MachineWrite.Hash(current?.Value), value, kind));
            else
            {
                registry.Set(target, name, value, kind);
                if (!registry.IsTest) Broadcast();
            }
        }
        catch
        {
            // 값이 그대로일 때만 필요 없어진 백업을 지운다.
            if (registry.Get(target, name) == current) backups.Remove(backup);
            throw;
        }
    }

    /// <summary>%변수% 해석에 쓸 최신 값. 이 앱이 시작된 뒤 바뀐 값도 반영한다.</summary>
    public Dictionary<string, string> CurrentVariables()
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) vars[(string)e.Key] = (string)e.Value!;
        foreach (var target in new[] { EnvTarget.Machine, EnvTarget.User })
            foreach (var v in registry.GetAll(target))
                if (!IsPathList(v.Name)) vars[v.Name] = v.Value;
        return vars;
    }

    /// <summary>탐색기 등에 환경 변수가 바뀌었음을 알린다. 새로 여는 프로그램부터 적용된다.</summary>
    internal static void Broadcast() => SendMessageTimeoutW(0xffff, 0x1A, 0, "Environment", 2, 1000, out _);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint w, string l, uint flags, uint timeout, out nint result);
}
