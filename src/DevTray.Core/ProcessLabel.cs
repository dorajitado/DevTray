using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DevTray.Core;

/// <param name="Title">스크립트 이름이나 프로그램 이름.</param>
/// <param name="Folder">스크립트가 있는 폴더. 일반 프로그램이면 null.</param>
public sealed record ProcessLabel(string Title, string? Folder)
{
    static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
        { "python", "pythonw", "py", "node", "bun", "deno", "ruby", "php", "java", "javaw", "dotnet" };
    // 다음 인자를 값으로 쓰는 옵션
    static readonly HashSet<string> WithValue = ["-X", "-W", "-r", "--require", "--import", "--loader", "-cp", "-classpath", "--class-path"];
    static readonly ConcurrentDictionary<string, string> Descriptions = new(StringComparer.OrdinalIgnoreCase);

    public static ProcessLabel For(int pid, string name, string? path, string? commandLine)
    {
        if (commandLine is not null && IsInterpreter(name) && Script(Split(commandLine)) is { } script)
        {
            var full = script;
            if (!System.IO.Path.IsPathFullyQualified(full) && ProcessTools.WorkingFolder(pid) is { } cwd) full = System.IO.Path.Combine(cwd, script);
            var folder = System.IO.Path.IsPathFullyQualified(full) ? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(full)) : null;
            return new(System.IO.Path.GetFileName(script), folder);
        }
        return new(path is null ? name : Descriptions.GetOrAdd(path, p => Describe(p) ?? name), null);
    }

    static bool IsInterpreter(string name)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        return Interpreters.Contains(stem) || Interpreters.Contains(stem.TrimEnd('.', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9'));
    }

    /// <summary>실행한 스크립트나 모듈. 찾지 못하면 null.</summary>
    public static string? Script(IReadOnlyList<string> args)
    {
        for (var i = 1; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-m" or "-jar") return i + 1 < args.Count ? args[i + 1] : null;
            if (a is "-c" or "-e" or "-p" or "--eval" or "--print" or "-") return null;
            if (WithValue.Contains(a)) i++;
            else if (a != "" && a[0] != '-') return a.IndexOfAny(System.IO.Path.GetInvalidPathChars()) < 0 ? a : null;
        }
        return null;
    }

    static string? Describe(string path)
    {
        try { return FileVersionInfo.GetVersionInfo(path).FileDescription is { } d && !string.IsNullOrWhiteSpace(d) ? d.Trim() : null; }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { return null; }
    }

    public static string[] Split(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return [];
        var argv = CommandLineToArgvW(commandLine, out var count);
        if (argv == 0) return [];
        try { return Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!).ToArray(); }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern nint CommandLineToArgvW(string line, out int count);
    [DllImport("kernel32")] static extern nint LocalFree(nint p);
}
