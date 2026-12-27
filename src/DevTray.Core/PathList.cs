using System.Text;
using System.Text.RegularExpressions;

namespace DevTray.Core;

public enum PathIssue { None, Missing, Duplicate, InSystemPath, UnknownVariable, NotChecked }

public sealed record PathDiff(IReadOnlyList<string> Removed, IReadOnlyList<string> Added, bool Reordered);

public static partial class PathList
{
    /// <summary>세미콜론으로 나눈다. 따옴표 안의 세미콜론은 유지하고 빈 항목은 버린다.</summary>
    public static List<string> Split(string value)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in value + ";")
        {
            if (c == '"') quoted = !quoted;
            if (c == ';' && !quoted)
            {
                if (!string.IsNullOrWhiteSpace(current.ToString())) result.Add(current.ToString());
                current.Clear();
            }
            else current.Append(c);
        }
        // 닫히지 않은 따옴표: 내용을 잃지 않도록 마지막에 덧붙인 세미콜론만 뺀다.
        if (current.Length > 1) result.Add(current.ToString(0, current.Length - 1));
        return result;
    }

    public static string Join(IEnumerable<string> entries) => string.Join(';', entries);

    public static string Expand(string text, IReadOnlyDictionary<string, string> vars)
    {
        for (var i = 0; i < 5; i++)
        {
            var next = Variable().Replace(text, m => vars.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);
            if (next == text) break;
            text = next;
        }
        return text;
    }

    public static string Normalize(string entry, IReadOnlyDictionary<string, string> vars)
    {
        var path = Expand(entry, vars).Replace("\"", "").Trim().Replace('/', '\\');
        try { if (Path.IsPathFullyQualified(path)) path = Path.GetFullPath(path); } catch (ArgumentException) { }
        return path.TrimEnd('\\').ToUpperInvariant();
    }

    public static List<PathIssue> Analyze(IReadOnlyList<string> entries, IReadOnlyDictionary<string, string> vars,
        IEnumerable<string>? systemEntries = null)
    {
        var system = (systemEntries ?? []).Select(e => Normalize(e, vars)).ToHashSet();
        var seen = new HashSet<string>();
        return entries.Select(e =>
        {
            var key = Normalize(e, vars);
            if (!seen.Add(key)) return PathIssue.Duplicate;
            if (Variable().IsMatch(key)) return PathIssue.UnknownVariable;
            if (IsNetwork(key)) return PathIssue.NotChecked;
            if (!Directory.Exists(key + "\\")) return PathIssue.Missing;
            return system.Contains(key) ? PathIssue.InSystemPath : PathIssue.None;
        }).ToList();
    }

    public static PathDiff Diff(IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        var removed = Subtract(before, after);
        var added = Subtract(after, before);
        return new(removed, added, !Subtract(before, removed).SequenceEqual(Subtract(after, added)));
    }

    static List<string> Subtract(IEnumerable<string> from, IEnumerable<string> items)
    {
        var left = from.ToList();
        foreach (var item in items) if (left.LastIndexOf(item) is >= 0 and var i) left.RemoveAt(i);
        return left;
    }

    // 연결이 끊긴 네트워크 경로는 확인에 수십 초가 걸릴 수 있어 검사하지 않는다.
    static bool IsNetwork(string path)
    {
        if (path.StartsWith(@"\\")) return true;
        if (path.Length < 2 || path[1] != ':' || !char.IsAsciiLetter(path[0])) return false;
        return new DriveInfo(path[..1]).DriveType == DriveType.Network;
    }

    [GeneratedRegex("%([^%]+)%")] private static partial Regex Variable();
}
