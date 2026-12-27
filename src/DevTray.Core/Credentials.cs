using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DevTray.Core;

/// <summary>Windows 자격 증명 관리자. 같은 Windows 계정의 다른 프로그램도 읽을 수 있다.</summary>
public static class Credentials
{
    const int NotFound = 1168;
    static string Target(string id) => "DevTray/ssh/" + id;

    public static void Save(string id, string user, string password)
    {
        var blob = Marshal.StringToCoTaskMemUni(password);
        try
        {
            var c = new Credential { Type = 1, Target = Target(id), User = user, Blob = blob, BlobSize = password.Length * 2, Persist = 2 };
            if (!CredWriteW(ref c, 0)) throw new Win32Exception();
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }

    public static string? Read(string id)
    {
        if (!CredReadW(Target(id), 1, 0, out var p)) return Marshal.GetLastWin32Error() == NotFound ? null : throw new Win32Exception();
        try { var c = Marshal.PtrToStructure<Credential>(p); return Marshal.PtrToStringUni(c.Blob, c.BlobSize / 2); }
        finally { CredFree(p); }
    }

    public static void Delete(string id)
    {
        if (!CredDeleteW(Target(id), 1, 0) && Marshal.GetLastWin32Error() != NotFound) throw new Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public int Flags, Type;
        public string Target;
        public string? Comment;
        public long LastWritten;
        public int BlobSize;
        public nint Blob;
        public int Persist, AttributeCount;
        public nint Attributes;
        public string? Alias;
        public string? User;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredWriteW(ref Credential c, int flags);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredReadW(string target, int type, int flags, out nint c);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredDeleteW(string target, int type, int flags);
    [DllImport("advapi32")] static extern void CredFree(nint p);
}
