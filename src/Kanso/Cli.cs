using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Kanso.Core;
using Kanso.Model;
using Kanso.Native;
using Kanso.Shell;
using Kanso.UI;

namespace Kanso;

/// <summary>What a command needs from Kanso: the data store, plus the running desktop if there is one.</summary>
public interface IKansoHost
{
    Store Store { get; }
    Policy Policy { get; }
    bool IsLive { get; }
    /// <summary>The store's files were replaced (import, restore, reload): show the new state.</summary>
    void AfterStoreReplaced();
    void AfterLocksChanged();
    int SortNow();
    /// <summary>Returns an error message, or null on success.</summary>
    string? MoveToPanel(IReadOnlyList<string> paths, string panelTitle);
}

/// <summary>No Kanso running: commands work directly on the files in the data folder.</summary>
sealed class FileHost : IKansoHost
{
    public Store Store { get; } = new();
    public Policy Policy { get; } = Policy.Load();
    public bool IsLive => false;

    public FileHost() => Store.Load();

    public void AfterStoreReplaced() { }
    public void AfterLocksChanged() => Store.SaveSettings();

    DesktopLayout CurrentLayout()
    {
        var lf = Store.Layouts;
        if (lf.LastKey != null && lf.Layouts.TryGetValue(lf.LastKey, out var l)) return l;
        if (lf.Layouts.Count > 0) return lf.Layouts.Values.First();
        l = new DesktopLayout();
        lf.Layouts[lf.LastKey ??= "default"] = l;
        return l;
    }

    public int SortNow()
    {
        var layout = CurrentLayout();
        int moved = 0;
        foreach (var e in ShellEnumerator.EnumerateDesktop(Store.Settings.ShowHiddenFiles))
        {
            if (layout.TabOf(e.ParsingName) != null) continue;
            var tabId = RuleEngine.Match(Store.Settings.Rules, e, layout);
            if (tabId == null || layout.FindTab(tabId) is not { } tab) continue;
            layout.FreeIcons.Remove(e.ParsingName);
            tab.Items.Add(e.ParsingName);
            moved++;
        }
        if (moved > 0) Store.SaveLayout();
        return moved;
    }

    public string? MoveToPanel(IReadOnlyList<string> paths, string panelTitle)
    {
        var layout = CurrentLayout();
        var tab = layout.Panels.SelectMany(f => f.Tabs).FirstOrDefault(t => t.Kind == TabKind.Items && string.Equals(t.Title, panelTitle, StringComparison.OrdinalIgnoreCase));
        if (tab == null) return $"no panel titled \"{panelTitle}\"";
        string userDesktop = ShellEnumerator.UserDesktopPath.TrimEnd('\\');
        string pubDesktop = ShellEnumerator.PublicDesktopPath.TrimEnd('\\');
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        int moved = 0;
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            bool isDesktop = p.StartsWith("::", StringComparison.Ordinal) ||
                string.Equals(Path.GetDirectoryName(p.TrimEnd('\\'))?.TrimEnd('\\'), userDesktop, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetDirectoryName(p.TrimEnd('\\'))?.TrimEnd('\\'), pubDesktop, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.TrimEnd('\\'), userProfile, StringComparison.OrdinalIgnoreCase);
            if (!isDesktop) continue;
            layout.RemoveEverywhere(p);
            tab.Items.Add(p);
            moved++;
        }
        if (moved > 0) Store.SaveLayout();
        return null;
    }
}

/// <summary>Kanso is running in this process: commands act on the live desktop.</summary>
sealed class LiveHost : IKansoHost
{
    readonly DesktopController _c;
    public LiveHost(DesktopController c) => _c = c;
    public Store Store => _c.Store;
    public Policy Policy => _c.Policy;
    public bool IsLive => true;
    public void AfterStoreReplaced() { _c.OnDisplayChanged(); _c.ApplySettings(); }
    public void AfterLocksChanged() { Store.SaveSettings(); _c.RenderAll(); }
    public int SortNow() => _c.ApplyRulesNow();
    public string? MoveToPanel(IReadOnlyList<string> paths, string panelTitle) => _c.MoveItemsToPanel(paths, panelTitle);
}

