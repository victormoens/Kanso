using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kanso.Model;

/// <summary>Loads and saves settings, layouts and snapshots as JSON under %APPDATA%\Kanso.</summary>
public sealed class Store
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Dir { get; }
    public string SnapshotDir => Path.Combine(Dir, "Snapshots");
    string SettingsPath => Path.Combine(Dir, "settings.json");
    string LayoutPath => Path.Combine(Dir, "layout.json");

    public AppSettings Settings { get; private set; } = new();
    public LayoutFile Layouts { get; private set; } = new();

    static readonly object LogLock = new();

    public Store() : this(DefaultDir) { }

    public Store(string dir)
    {
        Dir = dir;
        Directory.CreateDirectory(Dir);
        Directory.CreateDirectory(SnapshotDir);
    }

    /// <summary>The data folder: a "data" folder next to the exe wins (portable mode), else %APPDATA%\Kanso.</summary>
    public static string DefaultDir
    {
        get
        {
            string exeDir = AppContext.BaseDirectory;
            return Directory.Exists(Path.Combine(exeDir, "data"))
                ? Path.Combine(exeDir, "data")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kanso");
        }
    }

    public void Load()
    {
        Settings = Read<AppSettings>(SettingsPath) ?? new AppSettings();
        Layouts = Read<LayoutFile>(LayoutPath) ?? new LayoutFile();
        SanitizeLayoutFile(Layouts);
    }

    internal static void SanitizeLayoutFile(LayoutFile lf)
    {
        lf.Layouts ??= new();
        foreach (var key in lf.Layouts.Keys.ToList())
            lf.Layouts[key] ??= new DesktopLayout();
        foreach (var l in lf.Layouts.Values)
        {
            l.Panels ??= new();
            l.Panels.RemoveAll(f => f == null);
            l.FreeIcons = new Dictionary<string, IconPos>(l.FreeIcons ?? new(), StringComparer.OrdinalIgnoreCase);
            l.Pages = new Dictionary<string, PageState>(l.Pages ?? new(), StringComparer.OrdinalIgnoreCase);
            foreach (var f in l.Panels)
            {
                f.Tabs ??= new();
                f.Tabs.RemoveAll(t => t == null);
                if (f.Tabs.Count == 0) f.Tabs.Add(new PanelTab());
                foreach (var t in f.Tabs) t.Items ??= new();
                f.ActiveTab = Math.Clamp(f.ActiveTab, 0, f.Tabs.Count - 1);
                if (!double.IsFinite(f.X)) f.X = 0;
                if (!double.IsFinite(f.Y)) f.Y = 0;
                f.Width = double.IsFinite(f.Width) ? Math.Max(120, f.Width) : 340;
                f.Height = double.IsFinite(f.Height) ? Math.Max(70, f.Height) : 220;
            }
        }
    }

    public void SaveSettings() => Write(SettingsPath, Settings);
    public void SaveLayout() => Write(LayoutPath, Layouts);

    static T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null; }
        catch
        {
            try { File.Copy(path, path + ".corrupt", true); } catch { }
            return null;
        }
    }

    static void Write<T>(string path, T value)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, true);
    }

    // ---- Snapshots ------------------------------------------------------------------------

    public sealed record SnapshotInfo(string Path, DateTime Time, string Label);

    public SnapshotInfo TakeSnapshot(string? label = null)
    {
        SaveLayout();
        string name = DateTime.Now.ToString("yyyyMMdd-HHmmss") + (string.IsNullOrWhiteSpace(label) ? "" : "-" + Sanitize(label)) + ".json";
        string path = Path.Combine(SnapshotDir, name);
        File.Copy(LayoutPath, path, true);
        return new SnapshotInfo(path, DateTime.Now, label ?? "");
    }

    public List<SnapshotInfo> ListSnapshots() =>
        Directory.GetFiles(SnapshotDir, "*.json")
            .Select(p =>
            {
                string n = Path.GetFileNameWithoutExtension(p);
                string label = n.Length > 15 ? n[16..] : "";
                return new SnapshotInfo(p, File.GetLastWriteTime(p), label);
            })
            .OrderByDescending(s => s.Time).ToList();

    public bool RestoreSnapshot(string path)
    {
        var lf = Read<LayoutFile>(path);
        if (lf == null) return false;
        SanitizeLayoutFile(lf);
        TakeSnapshot("before-restore");
        Layouts = lf;
        SaveLayout();
        return true;
    }

    /// <summary>Daily automatic backup, keeping the most recent 14.</summary>
    public void AutoBackup()
    {
        var autos = ListSnapshots().Where(s => s.Label == "auto").ToList();
        if (autos.Count == 0 || (DateTime.Now - autos[0].Time).TotalHours >= 24) TakeSnapshot("auto");
        foreach (var old in ListSnapshots().Where(s => s.Label == "auto").Skip(14))
            try { File.Delete(old.Path); } catch { }
    }

    public void Export(string zipPath)
    {
        SaveLayout(); SaveSettings();
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create);
        zip.CreateEntryFromFile(LayoutPath, "layout.json");
        zip.CreateEntryFromFile(SettingsPath, "settings.json");
    }

    /// <summary>
    /// Exports the current layout and settings as a named configuration of a multi-configuration package.
    /// With <paramref name="append"/>, an existing package keeps its other configurations (a version 1
    /// file becomes the configuration "Default").
    /// </summary>
    public void ExportConfig(string zipPath, string name, bool append, string? description = null)
    {
        SaveLayout(); SaveSettings();
        var pkg = append && File.Exists(zipPath) ? Kanso.Core.KansoPackage.Load(zipPath) : new Kanso.Core.KansoPackage();
        pkg.SetConfig(name, File.ReadAllText(LayoutPath), File.ReadAllText(SettingsPath), description);
        pkg.Save(zipPath);
    }

    public bool Import(string zipPath) => ImportPackage(zipPath, null, null).Ok;

    public sealed record ImportResult(bool Ok, string? Config, string Message);

    /// <summary>
    /// Imports one configuration from a .kanso package (zip or unpacked folder, version 1 or 2).
    /// <paramref name="configName"/> picks it by name; otherwise the package's selection rules decide
    /// (evaluated against <paramref name="ctx"/>, the current user by default).
    /// </summary>
    public ImportResult ImportPackage(string path, string? configName, Kanso.Core.SelectionContext? ctx, bool snapshot = true)
    {
        try
        {
            var pkg = Kanso.Core.KansoPackage.Load(path);
            ctx ??= pkg.Manifest.Selection.Count > 0 ? Kanso.Core.SelectionContext.Current() : new Kanso.Core.SelectionContext();
            var name = pkg.Choose(configName, ctx, out var reason);
            if (name == null) return new ImportResult(false, null, reason);
            var data = pkg.Configs[name];
            // Validate before touching anything.
            var layout = JsonSerializer.Deserialize<LayoutFile>(data.LayoutJson, Json) ?? throw new InvalidDataException("empty layout");
            SanitizeLayoutFile(layout);
            var settings = data.SettingsJson != null ? JsonSerializer.Deserialize<AppSettings>(data.SettingsJson, Json) ?? throw new InvalidDataException("empty settings") : null;
            if (snapshot) TakeSnapshot("before-import");
            Write(LayoutPath, layout);
            if (settings != null) Write(SettingsPath, settings);
            Load();
            return new ImportResult(true, name, $"imported \"{name}\" ({reason})");
        }
        catch (Exception ex) { return new ImportResult(false, null, ex.Message); }
    }

    /// <summary>Appends a timestamped line to a log file in the data folder.</summary>
    public void AppendLog(string fileName, string line) => AppendLogTo(Path.Combine(Dir, fileName), line);

    /// <summary>Thread-safely appends a timestamped line to <paramref name="path"/>, rotating to <c>.old</c> at <paramref name="maxBytes"/>.</summary>
    public static void AppendLogTo(string path, string line, long maxBytes = 1_048_576)
    {
        try
        {
            lock (LogLock)
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(path) && new FileInfo(path).Length >= maxBytes)
                    try { File.Move(path, path + ".old", true); } catch { }
                File.AppendAllText(path, $"{DateTime.Now:s} {line}{Environment.NewLine}");
            }
        }
        catch { }
    }

    static string Sanitize(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}
