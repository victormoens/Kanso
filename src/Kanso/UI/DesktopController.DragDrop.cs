using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using Kanso.Model;
using Kanso.Native;
using Kanso.Shell;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Kanso.UI;

/// <summary>
/// Drag and drop. Every drag uses a real shell data object, so icons can be dragged to Explorer and
/// other apps. Drops on our surfaces are either handled internally (re-arranging desktop icons and
/// panels) or forwarded to the shell drop target of the folder/item under the cursor, which gives
/// Explorer's own move/copy semantics, conflict dialogs and undo.
/// </summary>
public sealed partial class DesktopController
{
    sealed class DragState
    {
        public List<string> Names = new();
        public IconView Origin = null!;
        public Point Grab;
        public bool AllDesktop;
        public Dictionary<string, (int dc, int dr)> Rel = new(StringComparer.OrdinalIgnoreCase);
    }

    sealed class DropCtx
    {
        public string Key = "";
        public DesktopSurface Surface = null!;
        public PanelControl? PanelView;
        public IOleDropTarget? Shell;
        public bool Internal, Noop;
        public uint Effect;
    }

    DragState? _drag;
    DropCtx? _cur;
    IDropTargetHelper? _helper;
    DesktopSurface? _helperSurface;

    public bool IsDragging => _drag != null;

    public void BeginDrag(IconView v, Point grab)
    {
        // Nothing can be dragged out of a panel whose contents are locked.
        if (IsViewLocked(v)) return;
        var names = IsSelected(v.Entry.ParsingName) ? SelectedNames().ToList() : new List<string> { v.Entry.ParsingName };
        if (AnyItemLocked(names)) names = names.Where(n => !AnyItemLocked(new[] { n })).ToList();
        names.Remove(v.Entry.ParsingName);
        names.Insert(0, v.Entry.ParsingName);

        var d = new DragState { Names = names, Origin = v, Grab = grab, AllDesktop = names.All(_desktop.ContainsKey) };
        if (v.Tab == null && Layout.FreeIcons.TryGetValue(v.Entry.ParsingName, out var o))
            foreach (var n in names)
                if (Layout.FreeIcons.TryGetValue(n, out var p) && p.Monitor == o.Monitor) d.Rel[n] = (p.Col - o.Col, p.Row - o.Row);

        _drag = d;
        try { ShellActions.DoDragDrop(v.Surface.Hwnd, names); }
        catch { }
        finally
        {
            _drag = null;
            LeaveCurrent();
            HelperLeave();
            EndDragOver();
        }
        ScheduleRefresh();
    }

    static string ParentOf(string parsingName)
    {
        try { return Path.GetDirectoryName(parsingName.TrimEnd('\\')) ?? ""; } catch { return ""; }
    }

    (string key, PanelControl? panel, Func<IntPtr, IOleDropTarget?>? factory, bool isInternal, bool noop) Resolve(DesktopSurface s, DragEventArgs e)
    {
        var p = e.GetPosition(s.Root);
        var (icon, panel) = s.HitTest(p);
        var dragged = _drag?.Names;

        // Locks: a contents-locked panel accepts no drops at all (not even onto a folder inside it), and
        // with the layout locked loose icons can't be repositioned on the desktop.
        if (panel != null && IsContentsLocked(panel.Model)) return ("noop:locked:" + panel.Model.Id, panel, null, false, true);

        if (icon != null && icon.Entry.IsDropTarget &&
            (dragged == null || !dragged.Contains(icon.Entry.ParsingName, StringComparer.OrdinalIgnoreCase)))
        {
            string name = icon.Entry.ParsingName;
            return ("item:" + name, panel, h => ShellActions.GetItemDropTarget(h, name), false, false);
        }
        if (panel != null)
        {
            var tab = panel.Model.Active;
            if (tab.Kind == TabKind.Portal)
            {
                string folder = tab.PortalCurrent ?? tab.PortalPath ?? "";
                if (dragged != null && dragged.All(n => string.Equals(ParentOf(n), folder, StringComparison.OrdinalIgnoreCase)))
                    return ("noop:" + tab.Id, panel, null, false, true);
                return ("portal:" + folder, panel, h => ShellActions.GetFolderDropTarget(h, folder), false, false);
            }
            if (_drag != null && _drag.AllDesktop) return ("panel:" + tab.Id, panel, null, true, false);
            return ("panelext:" + tab.Id, panel, h => ShellActions.GetFolderDropTarget(h, ShellEnumerator.UserDesktopPath), false, false);
        }
        if (_drag != null && _drag.AllDesktop) return LayoutLocked ? ("noop:layout", null, null, false, true) : ("free", null, null, true, false);
        return ("freeext", null, h => ShellActions.GetFolderDropTarget(h, ShellEnumerator.UserDesktopPath), false, false);
    }

