using System;
using System.Collections.Generic;
using System.Text.Json;
using Kanso.Model;

namespace Kanso.UI;

/// <summary>
/// Bounded, in-memory undo/redo timeline. Kanso's own layout changes are stored as snapshots of the
/// layout taken before the change. File operations Kanso asked Explorer to do are stored as markers,
/// because those are undone through Explorer's own stack (see ExplorerUndo), not by us.
/// </summary>
public sealed class LayoutHistory
{
    public const int Capacity = 50;
    static readonly TimeSpan CoalesceWindow = TimeSpan.FromSeconds(2);

    public sealed class Entry
    {
        public string Description = "";
        /// <summary>JSON snapshot to return to; null for a file operation marker.</summary>
        public string? Snapshot;
        /// <summary>Explorer's "Undo …" label when this entry was recorded, to notice file operations done since.</summary>
        public string? ShellUndo;
        /// <summary>Consecutive changes with the same key, made close together, are kept as one entry.</summary>
        public string? Key;
        public DateTime Time = DateTime.Now;
        public bool IsFileOp => Snapshot == null;
    }

    /// <summary>What a snapshot holds. Rules are kept so that undoing "Remove panel" brings its rules back.</summary>
    public sealed class State
    {
        public DesktopLayout Layout { get; set; } = new();
        public List<Rule> Rules { get; set; } = new();
    }

    public enum Step { None, Layout, File }

    readonly List<Entry> _undo = new(), _redo = new();

    public Entry? NextUndo => _undo.Count > 0 ? _undo[^1] : null;
    public Entry? NextRedo => _redo.Count > 0 ? _redo[^1] : null;

    /// <summary>Explorer's "Redo …" label when a new layout change cleared our redo list: that redo isn't offered.</summary>
    public string? BlockedShellRedo { get; set; }

    /// <summary>
    /// What Ctrl+Z does now, given Explorer's current "Undo …" label (null if it has nothing): undo our
    /// newest layout change, or let Explorer undo its newest file operation. Drops file markers that
    /// Explorer has nothing left for. Returns the menu text too.
    /// </summary>
    public (Step, string) PlanUndo(string? shellUndo)
    {
        while (true)
        {
            var top = NextUndo;
            if (top == null) return shellUndo != null ? (Step.File, shellUndo) : (Step.None, "");
            if (top.IsFileOp)
            {
                if (shellUndo != null) return (Step.File, shellUndo);
                DropUndo();
                continue;
            }
            // Explorer's label changed since this layout change was made: a file operation is more recent.
            if (shellUndo != null && shellUndo != top.ShellUndo) return (Step.File, shellUndo);
            return (Step.Layout, "Undo " + top.Description);
        }
    }

    /// <summary>What Ctrl+Y does now, given Explorer's current "Redo …" label.</summary>
    public (Step, string) PlanRedo(string? shellRedo)
    {
        while (true)
        {
            var top = NextRedo;
            if (top == null) return shellRedo != null && shellRedo != BlockedShellRedo ? (Step.File, shellRedo) : (Step.None, "");
            if (top.IsFileOp)
            {
                if (shellRedo != null) return (Step.File, shellRedo);
                DropRedo();
                continue;
            }
            return (Step.Layout, "Redo " + top.Description);
        }
    }

    public static string Capture(DesktopLayout layout, List<Rule> rules) =>
        JsonSerializer.Serialize(new State { Layout = layout, Rules = rules });

    public static State Read(string snapshot)
    {
        var s = JsonSerializer.Deserialize<State>(snapshot) ?? new State();
        s.Layout.FreeIcons = new Dictionary<string, IconPos>(s.Layout.FreeIcons, StringComparer.OrdinalIgnoreCase);
        return s;
    }

    /// <summary>Records a new change. This clears the redo list, like any new action.</summary>
    public void Record(Entry e)
    {
        _redo.Clear();
        var top = NextUndo;
        if (e.Key != null && top != null && top.Key == e.Key && e.Time - top.Time < CoalesceWindow)
        {
            // Keep the older snapshot (the state before the whole burst) and just refresh the entry.
            top.Description = e.Description;
            top.Time = e.Time;
            return;
        }
        PushUndo(e);
    }

    public void PushUndo(Entry e) => Push(_undo, e);
    public void PushRedo(Entry e) => Push(_redo, e);
    public void DropUndo() { if (_undo.Count > 0) _undo.RemoveAt(_undo.Count - 1); }
    public void DropRedo() { if (_redo.Count > 0) _redo.RemoveAt(_redo.Count - 1); }

    static void Push(List<Entry> list, Entry e)
    {
        list.Add(e);
        if (list.Count > Capacity) list.RemoveAt(0);
    }

    public void Clear() { _undo.Clear(); _redo.Clear(); BlockedShellRedo = null; }

    /// <summary>Keeps snapshots valid when an item is renamed on disk.</summary>
    public void Rename(string oldName, string newName)
    {
        string quoted = JsonSerializer.Serialize(oldName); // same escaping as in the snapshots
        foreach (var e in _undo) Rename(e, quoted, oldName, newName);
        foreach (var e in _redo) Rename(e, quoted, oldName, newName);
    }

    static void Rename(Entry e, string quoted, string oldName, string newName)
    {
        if (e.Snapshot == null || !e.Snapshot.Contains(quoted, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var s = Read(e.Snapshot);
            s.Layout.RenameEverywhere(oldName, newName);
            e.Snapshot = JsonSerializer.Serialize(s);
        }
        catch { }
    }
}
