using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DevTray.Core;

/// <summary>GPU가 지원하지 않는 값은 null.</summary>
/// <param name="Shared">전용 VRAM이 아니라 시스템 메모리를 나눠 쓰는 내장 GPU인지.</param>
public sealed record GpuInfo(string Name, ulong TotalBytes, ulong UsedBytes, int? LoadPercent, int? Temperature, double? Watts, double? WattLimit, bool Shared = false)
{
    public double UsedPercent => TotalBytes == 0 ? 0 : UsedBytes * 100.0 / TotalBytes;
}

public sealed record GpuProcess(int Pid, string Name, long Bytes, string? Path, string? CommandLine, long Created, string? ProtectedReason, ProcessLabel Label);

/// <summary>
/// NVIDIA는 NVML에서, 그 밖의 GPU(Intel, AMD)는 DXGI와 Windows 성능 카운터에서 상태를 읽는다. 온도와 전력은 NVML로만 알 수 있다.
/// 프로세스별 사용량은 제조사와 관계없이 성능 카운터에서 읽는다. 한 번에 한 스레드에서만 호출한다.
/// </summary>
public sealed partial class GpuSampler : IDisposable
{
    const long MinBytes = 10 << 20;
    const uint AsDouble = 0x200, AsLarge = 0x400;
    sealed record Device(string Name, nint Nvml, GpuAdapter? Adapter);
    readonly List<Device> _devices = [];
    readonly bool _initialized;
    nint _query, _load, _dedicated, _shared, _processDedicated, _processShared;

    public GpuSampler(bool useNvml = true)
    {
        List<GpuAdapter> adapters;
        try { adapters = GpuAdapter.List(); }
        catch (Exception e) when (e is COMException or InvalidCastException or DllNotFoundException) { adapters = []; }
        try
        {
            _initialized = useNvml && nvmlInit_v2() == 0;
            if (_initialized && nvmlDeviceGetCount_v2(out var count) == 0)
                for (uint i = 0; i < count; i++)
                {
                    if (nvmlDeviceGetHandleByIndex_v2(i, out var d) != 0) continue;
                    var name = new StringBuilder(96);
                    nvmlDeviceGetName(d, name, (uint)name.Capacity);
                    var adapter = adapters.FirstOrDefault(x => x.Name.Equals(name.ToString(), StringComparison.OrdinalIgnoreCase));
                    if (adapter is not null) adapters.Remove(adapter);
                    _devices.Add(new(name.ToString(), d, adapter));
                }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        _devices.AddRange(adapters.OrderByDescending(x => x.DedicatedBytes).Select(x => new Device(x.Name, 0, x)));
    }

    public bool Available => _devices.Count > 0;

    /// <param name="processesOf">프로세스 목록도 읽을 GPU 번호. 필요 없으면 null.</param>
    public (List<GpuInfo> Gpus, List<GpuProcess>? Processes) Read(int? processesOf)
    {
        if (processesOf is not null || _devices.Any(d => d.Nvml == 0)) Collect();
        var gpus = _devices.Select(d => d.Nvml != 0 ? ReadNvml(d) : ReadWindows(d.Adapter!)).ToList();
        return (gpus, processesOf is { } i && i < _devices.Count ? ReadProcesses(_devices[i]) : null);
    }

    static GpuInfo ReadNvml(Device device)
    {
        var d = device.Nvml;
        var memory = new NvmlMemory { Version = (uint)Marshal.SizeOf<NvmlMemory>() | 2 << 24 };
        var rc = nvmlDeviceGetMemoryInfo_v2(d, ref memory);
        if (rc != 0) throw new InvalidOperationException($"NVIDIA 드라이버에서 값을 읽지 못했습니다 (코드 {rc}).");
        return new(device.Name, memory.Total, memory.Used,
            nvmlDeviceGetUtilizationRates(d, out var load) == 0 ? (int)load.Gpu : null,
            nvmlDeviceGetTemperature(d, 0, out var temperature) == 0 ? (int)temperature : null,
            nvmlDeviceGetPowerUsage(d, out var power) == 0 ? power / 1000.0 : null,
            nvmlDeviceGetEnforcedPowerLimit(d, out var limit) == 0 ? limit / 1000.0 : null);
    }

    GpuInfo ReadWindows(GpuAdapter a)
    {
        long Sum(nint counter) => Values(counter, AsLarge).Where(v => Has(v.Instance, a.Luid)).Sum(v => v.Large);
        var shared = a.UsesSharedMemory;
        // 작업 관리자처럼 엔진(3D, 복사, 비디오 등)별로 합한 뒤 가장 바쁜 엔진을 사용률로 본다.
        var engines = Values(_load, AsDouble).Where(v => Has(v.Instance, a.Luid))
            .GroupBy(v => v.Instance[Math.Max(0, v.Instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase))..]).Select(g => g.Sum(v => v.Double)).ToList();
        return new(a.Name, shared ? a.DedicatedBytes + a.SharedBytes : a.DedicatedBytes, (ulong)(Sum(_dedicated) + (shared ? Sum(_shared) : 0)),
            engines.Count == 0 ? null : (int)Math.Round(Math.Clamp(engines.Max(), 0, 100)), null, null, null, shared);
    }

    static bool Has(string instance, string luid) => instance.Contains(luid + "_", StringComparison.OrdinalIgnoreCase);

