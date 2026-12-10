using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Kanso.Model;

namespace Kanso.Core;

// A .kanso package is a zip (or an unpacked folder) holding one or more named configurations.
//
//   Version 1 (single layout, still read and written):  layout.json, settings.json
//   Version 2 (several configurations):
//       manifest.json                     names, default, selection rules
//       configs/<name>/layout.json
//       configs/<name>/settings.json      (optional)
//       layout.json, settings.json        copy of the default configuration, so older Kanso builds
//                                         can still import the package as a single layout.

public sealed class PackageManifest
{
    public int FormatVersion { get; set; } = 2;
    public string? Default { get; set; }
    public List<PackageConfig> Configs { get; set; } = new();
    /// <summary>Checked top to bottom; the first rule that matches picks the configuration.</summary>
    public List<SelectionRule> Selection { get; set; } = new();
}

public sealed class PackageConfig
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Folder inside the package, e.g. "configs/Sales".</summary>
    public string Folder { get; set; } = "";
}

/// <summary>
/// Picks a configuration. Every list that is not empty must match (AND); inside one list any pattern may
/// match (OR). Patterns accept * and ? wildcards and are case-insensitive. A rule with no lists matches everyone.
/// </summary>
public sealed class SelectionRule
{
    public string Config { get; set; } = "";
    public List<string> Users { get; set; } = new();
    public List<string> Computers { get; set; } = new();
    public List<string> Groups { get; set; } = new();
}

public sealed class ConfigData
{
    public string LayoutJson { get; set; } = "";
    public string? SettingsJson { get; set; }
}

/// <summary>Who is asking: used to evaluate selection rules. Injectable for testing.</summary>
public sealed class SelectionContext
{
    public string User { get; init; } = "";
    public string? Domain { get; init; }
    public string Computer { get; init; } = "";
    public List<string> Groups { get; init; } = new();

    public static SelectionContext Current()
    {
        string user = Environment.UserName, domain = Environment.UserDomainName;
        var groups = new List<string>();
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var name = id.Name;
            int slash = name.IndexOf('\\');
            if (slash > 0) { domain = name[..slash]; user = name[(slash + 1)..]; }
            if (id.Groups != null)
                foreach (var g in id.Groups)
                {
                    groups.Add(g.Value); // SID string
                    try { if (g.Translate(typeof(NTAccount)) is NTAccount nt) groups.Add(nt.Value); } catch { }
                }
        }
        catch { }
        return new SelectionContext { User = user, Domain = domain, Computer = Environment.MachineName, Groups = groups };
    }

    IEnumerable<string> UserNames()
    {
        yield return User;
        if (!string.IsNullOrEmpty(Domain)) yield return Domain + "\\" + User;
    }

    IEnumerable<string> GroupNames()
    {
        foreach (var g in Groups)
        {
            yield return g;
            int slash = g.IndexOf('\\');
            if (slash > 0) yield return g[(slash + 1)..];
        }
    }

    public bool Matches(SelectionRule r) =>
        (r.Users.Count == 0 || r.Users.Any(p => UserNames().Any(n => Wildcard.IsMatch(p, n)))) &&
        (r.Computers.Count == 0 || r.Computers.Any(p => Wildcard.IsMatch(p, Computer))) &&
        (r.Groups.Count == 0 || r.Groups.Any(p => GroupNames().Any(n => Wildcard.IsMatch(p, n))));

    public override string ToString() => $"user={(Domain != null ? Domain + "\\" : "")}{User} computer={Computer} groups={Groups.Count}";
}