    static POINTL ScreenPt(DesktopSurface s, DragEventArgs e)
    {
        var sp = s.Root.PointToScreen(e.GetPosition(s.Root));
        return new POINTL((int)sp.X, (int)sp.Y);
    }

    public void OnDragOver(DesktopSurface s, DragEventArgs e)
    {
        e.Handled = true;
        var data = e.Data as ComIDataObject;
        var pt = ScreenPt(s, e);
        NoteDragOver(s, pt);
        uint keys = (uint)e.KeyStates;
        uint allowed = unchecked((uint)e.AllowedEffects);
        var r = Resolve(s, e);

        if (_cur == null || _cur.Key != r.key || _cur.Surface != s)
        {
            LeaveCurrent();
            _cur = new DropCtx { Key = r.key, Surface = s, PanelView = r.panel, Internal = r.isInternal, Noop = r.noop };
            r.panel?.SetDropHighlight(!r.noop && !r.key.StartsWith("item:"));
            if (r.factory != null && data != null)
            {
                try
                {
                    _cur.Shell = r.factory(s.Hwnd);
                    if (_cur.Shell != null)
                    {
                        uint eff = allowed;
                        if (_cur.Shell.DragEnter(data, keys, pt, ref eff) != 0) eff = 0;
                        _cur.Effect = eff;
                    }
                }
                catch { _cur.Shell = null; }
            }
        }
        else if (_cur.Shell != null)
        {
            uint eff = allowed;
            try { if (_cur.Shell.DragOver(keys, pt, ref eff) != 0) eff = 0; } catch { eff = 0; }
            _cur.Effect = eff;
        }

        uint effect = _cur.Noop ? 0 : _cur.Internal ? 2u /* move */ : _cur.Shell != null ? _cur.Effect : 0;
        effect &= allowed;
        e.Effects = (DragDropEffects)(int)effect;
        HelperOver(s, data, pt, effect);
    }

    public void OnDragLeave(DesktopSurface s, DragEventArgs e)
    {
        // WPF raises DragLeave when moving between child elements; only react when really leaving the window.
        Win32.GetCursorPos(out var pt);
        var hwnd = Win32.WindowFromPoint(pt);
        if (hwnd != IntPtr.Zero && Win32.GetAncestor(hwnd, Win32.GA_ROOT) == s.Hwnd) return;
        LeaveCurrent();
        HelperLeave();
        EndDragOver();
    }

    public void OnDrop(DesktopSurface s, DragEventArgs e)
    {
        OnDragOver(s, e);
        var cur = _cur;
        var data = e.Data as ComIDataObject;
        var p = e.GetPosition(s.Root);
        var pt = ScreenPt(s, e);
        uint keys = (uint)e.KeyStates;
        uint effect = 0;
        try
        {
            if (cur == null || cur.Noop) { }
            else if (cur.Internal && _drag != null && (cur.PanelView == null ? LayoutLocked : IsContentsLocked(cur.PanelView.Model))) { }
            else if (cur.Internal && _drag != null)
            {
                InternalDrop(s, p, cur);
                effect = 0; // nothing moved on disk; tell the source not to delete anything
            }
            else if (cur.Shell != null && data != null)
            {
                if (cur.Key is "freeext" || cur.Key.StartsWith("panelext:"))
                {
                    string? tabId = cur.Key.StartsWith("panelext:") ? cur.Key["panelext:".Length..] : null;
                    Point at = _drag != null ? new Point(p.X - _drag.Grab.X + s.CellW / 2, p.Y - _drag.Grab.Y + s.CellH / 2) : p;
                    foreach (var f in DroppedFileNames(e)) AddPending(f, tabId, s, at, false);
                }
                uint eff = unchecked((uint)e.AllowedEffects);
                cur.Shell.Drop(data, keys, pt, ref eff);
                effect = eff;
                // A folder target copies/moves/links, and Explorer records that on its undo stack.
                // (Dropping on a program just opens the files: nothing to undo.)
                bool toFolder = !cur.Key.StartsWith("item:") || Directory.Exists(cur.Key[5..]) ||
                                cur.Key.Contains("645FF040-5081-101B-9F08-00AA002F954E", StringComparison.OrdinalIgnoreCase); // Recycle Bin
                if ((eff & 7) != 0 && toFolder) RememberFileOp((eff & 2) != 0 ? "Move" : (eff & 1) != 0 ? "Copy" : "Create shortcut");
                Marshal.ReleaseComObject(cur.Shell);
                cur.Shell = null; // Drop ends the target's drag; no DragLeave afterwards.
            }
        }
        catch { }
        finally
        {
            if (data != null) HelperDrop(data, pt, effect);
            LeaveCurrent();
            EndDragOver();
            e.Effects = (DragDropEffects)(int)effect;
            e.Handled = true;
            ScheduleRefresh();
        }
    }

