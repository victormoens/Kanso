using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Kanso.Model;
using Kanso.Shell;

namespace Kanso.UI;

/// <summary>
/// Ctrl+Z / Ctrl+Y on the desktop. One timeline holds Kanso's own layout changes (undone from
/// snapshots) and markers for file operations Kanso started (undone through Explorer's shared undo
/// stack, exactly as Ctrl+Z on Explorer's desktop would). File operations done elsewhere, e.g. in an
/// Explorer window, are noticed because Explorer's "Undo …" label changed since our last layout change.
/// See docs/UNDO.md.
/// </summary>
public sealed partial class DesktopController
{
    public LayoutHistory History { get; } = new();

    sealed record GoneItem(string? TabId, int Index, IconPos? Pos, DateTime When);
    readonly Dictionary<string, GoneItem> _gone = new(StringComparer.OrdinalIgnoreCase);
    static readonly TimeSpan GoneMemory = TimeSpan.FromMinutes(30);

    // ==== Recording ==============================================================================

    public string CaptureLayout() => LayoutHistory.Capture(Layout, Settings.Rules);

    /// <summary>
    /// Records a layout change. Call it before changing anything, or afterwards with the snapshot
    /// taken before (<paramref name="before"/>); in that case nothing is recorded if nothing changed.
    /// </summary>
    public void Remember(string description, string? before = null, string? key = null)
    {
        if (before != null && before == CaptureLayout()) return;
        var shell = ExplorerUndo.Query();
        History.Record(new LayoutHistory.Entry { Description = description, Snapshot = before ?? CaptureLayout(), ShellUndo = shell.Undo, Key = key });
        History.BlockedShellRedo = shell.Redo;
    }

    /// <summary>Notes that Kanso had Explorer perform an undoable file operation.</summary>
    void RememberFileOp(string description)
    {
        History.Record(new LayoutHistory.Entry { Description = description });
        History.BlockedShellRedo = null;
    }

    static string Plural(int n, string one, string many) => n == 1 ? one : string.Format(many, n);

    /// <summary>True if any of the (file system) items no longer exists, i.e. a delete or move really happened.</summary>
    static bool AnyGone(IEnumerable<string> names) =>
        names.Any(n => Path.IsPathRooted(n) && !File.Exists(n) && !Directory.Exists(n));

    void RenameInLayout(string oldName, string newName)
    {
        Layout.RenameEverywhere(oldName, newName);
        History.Rename(oldName, newName);
    }

    // ==== Undo / redo ============================================================================

    public void Undo(DesktopSurface s)
    {
        var shell = ExplorerUndo.Query();
        var (step, _) = History.PlanUndo(shell.Undo);
        if (step == LayoutHistory.Step.File)
        {
            if (!ExplorerUndo.Invoke(redo: false, s.Hwnd)) return;
            string desc = shell.Undo!;
            if (History.NextUndo is { IsFileOp: true } marker) { desc = marker.Description; History.DropUndo(); }
            History.PushRedo(new LayoutHistory.Entry { Description = desc });
            ScheduleRefresh();
        }
        else if (step == LayoutHistory.Step.Layout)
        {
            if (LayoutLocked) return;
            var e = History.NextUndo!;
            History.DropUndo();
            History.PushRedo(new LayoutHistory.Entry { Description = e.Description, Snapshot = CaptureLayout() });
            RestoreLayout(e.Snapshot!);
        }
    }

    public void Redo(DesktopSurface s)
    {
        var shell = ExplorerUndo.Query();
        var (step, _) = History.PlanRedo(shell.Redo);
        if (step == LayoutHistory.Step.File)
        {
            if (!ExplorerUndo.Invoke(redo: true, s.Hwnd)) return;
            string desc = shell.Redo!;
            if (History.NextRedo is { IsFileOp: true } marker) { desc = marker.Description; History.DropRedo(); }
            History.PushUndo(new LayoutHistory.Entry { Description = desc });
            ScheduleRefresh();
        }
        else if (step == LayoutHistory.Step.Layout)
        {
            if (LayoutLocked) return;
            var e = History.NextRedo!;
            History.DropRedo();
            History.PushUndo(new LayoutHistory.Entry { Description = e.Description, Snapshot = CaptureLayout(), ShellUndo = shell.Undo });
            RestoreLayout(e.Snapshot!);
        }
    }