public static class Wildcard
{
    const int MaxCache = 1024;
    static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(200);
    static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    public static bool IsMatch(string pattern, string text)
    {
        pattern = pattern.Trim();
        if (pattern.Length == 0) return false;
        if (!Cache.TryGetValue(pattern, out var rx))
        {
            var regexPattern = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            rx = new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
            if (Cache.Count < MaxCache)
                Cache.TryAdd(pattern, rx);
        }
        try { return rx.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}

public sealed class KansoPackage
{
    public const string DefaultConfigName = "Default";

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public PackageManifest Manifest { get; private set; } = new();
    /// <summary>Configuration data by name (case-insensitive).</summary>
    public Dictionary<string, ConfigData> Configs { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>True when the package was a version 1 single-layout file.</summary>
    public bool IsLegacy { get; private set; }

    public IEnumerable<string> ConfigNames => Manifest.Configs.Select(c => c.Name);

    // ---- Reading -----------------------------------------------------------------------------

    /// <summary>Loads a package from a .kanso zip or from an unpacked folder.</summary>
    public static KansoPackage Load(string path)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(path))
        {
            foreach (var f in Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories))
                files[Path.GetRelativePath(path, f).Replace('\\', '/')] = File.ReadAllText(f);
        }
        else
        {
            const int MaxEntries = 512;
            const long MaxTotalBytes = 64L * 1024 * 1024;
            long totalBytes = 0;
            int jsonEntries = 0;
            var buf = new byte[16 * 1024];
            using var zip = ZipFile.OpenRead(path);
            foreach (var e in zip.Entries)
            {
                if (!e.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                if (files.Count >= MaxEntries || jsonEntries >= MaxEntries)
                    throw new InvalidDataException($"Package exceeds maximum of {MaxEntries} JSON entries.");
                jsonEntries++;
                using var src = e.Open();
                using var ms = new MemoryStream();
                int read;
                while ((read = src.Read(buf, 0, buf.Length)) > 0)
                {
                    totalBytes += read;
                    if (totalBytes > MaxTotalBytes)
                        throw new InvalidDataException($"Package exceeds maximum decompressed size of {MaxTotalBytes} bytes.");
                    ms.Write(buf, 0, read);
                }
                ms.Position = 0;
                using var r = new StreamReader(ms, Encoding.UTF8);
                files[e.FullName.Replace('\\', '/')] = r.ReadToEnd();
            }
        }
        return FromFiles(files);
    }

    static KansoPackage FromFiles(Dictionary<string, string> files)
    {
        var pkg = new KansoPackage();
        if (files.TryGetValue("manifest.json", out var mtext))
        {
            pkg.Manifest = JsonSerializer.Deserialize<PackageManifest>(mtext, Json) ?? new PackageManifest();
            pkg.Manifest.Configs ??= new();
            pkg.Manifest.Selection ??= new();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in pkg.Manifest.Configs.ToList())
            {
                if (c == null || c.Name == null)
                {
                    pkg.Manifest.Configs.Remove(c!);
                    continue;
                }
                string folder = (c.Folder ?? "").Trim('/', '\\').Replace('\\', '/');
                string prefix = folder.Length > 0 ? folder + "/" : "";
                if (!files.TryGetValue(prefix + "layout.json", out var layout))
                {
                    pkg.Manifest.Configs.Remove(c); // listed but missing: ignore it
                    continue;
                }
                if (!seen.Add(c.Name))
                {
                    pkg.Manifest.Configs.Remove(c); // duplicate config name: keep first
                    continue;
                }
                files.TryGetValue(prefix + "settings.json", out var settings);
                pkg.Configs[c.Name] = new ConfigData { LayoutJson = layout, SettingsJson = settings };
            }
        }
        else if (files.TryGetValue("layout.json", out var layout))
        {
            pkg.IsLegacy = true;
            files.TryGetValue("settings.json", out var settings);
            pkg.Manifest = new PackageManifest { Default = DefaultConfigName };
            pkg.Manifest.Configs.Add(new PackageConfig { Name = DefaultConfigName, Folder = "" });
            pkg.Configs[DefaultConfigName] = new ConfigData { LayoutJson = layout, SettingsJson = settings };
        }
        else throw new InvalidDataException("Not a Kanso package: no manifest.json or layout.json found.");
        return pkg;
    }

    // ---- Choosing ----------------------------------------------------------------------------