/// <summary>
/// Command line. Commands go to a running Kanso (WM_COPYDATA to its hidden message window) when there
/// is one, otherwise they work on the data files and exit.
/// </summary>
public static class Cli
{
    public const string MessageWindowTitle = "Kanso.MessageWindow";
    public const int CopyDataMagic = 0x4B414E53; // 'KANS'
    const int WM_COPYDATA = 0x004A;

    static readonly string[] Commands =
    {
        "--help", "-h", "/?", "--import", "--export", "--list-configs", "--lock", "--unlock", "--sort-now",
        "--snapshot", "--restore-snapshot", "--reload", "--cleanup", "--apply-central-config", "--policy",
    };

    /// <summary>Options taking a path argument (made absolute before being sent to a running instance).</summary>
    static readonly string[] PathOptions = { "--import", "--export", "--list-configs", "--restore-snapshot", "--cleanup" };

    /// <summary>True if any argument is a command (or --offline): such a process must never start the desktop UI.</summary>
    public static bool IsCliInvocation(string[] args) =>
        args.Any(a => Commands.Contains(a, StringComparer.OrdinalIgnoreCase) || string.Equals(a, "--offline", StringComparison.OrdinalIgnoreCase));

    /// <summary>Removes --offline and moves the command to the front (options may come before it).</summary>
    static string[] Normalize(string[] args, out bool offline)
    {
        offline = args.Contains("--offline", StringComparer.OrdinalIgnoreCase);
        var list = args.Where(a => !string.Equals(a, "--offline", StringComparison.OrdinalIgnoreCase)).ToList();
        int i = list.FindIndex(a => Commands.Contains(a, StringComparer.OrdinalIgnoreCase));
        if (i < 0) return Array.Empty<string>();
        return list.Skip(i).Concat(list.Take(i)).ToArray();
    }

    // ---- Entry point (separate process) ---------------------------------------------------------

