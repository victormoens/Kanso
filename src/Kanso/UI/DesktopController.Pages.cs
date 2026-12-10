using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Kanso.Model;
using Kanso.Native;
using Kanso.Shell;

namespace Kanso.UI;

/// <summary>
/// Desktop pages. Every monitor has its own set of pages (stored in the layout as Pages[monitor]);
/// each panel and loose icon belongs to one page of its monitor, and a surface shows only its current
/// page. Pages are switched by pushing the cursor against a free screen edge (also while dragging icons
/// or a panel), with Ctrl+PageUp / Ctrl+PageDown, from the page dots, or from the desktop menu.
/// </summary>
public sealed partial class DesktopController
{
    const int MaxPages = 20;
    const int EdgeDwellMs = 500;

    DispatcherTimer? _edgeTimer;
    DesktopSurface? _edgeSurface;
    int _edgeDir;
    bool _edgeFired;
    DateTime _edgeSince, _edgeLastSeen;

    // Last OLE DragOver on one of our surfaces (cursor position in screen pixels).
    DesktopSurface? _dragOverSurface;
    POINT _dragOverPt;
    DateTime _dragOverAt;

    // ==== Page state =============================================================================

    PageState PagesOf(string monitor)
    {
        if (!Layout.Pages.TryGetValue(monitor, out var ps)) Layout.Pages[monitor] = ps = new PageState();
        return ps;
    }

    public int PageCount(DesktopSurface s) => Settings.PagesEnabled ? Math.Max(1, PagesOf(s.MonitorId).Count) : 1;

    public int CurrentPage(DesktopSurface s)
    {
        if (!Settings.PagesEnabled) return 0;
        var ps = PagesOf(s.MonitorId);
        return Math.Clamp(ps.Current, 0, Math.Max(1, ps.Count) - 1);
    }

    /// <summary>
    /// Makes page numbers consistent: every used page exists, the current page is valid, and with pages
    /// turned off everything is gathered onto the first page (loose icons that end up on the same cell
    /// are moved aside when the surface renders).
    /// </summary>
    void NormalizePages()
    {
        bool on = Settings.PagesEnabled;
        foreach (var f in Layout.Panels) f.Page = on ? Math.Clamp(f.Page, 0, MaxPages - 1) : 0;
        foreach (var p in Layout.FreeIcons.Values) p.Page = on ? Math.Clamp(p.Page, 0, MaxPages - 1) : 0;
        foreach (var s in Surfaces)
        {
            var ps = PagesOf(s.MonitorId);
            int used = Layout.Panels.Where(f => f.Monitor == s.MonitorId).Select(f => f.Page + 1)
                .Concat(Layout.FreeIcons.Values.Where(p => p.Monitor == s.MonitorId).Select(p => p.Page + 1))
                .DefaultIfEmpty(1).Max();
            ps.Count = on ? Math.Clamp(Math.Max(ps.Count, used), 1, MaxPages) : 1;
            ps.Current = Math.Clamp(ps.Current, 0, ps.Count - 1);
        }
    }

    /// <summary>Called by Settings after "Enable desktop pages" changed.</summary>
    public void PagesSettingChanged()
    {
        NormalizePages();
        if (!Settings.PagesEnabled || !Settings.PageEdgeSwitch) { _edgeTimer?.Stop(); _edgeSurface = null; }
        RenderAll();
        SaveSoon();
    }

    // ==== Navigation =============================================================================

    public void GoToPage(DesktopSurface s, int page)
    {
        if (!Settings.PagesEnabled) return;
        var ps = PagesOf(s.MonitorId);
        page = Math.Clamp(page, 0, PageCount(s) - 1);
        int cur = CurrentPage(s);
        if (page == cur) { s.ShowDots(); return; }

        // A panel being dragged by its title, and icons being dragged, travel to the new page.
        var carried = s.PanelViews.FirstOrDefault(f => f.IsMovingByTitle);
        if (carried != null) carried.Model.Page = page;
        if (_drag != null || _dragOverSurface != null) LeaveCurrent(); // drop targets change with the page
        else ClearSelection(); // never keep invisible items selected (Del would act on them)

        ps.Current = page;
        s.SwitchPage(Math.Sign(page - cur), carried);
        SaveSoon();
    }

    public void StepPage(DesktopSurface s, int delta)
    {
        int target = CurrentPage(s) + delta;
        if (target >= 0 && target < PageCount(s)) GoToPage(s, target);
    }