    /// <summary>"Undo …" / "Redo …" entries for the top of the desktop menu (empty when there is nothing).</summary>
    List<MenuSpec> UndoMenuItems(DesktopSurface s)
    {
        var shell = ExplorerUndo.Query();
        var items = new List<MenuSpec>();
        var (u, undoText) = History.PlanUndo(shell.Undo);
        if (u != LayoutHistory.Step.None && !(u == LayoutHistory.Step.Layout && LayoutLocked))
            items.Add(MenuSpec.Item(undoText + "\tCtrl+Z", () => Undo(s)));
        var (r, redoText) = History.PlanRedo(shell.Redo);
        if (r != LayoutHistory.Step.None && !(r == LayoutHistory.Step.Layout && LayoutLocked))
            items.Add(MenuSpec.Item(redoText + "\tCtrl+Y", () => Redo(s)));
        if (items.Count > 0) items.Add(MenuSpec.Sep);
        return items;
    }

    /// <summary>
    /// Goes back to a snapshot. Items deleted since are left out; items the snapshot doesn't know
    /// (created since) keep their current place.
    /// </summary>
    void RestoreLayout(string snapshot)
    {
        LayoutHistory.State state;
        try { state = LayoutHistory.Read(snapshot); }
        catch { return; }
        var target = state.Layout;

        foreach (var t in target.Panels.SelectMany(f => f.Tabs).Where(t => t.Kind == TabKind.Items))
            t.Items.RemoveAll(i => !_desktop.ContainsKey(i));
        foreach (var k in target.FreeIcons.Keys.Where(k => !_desktop.ContainsKey(k)).ToList()) target.FreeIcons.Remove(k);

        var homeless = new List<(string Name, IconPos? Pos)>();
        foreach (var name in _desktop.Keys)
        {
            if (target.TabOf(name) != null || target.FreeIcons.ContainsKey(name)) continue;
            if (Layout.TabOf(name) is { } cur && target.FindTab(cur.Id) is { } same) same.Items.Add(name);
            else homeless.Add((name, Layout.FreeIcons.TryGetValue(name, out var p) ? p : null));
        }

        var tabIds = target.Panels.SelectMany(f => f.Tabs).Select(t => t.Id).ToHashSet();
        foreach (var id in _portals.Keys.Where(id => !tabIds.Contains(id)).ToList())
            if (_portals.Remove(id, out var ps))
            {
                ps.Version++;
                ps.Debounce?.Stop();
                ps.Watcher?.Dispose();
            }

        Layout.Panels = target.Panels;
        Layout.FreeIcons = target.FreeIcons;
        Layout.Pages = new Dictionary<string, PageState>(target.Pages ?? new(), StringComparer.OrdinalIgnoreCase);
        NormalizePages();
        foreach (var (name, pos) in homeless)
        {
            var surf = SurfaceById(pos?.Monitor) ?? PrimarySurface;
            int? pg = pos != null ? Math.Clamp(pos.Page, 0, PageCount(surf) - 1) : null;
            PlaceFree(name, surf, pos?.Col ?? 0, pos?.Row ?? 0, scan: pos == null, page: pg);
        }

        // Rules that went away with a panel come back with it.
        int added = 0;
        foreach (var rule in state.Rules.Where(r => tabIds.Contains(r.TargetTabId) && Settings.Rules.All(x => x.Id != r.Id)))
        {
            Settings.Rules.Add(rule);
            added++;
        }
        if (added > 0) Store.SaveSettings();

        RenderAll();
        UpdateBackdrops();
        SaveSoon();
    }

    // ==== Items coming back ======================================================================

    /// <summary>Remembers where a vanished desktop item was, so undoing its delete (or move) puts it back there.</summary>
    void NoteGone(string name)
    {
        var now = DateTime.Now;
        foreach (var k in _gone.Where(kv => now - kv.Value.When > GoneMemory).Select(kv => kv.Key).ToList()) _gone.Remove(k);
        if (Layout.TabOf(name) is { } tab)
            _gone[name] = new GoneItem(tab.Id, tab.Items.FindIndex(i => string.Equals(i, name, StringComparison.OrdinalIgnoreCase)), null, now);
        else if (Layout.FreeIcons.TryGetValue(name, out var pos))
            _gone[name] = new GoneItem(null, 0, pos, now);
    }

    /// <summary>Puts a recently vanished item that reappeared back where it was. False if we don't know it.</summary>
    bool PlaceReturning(string name)
    {
        if (!_gone.Remove(name, out var g) || DateTime.Now - g.When > GoneMemory) return false;
        if (g.TabId != null && Layout.FindTab(g.TabId) is { Kind: TabKind.Items } tab)
        {
            tab.Items.Insert(Math.Clamp(g.Index, 0, tab.Items.Count), name);
            return true;
        }
        if (g.Pos != null && SurfaceById(g.Pos.Monitor) is { } s)
        {
            PlaceFree(name, s, g.Pos.Col, g.Pos.Row, page: Math.Clamp(g.Pos.Page, 0, PageCount(s) - 1));
            return true;
        }
        return false;
    }
}
