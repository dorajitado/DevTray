using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DevTray.Core;

public sealed record PortEntry(int Port, int Pid, string Name, string? Path, string? CommandLine, long Created, string? ProtectedReason, ProcessLabel Label);

public static class PortScanner
{
    /// <summary>TCP 수신 대기 중인 포트. IPv4와 IPv6에서 같은 프로세스가 연 포트는 하나로 합친다.</summary>
    public static List<PortEntry> Scan()
    {
        var names = ProcessTools.Snapshot().ToDictionary(p => p.Pid, p => p.Name);
        var details = new Dictionary<int, ProcessDetails?>();
        var labels = new Dictionary<int, ProcessLabel>();
        return ReadTable(2, 24, 8, 20).Concat(ReadTable(23, 56, 20, 52)).Distinct()
            .OrderBy(x => x.Port).ThenBy(x => x.Pid)
            .Select(x =>
            {
                if (!details.TryGetValue(x.Pid, out var d)) details[x.Pid] = d = ProcessTools.GetDetails(x.Pid);
                var name = names.GetValueOrDefault(x.Pid, "알 수 없음");
                if (!labels.TryGetValue(x.Pid, out var label)) labels[x.Pid] = label = ProcessLabel.For(x.Pid, name, d?.Path, d?.CommandLine);
                return new PortEntry(x.Port, x.Pid, name, d?.Path, d?.CommandLine, d?.Created ?? 0,
                    ProcessTools.ProtectedReason(x.Pid, name, d?.Path), label);
            }).ToList();
    }

    static List<(int Port, int Pid)> ReadTable(int family, int rowSize, int portOffset, int pidOffset)
    {
        const int ownerPidListener = 3, insufficientBuffer = 122;
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, ownerPidListener, 0);
        while (true)
        {
            size += rowSize * 16;
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                var rc = GetExtendedTcpTable(buf, ref size, false, family, ownerPidListener, 0);
                if (rc == insufficientBuffer) continue;
                if (rc != 0) throw new Win32Exception(rc);
                var rows = new List<(int, int)>();
                for (int i = 0, n = Marshal.ReadInt32(buf); i < n; i++)
                {
                    var row = buf + 4 + i * rowSize;
                    var port = BinaryPrimitives.ReverseEndianness((ushort)Marshal.ReadInt16(row, portOffset));
                    rows.Add((port, Marshal.ReadInt32(row, pidOffset)));
                }
                return rows;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    [DllImport("iphlpapi")]
    static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int cls, int reserved);
}

public sealed class PortRanges
{
    public const string Default = "1433, 3000-3999, 4000-4999, 5000-5999, 6006, 6379, 8000-8999, 9000-9999, 27017";
    readonly List<(int From, int To)> _ranges = [];

    public bool Contains(int port) => _ranges.Any(r => port >= r.From && port <= r.To);

    public static bool TryParse(string text, out PortRanges ranges)
    {
        ranges = new();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var ends = part.Split('-', StringSplitOptions.TrimEntries);
            if (ends.Length > 2 || !int.TryParse(ends[0], out var from) || !int.TryParse(ends[^1], out var to)
                || from < 1 || to > 65535 || from > to) return false;
            ranges._ranges.Add((from, to));
        }
        return ranges._ranges.Count > 0;
    }
}