    public void AddPage(DesktopSurface s)
    {
        if (LayoutLocked || !Settings.PagesEnabled) return;
        var ps = PagesOf(s.MonitorId);
        if (ps.Count >= MaxPages) return;
        Remember("Add page");
        ps.Count = Math.Max(1, ps.Count) + 1;
        GoToPage(s, ps.Count - 1);
        SaveSoon();
    }

    /// <summary>Removes the page being shown; its panels and icons move to the previous page (or the next one for the first page).</summary>
    public void RemovePage(DesktopSurface s)
    {
        if (LayoutLocked) return;
        var ps = PagesOf(s.MonitorId);
        if (PageCount(s) < 2) return;
        string m = s.MonitorId;
        int p = CurrentPage(s), into = p > 0 ? p - 1 : 1;

        bool hasContent = Layout.Panels.Any(f => f.Monitor == m && f.Page == p) ||
                          Layout.FreeIcons.Any(kv => kv.Value.Monitor == m && kv.Value.Page == p && _desktop.ContainsKey(kv.Key));
        if (hasContent && MessageBox.Show(
                $"Remove page {p + 1}?\n\nIts panels and icons move to {(p > 0 ? $"page {p}" : "the next page")}. No files are deleted.",
                "Kanso", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        Remember("Remove page");
        // Icons go to the nearest free cell of the receiving page.
        var moving = Layout.FreeIcons.Where(kv => kv.Value.Monitor == m && kv.Value.Page == p).Select(kv => kv.Key).ToList();
        var occ = Occupied(s, moving, into);
        foreach (var n in moving)
        {
            var old = Layout.FreeIcons[n];
            PlaceFree(n, s, old.Col, old.Row, occ, page: into);
        }
        foreach (var f in Layout.Panels.Where(f => f.Monitor == m))
        {
            if (f.Page == p) f.Page = into;
            if (f.Page > p) f.Page--;
        }
        foreach (var i in Layout.FreeIcons.Values.Where(i => i.Monitor == m))
            if (i.Page > p) i.Page--;

        ps.Count = PageCount(s) - 1;
        ps.Current = p > 0 ? p - 1 : 0;
        ClearSelection();
        s.SwitchPage(p > 0 ? -1 : 1, null);
        SaveSoon();
    }

    public void MovePanelToPage(PanelControl fc, int page)
    {
        var s = fc.Surface;
        if (!Settings.PagesEnabled || IsPanelFixed(fc.Model) || page < 0 || page >= MaxPages) return;
        if (fc.Model.Page == page) return;
        Remember("Move panel to page");
        var ps = PagesOf(s.MonitorId);
        if (page >= PageCount(s)) ps.Count = page + 1;
        fc.Model.Page = page;
        RenderSurface(s);
        s.ShowDots();
        SaveSoon();
    }

    // ==== Menus ==================================================================================

    MenuSpec PagesMenu(DesktopSurface s)
    {
        int count = PageCount(s), cur = CurrentPage(s);
        bool locked = LayoutLocked;
        var items = new List<MenuSpec>
        {
            MenuSpec.Item("Add page", () => AddPage(s), disabled: locked || count >= MaxPages),
            MenuSpec.Item("Remove this page", () => RemovePage(s), disabled: locked || count < 2),
        };
        if (count > 1)
        {
            items.Add(MenuSpec.Sep);
            for (int i = 0; i < count; i++)
            {
                int page = i;
                items.Add(MenuSpec.Item($"Go to page {i + 1}", () => GoToPage(s, page), i == cur));
            }
        }
        return new MenuSpec { Text = "Pages", Children = items };
    }

    MenuSpec? MovePageMenu(PanelControl fc)
    {
        if (!Settings.PagesEnabled || IsPanelFixed(fc.Model)) return null;
        int count = PageCount(fc.Surface);
        var items = new List<MenuSpec>();
        for (int i = 0; i < count; i++)
        {
            int page = i;
            items.Add(MenuSpec.Item($"Page {i + 1}", () => MovePanelToPage(fc, page), fc.Model.Page == i, disabled: fc.Model.Page == i));
        }
        items.Add(MenuSpec.Sep);
        items.Add(MenuSpec.Item("New page", () => MovePanelToPage(fc, count), disabled: count >= MaxPages));
        return new MenuSpec { Text = "Move to page", Children = items };
    }

    // ==== Edge push ==============================================================================
    // A timer polls the cursor only after it reached a screen edge over one of our surfaces (seen from
    // the surface's own mouse moves or from OLE DragOver), and stops itself shortly after it left.

    bool EdgeSwitchActive => Settings.PagesEnabled && Settings.PageEdgeSwitch && Surfaces.Any(s => PageCount(s) > 1);

    /// <summary>Mouse moved over a surface (including while a panel is dragged by its title).</summary>
    public void NotePointer(DesktopSurface s)
    {
        if (_edgeTimer?.IsEnabled == true || !EdgeSwitchActive) return;
        Win32.GetCursorPos(out var pt);
        if (EdgeDirection(s, pt) != 0) StartEdgeTimer();
    }

    void NoteDragOver(DesktopSurface s, POINTL pt)
    {
        _dragOverSurface = s;
        _dragOverPt = new POINT(pt.x, pt.y);
        _dragOverAt = DateTime.UtcNow;
        if (_edgeTimer?.IsEnabled != true && EdgeSwitchActive && EdgeDirection(s, _dragOverPt) != 0) StartEdgeTimer();
    }

    void EndDragOver() => _dragOverSurface = null;

    void StartEdgeTimer()
    {
        _edgeTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Normal, (_, _) => EdgeTick(), _ui);
        _edgeLastSeen = DateTime.UtcNow;
        _edgeTimer.Start();
    }

    /// <summary>-1 / +1 when the point touches the left / right edge of the surface's screen and no other monitor continues there.</summary>
    int EdgeDirection(DesktopSurface s, POINT pt)
    {
        var b = s.Screen.Bounds;
        if (pt.Y < b.Top || pt.Y >= b.Bottom) return 0;
        if (pt.X <= b.Left + 1 && !Surfaces.Any(o => o.ContainsScreenPoint(new POINT(b.Left - 1, pt.Y)))) return -1;
        if (pt.X >= b.Right - 2 && !Surfaces.Any(o => o.ContainsScreenPoint(new POINT(b.Right, pt.Y)))) return 1;
        return 0;
    }

    /// <summary>The surface directly under the cursor (not covered by a window) and the edge it touches.</summary>
    (DesktopSurface? surface, int dir) ProbeEdge()
    {
        Win32.GetCursorPos(out var pt);
        // During an OLE drag, trust the latest DragOver as long as the cursor is still where it was reported.
        if (_dragOverSurface != null && (DateTime.UtcNow - _dragOverAt).TotalMilliseconds < 1500 &&
            Math.Abs(pt.X - _dragOverPt.X) <= 3 && Math.Abs(pt.Y - _dragOverPt.Y) <= 3 && Surfaces.Contains(_dragOverSurface))
            return (_dragOverSurface, EdgeDirection(_dragOverSurface, _dragOverPt));

        var s = Surfaces.FirstOrDefault(x => x.ContainsScreenPoint(pt));
        if (s == null) return (null, 0);
        var hwnd = Win32.WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero || Win32.GetAncestor(hwnd, Win32.GA_ROOT) != s.Hwnd) return (null, 0);
        return (s, EdgeDirection(s, pt));
    }

    void EdgeTick()
    {
        var now = DateTime.UtcNow;
        if (!EdgeSwitchActive) { _edgeTimer?.Stop(); _edgeSurface = null; return; }
        var (s, dir) = ProbeEdge();
        if (s == null || dir == 0)
        {
            // Left the edge: re-arm, and stop polling after a moment.
            _edgeSurface = null; _edgeDir = 0; _edgeFired = false;
            if ((now - _edgeLastSeen).TotalMilliseconds > 1000) _edgeTimer?.Stop();
            return;
        }
        _edgeLastSeen = now;
        int target = CurrentPage(s) + dir;
        bool possible = target >= 0 && target < PageCount(s);
        if (s != _edgeSurface || dir != _edgeDir)
        {
            _edgeSurface = s; _edgeDir = dir; _edgeSince = now; _edgeFired = false;
            if (possible) s.ShowDots();
            return;
        }
        if (_edgeFired || (now - _edgeSince).TotalMilliseconds < EdgeDwellMs) return;
        _edgeFired = true; // one switch per push; the cursor has to leave the edge first
        if (possible) GoToPage(s, target);
    }
}
