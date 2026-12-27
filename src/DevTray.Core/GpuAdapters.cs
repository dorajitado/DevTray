using System.Runtime.InteropServices;

namespace DevTray.Core;

/// <param name="Luid">성능 카운터 인스턴스 이름에 들어가는 형식(luid_0x00000000_0x0000D9E4).</param>
public sealed record GpuAdapter(string Name, string Luid, ulong DedicatedBytes, ulong SharedBytes)
{
    /// <summary>내장 GPU는 전용 메모리가 거의 없고 시스템 메모리를 나눠 쓴다.</summary>
    public bool UsesSharedMemory => DedicatedBytes < 1UL << 30;

    /// <summary>DXGI가 알려주는 실제 GPU. 소프트웨어 렌더러는 뺀다.</summary>
    public static List<GpuAdapter> List()
    {
        var list = new List<GpuAdapter>();
        var iid = typeof(IFactory1).GUID;
        if (CreateDXGIFactory1(ref iid, out var factory) != 0) return list;
        try
        {
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter) == 0; i++)
                try
                {
                    if (adapter.GetDesc1(out var d) != 0 || (d.Flags & 2) != 0 || d.VendorId == 0x1414) continue;
                    var luid = $"luid_0x{d.LuidHigh:X8}_0x{d.LuidLow:X8}";
                    if (list.All(a => a.Luid != luid)) list.Add(new(d.Description, luid, d.DedicatedVideo, d.SharedSystem));
                }
                finally { Marshal.ReleaseComObject(adapter); }
        }
        finally { Marshal.ReleaseComObject(factory); }
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Desc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideo, DedicatedSystem, SharedSystem;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    // 쓰지 않는 메서드도 vtable 순서를 맞추려고 자리를 둔다.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFactory1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint i, out IAdapter1 adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAdapter1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out Desc1 desc);
    }

    [DllImport("dxgi")] static extern int CreateDXGIFactory1(ref Guid iid, out IFactory1 factory);
}