    /// <summary>GPU 메모리를 10MB 넘게 쓰는 프로세스.</summary>
    List<GpuProcess> ReadProcesses(Device device)
    {
        var values = Values(_processDedicated, AsLarge);
        if (device is { Nvml: 0, Adapter.UsesSharedMemory: true }) values.AddRange(Values(_processShared, AsLarge));
        var bytes = new Dictionary<int, long>();
        foreach (var v in values)
            if ((device.Adapter is null || Has(v.Instance, device.Adapter.Luid)) && Pid().Match(v.Instance) is { Success: true } m)
                bytes[int.Parse(m.Groups[1].Value)] = bytes.GetValueOrDefault(int.Parse(m.Groups[1].Value)) + v.Large;
        var names = ProcessTools.Snapshot().ToDictionary(p => p.Pid, p => p.Name);
        return bytes.Where(b => b.Value >= MinBytes && names.ContainsKey(b.Key)).OrderByDescending(b => b.Value).Select(b =>
        {
            var d = ProcessTools.GetDetails(b.Key);
            var name = names[b.Key];
            return new GpuProcess(b.Key, name, b.Value, d?.Path, d?.CommandLine, d?.Created ?? 0,
                ProcessTools.ProtectedReason(b.Key, name, d?.Path), ProcessLabel.For(b.Key, name, d?.Path, d?.CommandLine));
        }).ToList();
    }

    void Collect()
    {
        if (_query == 0)
        {
            Check(PdhOpenQueryW(null, 0, out var query));
            try
            {
                Check(PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out _processDedicated));
                Check(PdhAddEnglishCounterW(query, @"\GPU Process Memory(*)\Shared Usage", 0, out _processShared));
                if (_devices.Any(d => d.Nvml == 0))
                {
                    Check(PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", 0, out _load));
                    Check(PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", 0, out _dedicated));
                    Check(PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Shared Usage", 0, out _shared));
                }
            }
            catch { PdhCloseQuery(query); throw; }
            _query = query;
        }
        var rc = PdhCollectQueryData(_query);
        if (rc != NoData) Check(rc);
    }

    const uint NoData = 0x800007D5;

    /// <summary>카운터의 모든 인스턴스 값. 사용률은 두 번째 수집부터 나온다.</summary>
    static List<(string Instance, long Large, double Double)> Values(nint counter, uint format)
    {
        const uint moreData = 0x800007D2, invalidData = 0xC0000BC6, invalidStatus = 0xC0000BBA;
        while (true)
        {
            uint size = 0;
            var rc = PdhGetFormattedCounterArrayW(counter, format, ref size, out _, 0);
            if (rc is 0 or NoData or invalidData or invalidStatus) return [];
            if (rc != moreData) Check(rc);
            var buf = Marshal.AllocHGlobal((int)size);
            try
            {
                rc = PdhGetFormattedCounterArrayW(counter, format, ref size, out var count, buf);
                if (rc == moreData) continue;
                if (rc is NoData or invalidData or invalidStatus) return [];
                Check(rc);
                var result = new List<(string, long, double)>();
                for (var i = 0; i < count; i++)
                {
                    var item = buf + i * 24; // PDH_FMT_COUNTERVALUE_ITEM_W (64비트): 이름, 상태, 값
                    if (Marshal.ReadInt32(item, 8) is not (0 or 1)) continue;
                    var raw = Marshal.ReadInt64(item, 16);
                    result.Add((Marshal.PtrToStringUni(Marshal.ReadIntPtr(item))!, raw, format == AsDouble ? BitConverter.Int64BitsToDouble(raw) : raw));
                }
                return result;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    static void Check(uint rc) { if (rc != 0) throw new Win32Exception((int)rc, $"GPU 성능 카운터를 읽지 못했습니다 (0x{rc:X8})."); }

    public void Dispose()
    {
        if (_query != 0) PdhCloseQuery(_query);
        _query = 0;
        if (_initialized) nvmlShutdown();
        _devices.Clear();
    }

    [GeneratedRegex(@"^pid_(\d+)_")] private static partial Regex Pid();

    [StructLayout(LayoutKind.Sequential)] struct NvmlMemory { public uint Version; public ulong Total, Reserved, Free, Used; }
    [StructLayout(LayoutKind.Sequential)] struct NvmlLoad { public uint Gpu, Memory; }

    const string Nvml = "nvml.dll";
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlInit_v2();
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlShutdown();
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetHandleByIndex_v2(uint i, out nint device);
    [DllImport(Nvml, CharSet = CharSet.Ansi), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetName(nint d, StringBuilder name, uint length);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetMemoryInfo_v2(nint d, ref NvmlMemory m);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetUtilizationRates(nint d, out NvmlLoad load);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetTemperature(nint d, int sensor, out uint value);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetPowerUsage(nint d, out uint milliwatts);
    [DllImport(Nvml), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int nvmlDeviceGetEnforcedPowerLimit(nint d, out uint milliwatts);
    [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? source, nint user, out nint query);
    [DllImport("pdh", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
    [DllImport("pdh")] static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh")] static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, nint items);
    [DllImport("pdh")] static extern uint PdhCloseQuery(nint query);
}

/// <summary>기준을 넘는 순간에만 알린다. 기준 근처에서 오르내려도 반복하지 않도록 5%p 내려가야 다시 알리고, 10분 간격을 둔다.</summary>
public sealed class VramAlert
{
    bool _above;
    DateTime _last = DateTime.MinValue;

    public bool ShouldNotify(double percent, int threshold, DateTime now)
    {
        if (percent < threshold - 5) _above = false;
        if (percent < threshold || _above) return false;
        _above = true;
        if (now - _last < TimeSpan.FromMinutes(10)) return false;
        _last = now;
        return true;
    }
}