    public static int Run(string[] args)
    {
        var console = OpenConsole();
        try
        {
            args = Normalize(args, out bool offline);
            if (args.Length == 0) { console.WriteLine("No command given. See --help."); return 2; }
            string cmd = args[0].ToLowerInvariant();
            if (cmd is "--help" or "-h" or "/?") { console.Write(HelpText); return 0; }

            for (int i = 0; i + 1 < args.Length; i++)
                if (PathOptions.Contains(args[i], StringComparer.OrdinalIgnoreCase) && !args[i + 1].StartsWith("--"))
                    args[i + 1] = Path.GetFullPath(args[i + 1]);

            if (!offline && cmd != "--list-configs" && cmd != "--policy")
            {
                IntPtr hwnd = Win32.FindWindow(null, MessageWindowTitle);
                if (hwnd != IntPtr.Zero) return SendToInstance(hwnd, args, console);
            }
            if (cmd == "--reload") { console.WriteLine("Kanso is not running; nothing to reload."); return 0; }
            var host = new FileHost();
            return Execute(args, host, console);
        }
        catch (ArgumentException ex)
        {
            console.WriteLine("error: " + ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            console.WriteLine("error: " + ex.Message);
            return 1;
        }
        finally { console.Flush(); }
    }

    static int SendToInstance(IntPtr hwnd, string[] args, TextWriter console)
    {
        string reply = Path.Combine(Path.GetTempPath(), $"kanso-reply-{Guid.NewGuid():N}.txt");
        var payload = JsonSerializer.Serialize(new Request { Args = args, Reply = reply });
        var bytes = Encoding.UTF8.GetBytes(payload);
        IntPtr data = Marshal.AllocHGlobal(bytes.Length), cds = Marshal.AllocHGlobal(Marshal.SizeOf<COPYDATASTRUCT>());
        try
        {
            Marshal.Copy(bytes, 0, data, bytes.Length);
            Marshal.StructureToPtr(new COPYDATASTRUCT { dwData = (IntPtr)CopyDataMagic, cbData = bytes.Length, lpData = data }, cds, false);
            // SMTO_ABORTIFHUNG; cleanup scripts on a slow network share may take a while.
            if (Win32.SendMessageTimeout(hwnd, WM_COPYDATA, IntPtr.Zero, cds, 0x0002, 300_000, out var result) == IntPtr.Zero)
            {
                console.WriteLine("error: the running Kanso did not answer.");
                return 1;
            }
            if (File.Exists(reply)) console.Write(File.ReadAllText(reply));
            int n = result.ToInt32();
            return n >= 100 ? n - 100 : 1; // 0 = the window did not handle the message
        }
        finally
        {
            Marshal.FreeHGlobal(data);
            Marshal.FreeHGlobal(cds);
            try { File.Delete(reply); } catch { }
        }
    }

    // ---- Receiving side (running instance) -------------------------------------------------------

    sealed class Request
    {
        public string[] Args { get; set; } = Array.Empty<string>();
        public string? Reply { get; set; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    /// <summary>Handles WM_COPYDATA in the running instance. Returns the message result (100 + exit code), or null if not ours.</summary>
    public static IntPtr? HandleCopyData(IntPtr lParam, IKansoHost host)
    {
        var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
        if (cds.dwData != (IntPtr)CopyDataMagic || cds.cbData <= 0 || cds.cbData > 1 << 20) return null;
        var bytes = new byte[cds.cbData];
        Marshal.Copy(cds.lpData, bytes, 0, cds.cbData);
        Request? req;
        try { req = JsonSerializer.Deserialize<Request>(Encoding.UTF8.GetString(bytes)); }
        catch { return (IntPtr)101; }
        if (req == null || req.Args.Length == 0 || !Commands.Contains(req.Args[0], StringComparer.OrdinalIgnoreCase)) return (IntPtr)102;

        var sw = new StringWriter();
        int code;
        try { code = Execute(req.Args, host, sw); }
        catch (Exception ex) { sw.WriteLine("error: " + ex.Message); code = 1; }
        // Only write replies into the temp folder, under the name the client chose.
        if (req.Reply != null && Path.GetFileName(req.Reply).StartsWith("kanso-reply-", StringComparison.Ordinal) &&
            string.Equals(Path.GetDirectoryName(Path.GetFullPath(req.Reply))?.TrimEnd('\\'), Path.GetTempPath().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            try { File.WriteAllText(req.Reply, sw.ToString()); } catch { }
        return (IntPtr)(100 + code);
    }

    // ---- Commands -------------------------------------------------------------------------------

    static string? Opt(string[] args, string name)
    {
        int i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : null;
    }

    static bool Has(string[] args, string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);

    static string Need(string[] args, string name) => Opt(args, name) ?? throw new ArgumentException($"{name} needs a value. See --help.");

    /// <summary>Runs one command against a host. Returns the process exit code (0 = success).</summary>
    public static int Execute(string[] args, IKansoHost host, TextWriter o)
    {
        var store = host.Store;
        string cmd = args[0].ToLowerInvariant();
        string where = host.IsLive ? "running Kanso" : "data folder " + store.Dir;
        store.AppendLog("cli.log", $"{(host.IsLive ? "live" : "file")}: {string.Join(" ", args)}");

        switch (cmd)
        {
            case "--import":
            {
                string file = Need(args, "--import");
                string? config = Opt(args, "--config") ?? host.Policy.ConfigName;
                var r = store.ImportPackage(file, config, null);
                if (!r.Ok) { o.WriteLine("Import failed: " + r.Message); return 1; }
                host.AfterStoreReplaced();
                o.WriteLine($"Imported {file}: {r.Message} into the {where}.");
                return 0;
            }
            case "--export":
            {
                string file = Need(args, "--export");
                string? config = Opt(args, "--config");
                if (config == null && !Has(args, "--append")) store.Export(file);
                else store.ExportConfig(file, config ?? KansoPackage.DefaultConfigName, Has(args, "--append"), Opt(args, "--description"));
                o.WriteLine(config == null ? $"Exported the layout to {file}." : $"Exported the layout as configuration \"{config}\" to {file}{(Has(args, "--append") ? " (other configurations kept)" : "")}.");
                return 0;
            }
            case "--list-configs":
            {
                string file = Need(args, "--list-configs");
                var pkg = KansoPackage.Load(file);
                var cur = SelectionContext.Current();
                var ctx = new SelectionContext
                {
                    User = Opt(args, "--user") ?? cur.User,
                    Domain = Opt(args, "--user") != null ? null : cur.Domain,
                    Computer = Opt(args, "--computer") ?? cur.Computer,
                    Groups = Opt(args, "--groups") is { } g ? g.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : cur.Groups,
                };
                o.WriteLine($"{file}: {(pkg.IsLegacy ? "single-layout package (version 1)" : "multi-configuration package")}");
                foreach (var c in pkg.Manifest.Configs)
                    o.WriteLine($"  {(string.Equals(c.Name, pkg.Manifest.Default, StringComparison.OrdinalIgnoreCase) ? "*" : " ")} {c.Name}{(c.Description != null ? "  - " + c.Description : "")}");
                for (int i = 0; i < pkg.Manifest.Selection.Count; i++)
                {
                    var r = pkg.Manifest.Selection[i];
                    o.WriteLine($"  rule #{i + 1} -> {r.Config}: users=[{string.Join(", ", r.Users)}] computers=[{string.Join(", ", r.Computers)}] groups=[{string.Join(", ", r.Groups)}]");
                }
                var chosen = pkg.Choose(Opt(args, "--config") ?? host.Policy.ConfigName, ctx, out var reason);
                o.WriteLine($"For {ctx}: {(chosen != null ? $"\"{chosen}\" ({reason})" : "nothing (" + reason + ")")}");
                return chosen != null ? 0 : 1;
            }
            case "--lock":
            case "--unlock":
            {
                bool on = cmd == "--lock";
                string what = args.Length > 1 && !args[1].StartsWith("--") ? args[1].ToLowerInvariant() : "all";
                if (what is not ("all" or "layout" or "contents")) throw new ArgumentException("use --lock [layout|contents|all]");
                var notes = new List<string>();
                if (what is "all" or "layout")
                {
                    if (host.Policy.LockLayout.HasValue) notes.Add($"layout lock is set by policy ({(host.Policy.LockLayout.Value ? "locked" : "unlocked")}) and was not changed");
                    else store.Settings.LockLayout = on;
                }
                if (what is "all" or "contents")
                {
                    if (host.Policy.LockContents.HasValue) notes.Add($"contents lock is set by policy ({(host.Policy.LockContents.Value ? "locked" : "unlocked")}) and was not changed");
                    else store.Settings.LockContents = on;
                }
                host.AfterLocksChanged();
                o.WriteLine($"{(on ? "Locked" : "Unlocked")} {what} in the {where}. Layout lock: {store.Settings.LockLayout}, contents lock: {store.Settings.LockContents}.");
                foreach (var n in notes) o.WriteLine("Note: " + n + ".");
                return notes.Count > 0 && notes.Count == (what == "all" ? 2 : 1) ? 1 : 0;
            }
            case "--sort-now":
            {
                int n = host.SortNow();
                o.WriteLine(n == 0 ? "No desktop icons matched the rules." : $"Moved {n} icon(s) into panels ({where}).");
                return 0;
            }
            case "--snapshot":
            {
                string? label = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : "cli";
                var s = store.TakeSnapshot(label);
                o.WriteLine("Snapshot saved: " + s.Path);
                return 0;
            }
            case "--restore-snapshot":
            {
                string file = Need(args, "--restore-snapshot");
                if (!File.Exists(file))
                {
                    var inDir = Path.Combine(store.SnapshotDir, Path.GetFileName(file));
                    if (File.Exists(inDir)) file = inDir;
                }
                if (!store.RestoreSnapshot(file)) { o.WriteLine("Could not restore " + file); return 1; }
                host.AfterStoreReplaced();
                o.WriteLine($"Restored {file} (the previous layout was saved as a snapshot).");
                return 0;
            }
            case "--reload":
            {
                store.Load();
                host.AfterStoreReplaced();
                o.WriteLine("Reloaded settings and layout from " + store.Dir);
                return 0;
            }
            case "--apply-central-config":
            {
                var msg = Deployment.ApplyAtStartup(store, host.Policy, null, force: true);
                if (msg == null) { o.WriteLine("No ConfigPath policy is set."); return 1; }
                host.AfterStoreReplaced();
                o.WriteLine(msg);
                return msg.StartsWith("applied") ? 0 : 1;
            }
            case "--policy":
            {
                foreach (var (name, value, src) in host.Policy.Describe())
                    o.WriteLine($"  {name,-22} {value}{(src.Length > 0 ? "   [" + src + "]" : "")}");
                return 0;
            }
            case "--cleanup":
            {
                string file = Need(args, "--cleanup");
                var script = CleanupRunner.Parse(File.ReadAllText(file));
                var res = CleanupRunner.Run(script, Has(args, "--dry-run"), Path.Combine(store.Dir, "Logs"), host.MoveToPanel);
                foreach (var line in res.Lines) o.WriteLine(line);
                if (res.LogPath != null) o.WriteLine("Log: " + res.LogPath);
                store.AppendLog("cli.log", "cleanup: " + res.Summary);
                return res.Failed > 0 ? 1 : 0;
            }
        }
        o.WriteLine("Unknown command. See --help.");
        return 2;
    }

    // ---- Console --------------------------------------------------------------------------------

    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr h);

    /// <summary>Kanso is a GUI program: borrow the parent's console for output, unless output is redirected.</summary>
    static TextWriter OpenConsole()
    {
        IntPtr h = GetStdHandle(-11);
        bool redirected = h != IntPtr.Zero && h != new IntPtr(-1) && GetFileType(h) != 0;
        if (!redirected && AttachConsole(-1))
        {
            var w = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            w.WriteLine();
            return w;
        }
        return Console.Out;
    }

    const string HelpText = """
Kanso command line

  Kanso.exe <command> [options]

Commands talk to the running Kanso if there is one; otherwise they work on the data files and exit.
Add --offline to always work on the files.

  --import <file> [--config <name>]     Import a .kanso package. In a multi-configuration package,
                                        --config picks one by name; otherwise the ConfigName policy,
                                        then the package's selection rules, then its default decide.
  --export <file> [--config <name> [--append] [--description <text>]]
                                        Export the current layout and settings. With --config the file is
                                        a multi-configuration package; --append keeps its other configurations.
  --list-configs <file> [--user <u>] [--computer <c>] [--groups "<g1>;<g2>"]
                                        Show a package's configurations and which one would be chosen.
  --lock [layout|contents|all]          Lock the layout and/or the contents of all panels (default: all).
  --unlock [layout|contents|all]        Unlock (values enforced by policy are not changed).
  --sort-now                            Sort desktop icons into panels using the rules.
  --snapshot [label]                    Save a layout snapshot.
  --restore-snapshot <file>             Restore a snapshot (a path, or a file name in the Snapshots folder).
  --reload                              Make the running Kanso re-read its data folder.
  --cleanup <script.json> [--dry-run]   Run a desktop cleanup script (see docs\SCRIPTING.md).
  --apply-central-config                Apply the package named by the ConfigPath policy now.
  --policy                              Show the administrator policy in effect.
  --restore-icons                       Bring back Windows' own desktop icons.
  --help                                This text.

Exit code: 0 = success, 1 = failure, 2 = bad usage.

""";
}
