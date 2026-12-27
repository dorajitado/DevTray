using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DevTray.Core;

/// <param name="Created">프로세스 생성 시각(FILETIME). PID 재사용을 구분하는 데 쓴다.</param>
public sealed record ProcessDetails(int Pid, string? Path, string? CommandLine, long Created);

public sealed record ProcessNode(int Pid, int ParentPid, string Name);

public static class ProcessTools
{
    const uint Terminate = 0x0001, QueryLimited = 0x1000, Synchronize = 0x00100000;

    static readonly HashSet<string> Critical = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe", "services.exe",
        "lsass.exe", "svchost.exe", "dwm.exe", "explorer.exe", "fontdrvhost.exe",
    };

    public static List<ProcessNode> Snapshot()
    {
        using var snap = CreateToolhelp32Snapshot(2, 0);
        if (snap.IsInvalid) throw new Win32Exception();
        var list = new List<ProcessNode>();
        var e = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        for (var ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
            list.Add(new((int)e.Pid, (int)e.ParentPid, e.ExeFile));
        return list;
    }

    /// <summary>접근할 수 없거나 이미 끝난 프로세스면 null.</summary>
    public static ProcessDetails? GetDetails(int pid)
    {
        using var h = OpenProcess(QueryLimited, false, pid);
        if (h.IsInvalid || CreatedAt(h) is not { } created) return null;
        var sb = new StringBuilder(32768);
        var len = sb.Capacity;
        var path = QueryFullProcessImageNameW(h, 0, sb, ref len) ? sb.ToString() : null;
        return new(pid, path, ReadCommandLine(h), created);
    }

    /// <summary>종료하면 안 되는 이유. 종료해도 되면 null.</summary>
    public static string? ProtectedReason(int pid, string name, string? path)
    {
        if (pid <= 4 || Critical.Contains(name)) return "Windows 시스템";
        if (pid == Environment.ProcessId) return "DevTray";
        if (path is null) return "접근 권한 없음";
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        return path.StartsWith(win, StringComparison.OrdinalIgnoreCase) ? "Windows 시스템" : null;
    }

    public static List<ProcessNode> Descendants(int pid, long created)
    {
        var byParent = Snapshot().ToLookup(p => p.ParentPid);
        var result = new List<ProcessNode>();
        var seen = new HashSet<int> { pid };
        var queue = new Queue<(int Pid, long Created)>([(pid, created)]);
        while (queue.TryDequeue(out var parent))
            foreach (var child in byParent[parent.Pid])
            {
                // 부모보다 먼저 생긴 프로세스는 재사용된 PID를 가리키는 것이므로 자식이 아니다.
                if (seen.Contains(child.Pid) || GetDetails(child.Pid) is not { } d || d.Created < parent.Created) continue;
                seen.Add(child.Pid);
                result.Add(child);
                queue.Enqueue((child.Pid, d.Created));
            }
        return result;
    }

    /// <summary>같은 프로세스가 아직 살아 있으면 상태를 볼 수 있는 핸들을 연다.</summary>
    internal static SafeProcessHandle? Attach(int pid, long created)
    {
        var h = OpenProcess(QueryLimited | Synchronize, false, pid);
        if (!h.IsInvalid && CreatedAt(h) == created && ExitCode(h) is null) return h;
        h.Dispose();
        return null;
    }

    /// <summary>실행 중이면 null.</summary>
    internal static int? ExitCode(SafeProcessHandle h) =>
        WaitForSingleObject(h, 0) == 0 && GetExitCodeProcess(h, out var code) ? code : null;

    /// <summary>DevTray가 직접 실행한 프로세스 트리를 종료한다. 루트가 cmd.exe라 시스템 경로 보호를 적용하지 않는다.</summary>
    internal static int KillOwnedTree(int pid, long created) => Kill(pid, null, created);

    /// <summary>프로세스와 자식을 종료하고 종료한 개수를 돌려준다. 하나라도 권한이 없으면 아무것도 종료하지 않는다.</summary>
    public static int KillTree(int pid, string name, long created) => Kill(pid, name, created);

    static int Kill(int pid, string? name, long created)
    {
        var details = GetDetails(pid);
        if (details is null || details.Created != created)
            throw new InvalidOperationException("프로세스가 이미 종료되었습니다.");
        if (name is not null && ProtectedReason(pid, name, details.Path) is { } reason)
            throw new InvalidOperationException($"보호된 프로세스입니다: {reason}");

        var children = Descendants(pid, created);
        if (children.FirstOrDefault(c => c.Pid == Environment.ProcessId || Critical.Contains(c.Name)) is { } blocked)
            throw new InvalidOperationException($"자식 프로세스에 {blocked.Name}이(가) 있어 종료하지 않았습니다.");

        var handles = new List<SafeProcessHandle>();
        try
        {
            foreach (var p in children.Select(c => c.Pid).Prepend(pid))
            {
                var h = OpenProcess(Terminate | QueryLimited | Synchronize, false, p);
                var error = Marshal.GetLastPInvokeError();
                handles.Add(h);
                if (h.IsInvalid)
                {
                    if (error == 87) continue; // 그 사이 스스로 종료됨
                    throw new InvalidOperationException("종료할 권한이 없습니다. 관리자 권한으로 실행된 프로세스일 수 있습니다.");
                }
                if (CreatedAt(h) is not { } at || at < created || (p == pid && at != created))
                    throw new InvalidOperationException("프로세스 상태가 바뀌었습니다. 다시 시도해 주세요.");
            }
            var killed = 0;
            foreach (var h in handles.Where(h => !h.IsInvalid))
            {
                if (TerminateProcess(h, 1)) killed++;
                WaitForSingleObject(h, 3000);
            }
            if (!handles[0].IsInvalid && WaitForSingleObject(handles[0], 0) != 0)
                throw new InvalidOperationException("프로세스를 종료하지 못했습니다.");
            return killed;
        }
        finally { handles.ForEach(h => h.Dispose()); }
    }

    internal static long? CreatedAt(SafeProcessHandle h) =>
        GetProcessTimes(h, out var created, out _, out _, out _) ? created : null;

    /// <summary>프로세스의 현재 폴더. 권한이 없거나 읽을 수 없으면 null.</summary>
    public static string? WorkingFolder(int pid)
    {
        const uint vmRead = 0x10;
        using var h = OpenProcess(QueryLimited | vmRead, false, pid);
        var info = new byte[48];
        if (h.IsInvalid || NtQueryInformationProcess(h, 0, info, info.Length, out _) != 0) return null;
        // 64비트 PEB: +0x20 ProcessParameters, 그 안의 +0x38 CurrentDirectory(UNICODE_STRING)
        if (Read(h, (nint)BitConverter.ToInt64(info, 8) + 0x20, 8) is not { } parameters) return null;
        if (Read(h, (nint)BitConverter.ToInt64(parameters) + 0x38, 16) is not { } text) return null;
        return Read(h, (nint)BitConverter.ToInt64(text, 8), BitConverter.ToUInt16(text)) is { } chars ? Encoding.Unicode.GetString(chars) : null;
    }

    static byte[]? Read(SafeProcessHandle h, nint address, int size)
    {
        var buf = new byte[size];
        return ReadProcessMemory(h, address, buf, size, out var read) && read == size ? buf : null;
    }

    static string? ReadCommandLine(SafeProcessHandle h)
    {
        const int size = 70000;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQueryInformationProcess(h, 60, buf, size, out _) != 0) return null;
            var ptr = Marshal.ReadIntPtr(buf, IntPtr.Size);
            return ptr == 0 ? null : Marshal.PtrToStringUni(ptr, (ushort)Marshal.ReadInt16(buf) / 2);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry
    {
        public uint Size, Usage, Pid;
        public nuint HeapId;
        public uint ModuleId, Threads, ParentPid;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32", SetLastError = true)] static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(SafeFileHandle h, ref ProcessEntry e);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool Process32NextW(SafeFileHandle h, ref ProcessEntry e);
    [DllImport("kernel32", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(SafeProcessHandle h, uint flags, StringBuilder name, ref int size);
    [DllImport("kernel32")] static extern bool GetProcessTimes(SafeProcessHandle h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32")] static extern bool GetExitCodeProcess(SafeProcessHandle h, out int code);
    [DllImport("kernel32")] static extern bool TerminateProcess(SafeProcessHandle h, uint code);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(SafeProcessHandle h, uint ms);
    [DllImport("kernel32")] static extern bool ReadProcessMemory(SafeProcessHandle h, nint address, byte[] buf, nint size, out nint read);
    [DllImport("ntdll")] static extern int NtQueryInformationProcess(SafeProcessHandle h, int cls, byte[] info, int len, out int needed);
    [DllImport("ntdll")] static extern int NtQueryInformationProcess(SafeProcessHandle h, int cls, IntPtr info, int len, out int needed);
}