    /// <summary>
    /// Picks the configuration to apply: an explicit name first, then the selection rules, then the
    /// package default, then the first configuration. Returns null (with a reason) if nothing fits.
    /// </summary>
    public string? Choose(string? explicitName, SelectionContext ctx, out string reason)
    {
        if (!string.IsNullOrWhiteSpace(explicitName))
        {
            var hit = Manifest.Configs.FirstOrDefault(c => string.Equals(c.Name, explicitName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (hit != null) { reason = "requested by name"; return hit.Name; }
            reason = $"the package has no configuration named \"{explicitName}\" (it has: {string.Join(", ", ConfigNames)})";
            return null;
        }
        for (int i = 0; i < Manifest.Selection.Count; i++)
        {
            var r = Manifest.Selection[i];
            if (!Configs.ContainsKey(r.Config) || !ctx.Matches(r)) continue;
            reason = $"selection rule #{i + 1} matched";
            return Manifest.Configs.First(c => string.Equals(c.Name, r.Config, StringComparison.OrdinalIgnoreCase)).Name;
        }
        if (Manifest.Default != null && Configs.ContainsKey(Manifest.Default))
        {
            reason = "package default";
            return Manifest.Configs.First(c => string.Equals(c.Name, Manifest.Default, StringComparison.OrdinalIgnoreCase)).Name;
        }
        if (Manifest.Configs.Count > 0) { reason = "first configuration"; return Manifest.Configs[0].Name; }
        reason = "the package contains no configurations";
        return null;
    }

    // ---- Editing & writing -------------------------------------------------------------------

    public void SetConfig(string name, string layoutJson, string? settingsJson, string? description = null)
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("A configuration needs a name.");
        var existing = Manifest.Configs.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing == null)
        {
            existing = new PackageConfig { Name = name };
            Manifest.Configs.Add(existing);
        }
        existing.Folder = "configs/" + SafeFolder(name);
        if (description != null) existing.Description = description;
        Configs.Remove(name);
        Configs[existing.Name] = new ConfigData { LayoutJson = layoutJson, SettingsJson = settingsJson };
        Manifest.Default ??= existing.Name;
        IsLegacy = false;
    }

    public bool RemoveConfig(string name)
    {
        int n = Manifest.Configs.RemoveAll(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        Configs.Remove(name);
        if (string.Equals(Manifest.Default, name, StringComparison.OrdinalIgnoreCase)) Manifest.Default = Manifest.Configs.FirstOrDefault()?.Name;
        return n > 0;
    }

    static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    static string SafeFolder(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => bad.Contains(c) || c == '/' ? '_' : c).ToArray()).Trim('.', ' ');
        if (s.Length == 0) return "config";
        int dot = s.IndexOf('.');
        string stem = (dot >= 0 ? s[..dot] : s).TrimEnd(' ');
        return ReservedDeviceNames.Contains(stem) ? "_" + s : s;
    }

    /// <summary>Writes the package as a version 2 zip (plus root copies of the default configuration).</summary>
    public void Save(string zipPath)
    {
        // Make folder names unique (two names may sanitize to the same folder).
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in Manifest.Configs)
        {
            string baseFolder = "configs/" + SafeFolder(c.Name), folder = baseFolder;
            for (int i = 2; !used.Add(folder); i++) folder = baseFolder + "-" + i;
            c.Folder = folder;
        }
        Manifest.FormatVersion = 2;
        if (Manifest.Default == null || !Configs.ContainsKey(Manifest.Default)) Manifest.Default = Manifest.Configs.FirstOrDefault()?.Name;

        string tmp = zipPath + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            void Put(string name, string text)
            {
                var e = zip.CreateEntry(name);
                using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                w.Write(text);
            }
            Put("manifest.json", JsonSerializer.Serialize(Manifest, Json));
            foreach (var c in Manifest.Configs)
            {
                var d = Configs[c.Name];
                Put(c.Folder + "/layout.json", d.LayoutJson);
                if (d.SettingsJson != null) Put(c.Folder + "/settings.json", d.SettingsJson);
            }
            if (Manifest.Default != null && Configs.TryGetValue(Manifest.Default, out var def))
            {
                Put("layout.json", def.LayoutJson);
                if (def.SettingsJson != null) Put("settings.json", def.SettingsJson);
            }
        }
        File.Move(tmp, zipPath, true);
    }
}

