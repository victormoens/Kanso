using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Kanso.Model;
using Kanso.Shell;

namespace Kanso.Core;

/// <summary>Decides which panel a desktop item belongs to, based on the user's rules.</summary>
public static class RuleEngine
{
    public static readonly Dictionary<string, string[]> KindExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Image"] = new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".svg", ".ico", ".raw", ".psd" },
        ["Video"] = new[] { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".flv" },
        ["Audio"] = new[] { ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".opus" },
        ["Document"] = new[] { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".rtf", ".odt", ".ods", ".odp", ".md", ".csv", ".epub" },
        ["Archive"] = new[] { ".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz", ".iso", ".cab" },
        ["Code"] = new[] { ".cs", ".js", ".ts", ".py", ".java", ".c", ".cpp", ".h", ".json", ".xml", ".html", ".css", ".ps1", ".bat", ".sh", ".sql" },
        ["Application"] = new[] { ".exe", ".msi", ".appref-ms", ".url", ".com" },
    };

    public static readonly string[] Kinds = { "Folder", "Shortcut", "Application", "Image", "Video", "Audio", "Document", "Archive", "Code" };

    public static string? Match(IEnumerable<Rule> rules, ShellEntry e, DesktopLayout layout)
    {
        foreach (var r in rules)
        {
            if (!r.Enabled || r.Conditions.Count == 0 || layout.FindTab(r.TargetTabId) is not { Kind: TabKind.Items }) continue;
            bool ok = r.MatchAll ? r.Conditions.All(c => Eval(c, e)) : r.Conditions.Any(c => Eval(c, e));
            if (ok) return r.TargetTabId;
        }
        return null;
    }

    /// <summary>Evaluates a condition list with rule semantics (an empty list never matches).</summary>
    public static bool Matches(IReadOnlyCollection<RuleCondition> conditions, bool matchAll, ShellEntry e) =>
        conditions.Count > 0 && (matchAll ? conditions.All(c => Eval(c, e)) : conditions.Any(c => Eval(c, e)));

    public static bool IsKind(ShellEntry e, string kind)
    {
        switch (kind)
        {
            case "Folder": return e.IsFolder;
            case "Shortcut": return e.IsLink || e.Extension == ".url";
            case "Application":
                if (e.Extension is ".exe" or ".msi" or ".appref-ms") return true;
                if (e.IsLink && e.IsFileSystem)
                {
                    var t = ShellEnumerator.GetShortcutTarget(e.ParsingName);
                    return t != null && t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                }
                return false;
            default:
                return KindExtensions.TryGetValue(kind, out var exts) && exts.Contains(e.Extension);
        }
    }

    static bool Eval(RuleCondition c, ShellEntry e)
    {
        string v = c.Value.Trim();
        switch (c.Field)
        {
            case RuleField.Name:
                return Split(v).Any(p =>
                {
                    try
                    {
                        var rx = Glob(p);
                        return rx.IsMatch(e.DisplayName) || rx.IsMatch(e.FileName);
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        return false;
                    }
                });
            case RuleField.Extension:
                return Split(v).Select(x => x.StartsWith('.') ? x : "." + x).Contains(e.Extension, StringComparer.OrdinalIgnoreCase);
            case RuleField.Kind:
                return Split(v).Any(k => IsKind(e, k));
            case RuleField.ShortcutTarget:
                if (!e.IsLink || !e.IsFileSystem) return false;
                var target = ShellEnumerator.GetShortcutTarget(e.ParsingName) ?? "";
                return Split(v).Any(p => target.Contains(p, StringComparison.OrdinalIgnoreCase));
            case RuleField.ModifiedWithinDays:
                return int.TryParse(v, out var d1) && e.Modified != DateTime.MinValue && (DateTime.Now - e.Modified).TotalDays <= d1;
            case RuleField.ModifiedOlderThanDays:
                return int.TryParse(v, out var d2) && e.Modified != DateTime.MinValue && (DateTime.Now - e.Modified).TotalDays > d2;
        }
        return false;
    }

    static IEnumerable<string> Split(string v) => v.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    const int MaxGlobCache = 1024;
    static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);
    static readonly ConcurrentDictionary<string, Regex> GlobCache = new(StringComparer.Ordinal);

    static Regex Glob(string pattern)
    {
        if (!pattern.Contains('*') && !pattern.Contains('?')) pattern = "*" + pattern + "*";
        if (GlobCache.TryGetValue(pattern, out var cached)) return cached;
        var rx = new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        if (GlobCache.Count < MaxGlobCache)
            GlobCache.TryAdd(pattern, rx);
        return rx;
    }

    public static IEnumerable<ShellEntry> Sort(IEnumerable<ShellEntry> items, SortBy by, bool desc)
    {
        IOrderedEnumerable<ShellEntry> q = items.OrderBy(e => e.IsVirtual ? 0 : 1); // system icons first, like Explorer
        q = by switch
        {
            SortBy.Type => q.ThenBy(e => e.IsFolder ? 0 : 1).ThenBy(e => e.Extension).ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            SortBy.Size => q.ThenBy(e => e.IsFolder ? 0 : 1).ThenBy(e => e.Size),
            SortBy.Date => q.ThenBy(e => e.Modified),
            _ => q.ThenBy(e => e.IsFolder ? 0 : 1).ThenBy(e => e.DisplayName, NaturalComparer.Instance),
        };
        var list = q.ToList();
        if (desc && by != SortBy.Manual)
        {
            var sys = list.Where(e => e.IsVirtual).ToList();
            list = sys.Concat(list.Where(e => !e.IsVirtual).Reverse()).ToList();
        }
        return list;
    }
}

/// <summary>Explorer-like "natural" string compare (file2 before file10).</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();
    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int StrCmpLogicalW(string a, string b);
    public int Compare(string? a, string? b) => StrCmpLogicalW(a ?? "", b ?? "");
}