    static IEnumerable<string> DroppedFileNames(DragEventArgs e)
    {
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files) return files.Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n))!;
        }
        catch { }
        return Array.Empty<string>();
    }

    void InternalDrop(DesktopSurface s, Point p, DropCtx cur)
    {
        var d = _drag!;
        string before = CaptureLayout();
        if (cur.Key == "free")
        {
            var origin = s.CellAt(new Point(p.X - d.Grab.X + s.CellW / 2, p.Y - d.Grab.Y + s.CellH / 2));
            var occ = Occupied(s, d.Names);
            int k = 0, rows = s.Rows;
            foreach (var n in d.Names)
            {
                foreach (var t in Layout.Panels.SelectMany(f => f.Tabs)) t.Items.RemoveAll(i => string.Equals(i, n, StringComparison.OrdinalIgnoreCase));
                int c, r;
                if (d.Rel.TryGetValue(n, out var rel)) { c = origin.col + rel.dc; r = origin.row + rel.dr; }
                else { c = origin.col + (origin.row + k) / rows; r = (origin.row + k) % rows; k++; }
                PlaceFree(n, s, c, r, occ);
            }
            if (Settings.AutoArrange) ArrangeFree(Settings.DesktopSort, false);
        }
        else if (cur.Key.StartsWith("panel:") && cur.PanelView != null)
        {
            var tab = Layout.FindTab(cur.Key["panel:".Length..]);
            if (tab == null) return;
            var shown = TabEntries(tab).Select(x => x.ParsingName).ToList();
            int idx = cur.PanelView.InsertIndexAt(p);
            string? anchor = null;
            for (int i = idx; i < shown.Count; i++)
                if (!d.Names.Contains(shown[i], StringComparer.OrdinalIgnoreCase)) { anchor = shown[i]; break; }
            foreach (var n in d.Names) Layout.RemoveEverywhere(n);
            int at = anchor != null ? tab.Items.FindIndex(x => string.Equals(x, anchor, StringComparison.OrdinalIgnoreCase)) : -1;
            if (at < 0) at = tab.Items.Count;
            tab.Items.InsertRange(at, d.Names);
            if (cur.PanelView.Model.RolledUp) cur.PanelView.SetExpanded(false);
        }
        Remember(cur.Key == "free" ? Plural(d.Names.Count, "Move item", "Move {0} items")
                                   : Plural(d.Names.Count, "Move item into panel", "Move {0} items into panel"), before);
        RenderAll();
        SaveSoon();
    }

    void LeaveCurrent()
    {
        if (_cur == null) return;
        _cur.PanelView?.SetDropHighlight(false);
        if (_cur.Shell != null)
        {
            try { _cur.Shell.DragLeave(); } catch { }
            try { Marshal.ReleaseComObject(_cur.Shell); } catch { }
        }
        _cur = null;
    }

    // ---- Drag image (IDropTargetHelper) ------------------------------------------------------

    IDropTargetHelper? Helper
    {
        get
        {
            if (_helper == null) try { _helper = (IDropTargetHelper)new DragDropHelperClass(); } catch { }
            return _helper;
        }
    }

    void HelperOver(DesktopSurface s, ComIDataObject? data, POINTL pt, uint effect)
    {
        var h = Helper;
        if (h == null || data == null) return;
        var p = new POINT(pt.x, pt.y);
        try
        {
            if (_helperSurface != s)
            {
                if (_helperSurface != null) h.DragLeave();
                h.DragEnter(s.Hwnd, data, ref p, effect);
                _helperSurface = s;
            }
            else h.DragOver(ref p, effect);
        }
        catch { }
    }

    void HelperLeave()
    {
        if (_helperSurface == null) return;
        try { Helper?.DragLeave(); } catch { }
        _helperSurface = null;
    }

    void HelperDrop(ComIDataObject data, POINTL pt, uint effect)
    {
        if (_helperSurface == null) return;
        var p = new POINT(pt.x, pt.y);
        try { Helper?.Drop(data, ref p, effect); } catch { }
        _helperSurface = null;
    }

    internal void DisposeDragHelper()
    {
        if (_helper != null)
        {
            try { Marshal.ReleaseComObject(_helper); } catch { }
            _helper = null;
        }
        _helperSurface = null;
    }
}