/// <summary>Loads the central configuration named by the ConfigPath policy at startup.</summary>
public static class Deployment
{
    public sealed class State
    {
        public string? Source { get; set; }
        public DateTime SourceTimeUtc { get; set; }
        public string? Config { get; set; }
        public DateTime AppliedAt { get; set; }
        public string? Result { get; set; }
    }

    static string StatePath(Store store) => Path.Combine(store.Dir, "deployment.json");

    public static State? ReadState(Store store)
    {
        try { return File.Exists(StatePath(store)) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath(store)), KansoPackage.Json) : null; }
        catch { return null; }
    }

    static void WriteState(Store store, State s) => File.WriteAllText(StatePath(store), JsonSerializer.Serialize(s, KansoPackage.Json));

    /// <summary>
    /// Resolves ConfigPath to a package. A file is used as is. A folder is used as an unpacked package if it
    /// holds manifest.json or layout.json; otherwise the folder is searched for "&lt;ConfigName&gt;.kanso",
    /// then "Kanso.kanso", then the most recently changed *.kanso.
    /// </summary>
    public static string? Resolve(string configPath, string? configName)
    {
        if (File.Exists(configPath)) return configPath;
        if (!Directory.Exists(configPath)) return null;
        if (File.Exists(Path.Combine(configPath, "manifest.json")) || File.Exists(Path.Combine(configPath, "layout.json"))) return configPath;
        if (configName != null && File.Exists(Path.Combine(configPath, configName + ".kanso"))) return Path.Combine(configPath, configName + ".kanso");
        if (File.Exists(Path.Combine(configPath, "Kanso.kanso"))) return Path.Combine(configPath, "Kanso.kanso");
        return new DirectoryInfo(configPath).EnumerateFiles("*.kanso").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
    }

    static DateTime SourceTime(string path) =>
        Directory.Exists(path)
            ? new DirectoryInfo(path).EnumerateFiles("*.json", SearchOption.AllDirectories).Select(f => f.LastWriteTimeUtc).DefaultIfEmpty(DateTime.MinValue).Max()
            : File.GetLastWriteTimeUtc(path);

    /// <summary>
    /// Applies the central configuration if the policy asks for one and it is due: always when
    /// ReapplyConfigAtLogon is on; otherwise on first run, when the source changed, or when it is newer
    /// than the copy applied last time. Returns a one-line status (also logged), or null without a policy.
    /// </summary>
    public static string? ApplyAtStartup(Store store, Policy policy, SelectionContext? ctx = null, bool force = false)
    {
        var cp = policy.ConfigPath;
        if (cp == null) return null;
        string msg;
        try
        {
            var src = Resolve(cp, policy.ConfigName);
            if (src == null) msg = $"central configuration not reachable: {cp} (keeping the local layout)";
            else
            {
                var time = SourceTime(src);
                var st = ReadState(store);
                bool due = force || policy.ReapplyConfigAtLogon || st == null ||
                           !string.Equals(st.Source, src, StringComparison.OrdinalIgnoreCase) ||
                           !string.Equals(st.Config ?? "", policy.ConfigName ?? st.Config ?? "", StringComparison.OrdinalIgnoreCase) ||
                           time > st.SourceTimeUtc;
                if (!due) msg = $"central configuration up to date ({src}, applied {st!.AppliedAt:s})";
                else
                {
                    // Re-applied at every logon: local changes are discarded by design, so don't pile up snapshots.
                    var r = store.ImportPackage(src, policy.ConfigName, ctx, snapshot: !policy.ReapplyConfigAtLogon || force);
                    msg = r.Ok ? $"applied central configuration \"{r.Config}\" from {src}" : $"could not apply {src}: {r.Message}";
                    if (r.Ok) WriteState(store, new State { Source = src, SourceTimeUtc = time, Config = r.Config, AppliedAt = DateTime.Now, Result = r.Message });
                }
            }
        }
        catch (Exception ex) { msg = $"central configuration failed: {ex.Message}"; }
        store.AppendLog("deployment.log", msg);
        return msg;
    }
}
