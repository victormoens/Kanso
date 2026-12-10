using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Kanso.Core;
using Kanso.Model;
using Kanso.Native;
using Kanso.Shell;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Kanso.UI;

/// <summary>Owns the desktop model and coordinates all surfaces, panels, selection and drag/drop.</summary>
public sealed partial class DesktopController
{
    public Store Store { get; }
    public AppSettings Settings => Store.Settings;
    public IconLoader Icons { get; }
    public DesktopLayout Layout { get; private set; } = new();
    public List<DesktopSurface> Surfaces { get; } = new();
    public bool QuickHidden { get; private set; }

    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    readonly Dispatcher _ui;
    Dictionary<string, ShellEntry> _desktop = new(StringComparer.OrdinalIgnoreCase);
    bool _firstSync = true;
    volatile bool _stopped;
    readonly HashSet<string> _selection = new(StringComparer.OrdinalIgnoreCase);
    string? _anchor, _focus;
    DesktopSurface? _ctxSurface;
    PanelTab? _ctxTab;
    readonly List<FileSystemWatcher> _watchers = new();
    readonly DispatcherTimer _refreshTimer, _saveTimer, _guardTimer;

    sealed record Pending(string FileName, string? TabId, string? Monitor, int Col, int Row, DateTime Expires, bool Rename);
    readonly List<Pending> _pending = new();

    sealed class PortalState
    {
        public string Path = "";
        public List<ShellEntry> Entries = new();
        public FileSystemWatcher? Watcher;
        public DispatcherTimer? Debounce;
        public volatile int Version;
        public bool Available = true;
    }
    readonly Dictionary<string, PortalState> _portals = new();
    readonly object _portalGate = new();
    BlockingCollection<Action>? _portalQueue;

    public DesktopController(Store store)
    {
        Store = store;
        _ui = Dispatcher.CurrentDispatcher;
        Icons = new IconLoader(_ui);
        _refreshTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => { _refreshTimer!.Stop(); Refresh(); }, _ui);
        _refreshTimer.Stop();
        _saveTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => { _saveTimer!.Stop(); if (!_stopped) SaveNow(); }, _ui);
        _saveTimer.Stop();
        _guardTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => Guard(), _ui);
        _guardTimer.Stop();
    }

    // ==== Lifecycle ==============================================================================

    public void Start()
    {
        ApplyTint();
        BuildSurfaces();
        Refresh();
        // Explorer's icons stay on screen until our own frame is painted: hiding them first leaves the
        // user with an empty desktop for as long as the shell enumeration takes. The guard timer below
        // hides them anyway if the paint never happens.
        _ui.BeginInvoke(DispatcherPriority.Loaded, () => { if (!_stopped) DesktopHost.HideExplorerIcons(); });
        WatchDesktop();
        UpdateBackdrops();
        WatchWallpaper();
        _guardTimer.Start();
    }

    public void Stop()
    {
        lock (_portalGate)
        {
            if (_stopped) return;
            _stopped = true;
            try { _portalQueue?.CompleteAdding(); } catch { }
        }
        _refreshTimer.Stop();
        _saveTimer.Stop();
        _guardTimer.Stop();
        StopWallpaperWatch();
        _edgeTimer?.Stop();
        DisposeDragHelper();
        SaveNow();
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        foreach (var p in _portals.Values)
        {
            p.Version++;
            p.Debounce?.Stop();
            p.Watcher?.Dispose();
        }
        foreach (var s in Surfaces) s.Close();
        Surfaces.Clear();
        DesktopHost.ShowExplorerIcons();
        Icons.Dispose();
    }

    /// <summary>Re-hides Explorer's icons if something brought them back, and keeps surfaces attached.</summary>
    void Guard()
    {
        if (_stopped) return;
        DesktopHost.HideExplorerIcons();
        foreach (var s in Surfaces) if (!s.IsVisible) s.Show();
    }

    /// <summary>Explorer restarted (TaskbarCreated): re-attach to the new desktop window.</summary>
    public void OnExplorerRestarted()
    {
        ExplorerUndo.Reset();
        DesktopHost.HideExplorerIcons();
        foreach (var s in Surfaces) s.AttachToDesktop();
        ScheduleRefresh();
    }

    public void OnDisplayChanged()
    {
        SaveNow();
        BuildSurfaces();
        RenderAll(rebuild: true);
        UpdateBackdrops();
    }

    void BuildSurfaces()
    {
        var screens = Monitors.All().OrderBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();
        string key = string.Join("|", screens.Select(s => $"{s.DeviceName}:{s.Bounds.Width}x{s.Bounds.Height}@{s.Bounds.X},{s.Bounds.Y}"));

        // Reuse surfaces for monitors that still exist
        var byName = new Dictionary<string, MonitorInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var scr in screens) byName.TryAdd(scr.DeviceName, scr);
        foreach (var s in Surfaces.ToList())
        {
            if (byName.TryGetValue(s.MonitorId, out var match)) s.SetScreen(match);
            else { s.Close(); Surfaces.Remove(s); }
        }
        foreach (var scr in screens.Where(x => Surfaces.All(s => !string.Equals(s.MonitorId, x.DeviceName, StringComparison.OrdinalIgnoreCase))))
        {
            var surf = new DesktopSurface(this, scr);
            Surfaces.Add(surf);
            surf.Show();
        }
        SelectLayout(key);
    }

    DesktopSurface PrimarySurface =>
        Surfaces.FirstOrDefault(s => s.Screen.Primary) ?? Surfaces[0];

    void SelectLayout(string key)
    {
        var all = Store.Layouts.Layouts;
        if (!all.TryGetValue(key, out var layout))
        {
            // New monitor configuration: start from the last one used.
            if (Store.Layouts.LastKey != null && all.TryGetValue(Store.Layouts.LastKey, out var last))
                layout = JsonSerializer.Deserialize<DesktopLayout>(JsonSerializer.Serialize(last))!;
            else layout = new DesktopLayout();
            layout.FreeIcons = new Dictionary<string, IconPos>(layout.FreeIcons, StringComparer.OrdinalIgnoreCase);
            all[key] = layout;
        }
        Store.Layouts.LastKey = key;
        if (!ReferenceEquals(Layout, layout)) History.Clear();
        Layout = layout;

        var monitors = Surfaces.Select(s => s.MonitorId).ToHashSet();
        string primary = PrimarySurface.MonitorId;
        foreach (var f in Layout.Panels.Where(f => !monitors.Contains(f.Monitor))) f.Monitor = primary;
        foreach (var k in Layout.FreeIcons.Where(kv => !monitors.Contains(kv.Value.Monitor)).Select(kv => kv.Key).ToList())
            Layout.FreeIcons.Remove(k);
        NormalizePages();
        SaveSoon();
    }

    void WatchDesktop()
    {
        foreach (var dir in new[] { ShellEnumerator.UserDesktopPath, ShellEnumerator.PublicDesktopPath }.Distinct())
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                var w = new FileSystemWatcher(dir) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
                w.Created += (_, _) => ScheduleRefresh();
                w.Deleted += (_, _) => ScheduleRefresh();
                w.Changed += (_, _) => ScheduleRefresh();
                w.Renamed += (_, e) => { if (!_stopped) _ui.BeginInvoke(() => { if (_stopped) return; RenameInLayout(e.OldFullPath, e.FullPath); ScheduleRefresh(); }); };
                w.Error += (_, _) => ScheduleRefresh();
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch { }
        }
    }

    public void ScheduleRefresh()
    {
        if (_stopped) return;
        _ui.BeginInvoke(() => { if (_stopped) return; _refreshTimer.Stop(); _refreshTimer.Start(); });
    }

    public void SaveSoon() { _saveTimer.Stop(); _saveTimer.Start(); }

    void SaveNow()
    {
        try { Store.SaveLayout(); } catch { }
    }

    // ==== Desktop sync ===========================================================================

    public void Refresh()
    {
        if (_stopped) return;
        List<ShellEntry> list;
        try { list = ShellEnumerator.EnumerateDesktop(Settings.ShowHiddenFiles); }
        catch { return; }
        Sync(list);
        foreach (var tab in Layout.Panels.SelectMany(f => f.Tabs).Where(t => t.Kind == TabKind.Portal)) LoadPortal(tab, force: false);
    }

    void Sync(List<ShellEntry> list)
    {
        var map = new Dictionary<string, ShellEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in list) map[e.ParsingName] = e;

        if (_firstSync)
        {
            foreach (var t in Layout.Panels.SelectMany(f => f.Tabs).Where(t => t.Kind == TabKind.Items))
                t.Items.RemoveAll(i => !map.ContainsKey(i));
            foreach (var k in Layout.FreeIcons.Keys.Where(k => !map.ContainsKey(k)).ToList()) Layout.FreeIcons.Remove(k);
        }
        else
        {
            foreach (var gone in _desktop.Keys.Where(k => !map.ContainsKey(k)).ToList())
            {
                NoteGone(gone);
                Layout.RemoveEverywhere(gone);
                _selection.Remove(gone);
            }
        }

        _pending.RemoveAll(p => p.Expires < DateTime.Now);
        var toRename = new List<string>();
        var added = list.Where(e => !_desktop.ContainsKey(e.ParsingName)).ToList();
        _desktop = map;

        foreach (var e in list)
        {
            if (Layout.TabOf(e.ParsingName) != null) continue;
            if (Layout.FreeIcons.ContainsKey(e.ParsingName)) continue;

            var pend = _pending.FirstOrDefault(p => string.Equals(p.FileName, e.FileName, StringComparison.OrdinalIgnoreCase)) ??
                       (_pending.FirstOrDefault(p => p.FileName == "*") is { } any ? any : null);
            if (pend != null && !_firstSync)
            {
                _pending.Remove(pend);
                if (pend.TabId != null && Layout.FindTab(pend.TabId) is { } ptab) ptab.Items.Add(e.ParsingName);
                else PlaceFree(e.ParsingName, SurfaceById(pend.Monitor) ?? PrimarySurface, pend.Col, pend.Row);
                if (pend.Rename) toRename.Add(e.ParsingName);
                continue;
            }
            if (!_firstSync && PlaceReturning(e.ParsingName)) continue;
            if (!_firstSync && Settings.AutoApplyRules && added.Contains(e))
            {
                var tabId = RuleEngine.Match(Settings.Rules, e, Layout);
                if (tabId != null && Layout.FindTab(tabId) is { } rtab) { rtab.Items.Add(e.ParsingName); continue; }
            }
            PlaceFree(e.ParsingName, PrimarySurface, 0, 0, scan: true);
        }
        _firstSync = false;
        if (Settings.AutoArrange) ArrangeFree(Settings.DesktopSort, false);
        RenderAll();
        SaveSoon();

        foreach (var name in toRename)
            _ui.BeginInvoke(DispatcherPriority.Background, () => { if (!_stopped) FindView(name)?.BeginRename(); });
    }

    DesktopSurface? SurfaceById(string? id) => id == null ? null : Surfaces.FirstOrDefault(s => s.MonitorId == id);

    /// <summary>Grid cells taken on a page of a surface (default: the page it is showing).</summary>
    HashSet<(int, int)> Occupied(DesktopSurface s, IEnumerable<string>? except = null, int? page = null)
    {
        var ex = except != null ? new HashSet<string>(except, StringComparer.OrdinalIgnoreCase) : null;
        int pg = page ?? CurrentPage(s);
        var occ = Layout.FreeIcons.Where(kv => kv.Value.Monitor == s.MonitorId && kv.Value.Page == pg && _desktop.ContainsKey(kv.Key) && (ex == null || !ex.Contains(kv.Key)))
            .Select(kv => (kv.Value.Col, kv.Value.Row)).ToHashSet();
        occ.UnionWith(PanelCells(s, pg));
        return occ;
    }

    /// <summary>Grid cells an icon placed there would be hidden under a panel.</summary>
    HashSet<(int, int)> PanelCells(DesktopSurface s, int page)
    {
        var cells = new HashSet<(int, int)>();
        double cw = s.CellW, ch = s.CellH;
        foreach (var f in Layout.Panels.Where(f => f.Monitor == s.MonitorId && f.Page == page))
        {
            var r = new Rect(f.X, f.Y, f.Width, f.RolledUp ? PanelControl.TitleH : f.Height);
            int c0 = Math.Max(0, (int)Math.Floor((r.Left - DesktopSurface.Origin) / cw)), c1 = (int)Math.Floor((r.Right - DesktopSurface.Origin - 1) / cw);
            int r0 = Math.Max(0, (int)Math.Floor((r.Top - DesktopSurface.Origin) / ch)), r1 = (int)Math.Floor((r.Bottom - DesktopSurface.Origin - 1) / ch);
            for (int c = c0; c <= c1; c++)
                for (int rr = r0; rr <= r1; rr++)
                {
                    // Ignore the cell's outer padding: a panel edge touching only the gap between icons is fine.
                    var icon = new Rect(DesktopSurface.Origin + c * cw + 8, DesktopSurface.Origin + rr * ch + 4, cw - 16, ch - 8);
                    if (icon.IntersectsWith(r) && !Rect.Intersect(icon, r).IsEmpty && Rect.Intersect(icon, r).Width > 0.5 && Rect.Intersect(icon, r).Height > 0.5)
                        cells.Add((c, rr));
                }
        }
        return cells;
    }

    /// <summary>Puts an item on the free desktop at the nearest free grid cell (default: on the page being shown).</summary>
    void PlaceFree(string name, DesktopSurface s, int col, int row, HashSet<(int, int)>? occupied = null, bool scan = false, int? page = null)
    {
        int pg = page ?? CurrentPage(s);
        occupied ??= Occupied(s, new[] { name }, pg);
        var cell = NearestFree(s, col, row, occupied, scanFromStart: scan);
        occupied.Add(cell);
        Layout.FreeIcons[name] = new IconPos { Monitor = s.MonitorId, Col = cell.Item1, Row = cell.Item2, Page = pg };
    }

    static (int, int) NearestFree(DesktopSurface s, int col, int row, HashSet<(int, int)> occ, bool scanFromStart)
    {
        int cols = s.Cols, rows = s.Rows;
        col = Math.Clamp(col, 0, cols - 1); row = Math.Clamp(row, 0, rows - 1);
        if (scanFromStart)
        {
            for (int c = 0; c < cols; c++)
                for (int r = 0; r < rows; r++)
                    if (!occ.Contains((c, r))) return (c, r);
            return (cols - 1, rows - 1);
        }
        if (!occ.Contains((col, row))) return (col, row);
        for (int d = 1; d < Math.Max(cols, rows); d++)
        {
            (int, int)? best = null; double bd = double.MaxValue;
            for (int c = col - d; c <= col + d; c++)
                for (int r = row - d; r <= row + d; r++)
                {
                    if (c < 0 || r < 0 || c >= cols || r >= rows) continue;
                    if (Math.Max(Math.Abs(c - col), Math.Abs(r - row)) != d || occ.Contains((c, r))) continue;
                    double dist = (c - col) * (c - col) + (r - row) * (r - row);
                    if (dist < bd) { bd = dist; best = (c, r); }
                }
            if (best != null) return best.Value;
        }
        return (col, row);
    }

    public void ArrangeFree(SortBy by, bool render = true)
    {
        Settings.DesktopSort = by;
        foreach (var s in Surfaces)
        {
            // Each page of each monitor is arranged on its own grid.
            var pages = Layout.FreeIcons.Where(kv => kv.Value.Monitor == s.MonitorId && _desktop.ContainsKey(kv.Key))
                .GroupBy(kv => kv.Value.Page).ToList();
            int rows = s.Rows, maxCells = s.Cols * rows;
            foreach (var page in pages)
            {
                var panelOcc = PanelCells(s, page.Key);
                int i = 0;
                foreach (var e in RuleEngine.Sort(page.Select(kv => _desktop[kv.Key]).ToList(), by, false))
                {
                    while (i < maxCells && panelOcc.Contains((i / rows, i % rows))) i++;
                    Layout.FreeIcons[e.ParsingName] = new IconPos { Monitor = s.MonitorId, Col = i / rows, Row = i % rows, Page = page.Key };
                    i++;
                }
            }
        }
        if (render) { RenderAll(); SaveSoon(); Store.SaveSettings(); }
    }

    // ==== Data for surfaces ======================================================================

    public IEnumerable<(ShellEntry, IconPos)> FreeItems(DesktopSurface s)
    {
        int cols = s.Cols, rows = s.Rows, page = CurrentPage(s);
        var fix = new List<string>();
        var clash = new List<string>();
        // Cells under a panel count as taken, so icons there are moved aside instead of hiding beneath it.
        var seen = s.Root.ActualWidth > 0 ? PanelCells(s, page) : new HashSet<(int, int)>();
        foreach (var kv in Layout.FreeIcons.ToList())
        {
            if (kv.Value.Monitor != s.MonitorId || kv.Value.Page != page || !_desktop.TryGetValue(kv.Key, out var e)) continue;
            if (kv.Value.Col >= cols || kv.Value.Row >= rows) { fix.Add(kv.Key); continue; }
            // Two icons on one cell (e.g. after pages were merged), or an icon under a panel: move it aside.
            if (!seen.Add((kv.Value.Col, kv.Value.Row))) { clash.Add(kv.Key); continue; }
            yield return (e, kv.Value);
        }
        if ((fix.Count > 0 || clash.Count > 0) && s.Root.ActualWidth > 0)
        {
            var occ = Occupied(s, fix.Concat(clash));
            foreach (var name in clash)
            {
                var old = Layout.FreeIcons[name];
                PlaceFree(name, s, old.Col, old.Row, occ, page: page);
                yield return (_desktop[name], Layout.FreeIcons[name]);
            }
            foreach (var name in fix)
            {
                PlaceFree(name, s, 0, 0, occ, scan: true, page: page);
                yield return (_desktop[name], Layout.FreeIcons[name]);
            }
            SaveSoon();
        }
    }

    public IEnumerable<PanelModel> PanelsOn(DesktopSurface s)
    {
        int page = CurrentPage(s);
        return Layout.Panels.Where(f => f.Monitor == s.MonitorId && f.Page == page);
    }

    public IReadOnlyList<ShellEntry> TabEntries(PanelTab tab)
    {
        if (tab.Kind == TabKind.Portal)
        {
            var ps = LoadPortal(tab, force: false);
            var sort = tab.Sort == SortBy.Manual ? SortBy.Name : tab.Sort;
            return RuleEngine.Sort(ps.Entries, sort, tab.SortDescending).ToList();
        }
        var items = tab.Items.Where(_desktop.ContainsKey).Select(n => _desktop[n]);
        return tab.Sort == SortBy.Manual ? items.ToList() : RuleEngine.Sort(items, tab.Sort, tab.SortDescending).ToList();
    }

    public void RenderAll(bool rebuild = false)
    {
        foreach (var s in Surfaces) s.Render(rebuild);
    }

    public void RenderSurface(DesktopSurface s, bool rebuild = false) => s.Render(rebuild);

    IconView? FindView(string name) =>
        Surfaces.SelectMany(s => s.AllIconViews).FirstOrDefault(v => string.Equals(v.Entry.ParsingName, name, StringComparison.OrdinalIgnoreCase));

    PanelControl? ViewOf(PanelModel m) => Surfaces.Select(s => s.ViewOf(m)).FirstOrDefault(v => v != null);

    // ==== Folder portals =========================================================================

    public bool IsPortalAvailable(PanelTab tab) => !_portals.TryGetValue(tab.Id, out var ps) || ps.Available;

    PortalState LoadPortal(PanelTab tab, bool force)
    {
        string path = tab.PortalCurrent ?? tab.PortalPath ?? "";
        if (!_portals.TryGetValue(tab.Id, out var ps))
        {
            ps = new PortalState { Available = !string.IsNullOrWhiteSpace(path) };
            _portals[tab.Id] = ps;
            force = true;
        }
        if (!force && ps.Path == path) return ps;
        if (ps.Path != path)
        {
            ps.Debounce?.Stop();
            ps.Debounce = null;
            ps.Watcher?.Dispose();
            ps.Watcher = null;
            ps.Entries = new List<ShellEntry>();
            ps.Path = path;
            ps.Available = !string.IsNullOrWhiteSpace(path);
            if (!string.IsNullOrWhiteSpace(path))
            {
                var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) =>
                {
                    ps.Debounce?.Stop();
                    if (_stopped || ps.Path != path) return;
                    LoadPortal(tab, true);
                }, _ui);
                timer.Stop();
                ps.Debounce = timer;
            }
        }
        int version = ++ps.Version;
        bool includeHidden = Settings.ShowHiddenFiles;
        // Network/cloud folders can be slow: enumerate off the UI thread on the shared STA worker.
        EnqueuePortalWork(() =>
        {
            if (_stopped || version != ps.Version) return;
            bool available = !string.IsNullOrEmpty(path) && Directory.Exists(path);
            var entries = available ? ShellEnumerator.EnumerateFolder(path, includeHidden) : new List<ShellEntry>();
            if (_stopped || version != ps.Version) return;
            _ui.BeginInvoke(() =>
            {
                if (_stopped || version != ps.Version) return;
                ps.Available = available;
                ps.Entries = entries;
                if (available && ps.Watcher == null && ps.Path == path)
                    StartPortalWatcher(tab, ps, path);
                else if (!available && ps.Watcher != null)
                {
                    ps.Watcher.Dispose();
                    ps.Watcher = null;
                }
                var fm = Layout.PanelOfTab(tab.Id);
                if (fm != null && fm.Active == tab) ViewOf(fm)?.Render(TabEntries(tab));
            });
        });
        return ps;
    }

    void StartPortalWatcher(PanelTab tab, PortalState ps, string path)
    {
        try
        {
            var w = new FileSystemWatcher(path) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            void Trigger()
            {
                if (_stopped) return;
                _ui.BeginInvoke(() =>
                {
                    if (_stopped || ps.Path != path || ps.Debounce == null) return;
                    ps.Debounce.Stop();
                    ps.Debounce.Start();
                });
            }
            FileSystemEventHandler h = (_, _) => Trigger();
            w.Created += h; w.Deleted += h; w.Changed += h;
            w.Renamed += (_, _) => Trigger();
            w.Error += (_, _) => Trigger();
            w.EnableRaisingEvents = true;
            ps.Watcher = w;
        }
        catch { }
    }

    void EnqueuePortalWork(Action work)
    {
        lock (_portalGate)
        {
            if (_stopped) return;
            if (_portalQueue == null)
            {
                var q = new BlockingCollection<Action>();
                _portalQueue = q;
                var th = new Thread(() =>
                {
                    try
                    {
                        foreach (var item in q.GetConsumingEnumerable())
                        {
                            if (_stopped) break;
                            try { item(); } catch { }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { q.Dispose(); } catch { }
                    }
                }) { IsBackground = true, Name = "PortalWorker" };
                th.SetApartmentState(ApartmentState.STA);
                th.Start();
            }
            try { _portalQueue.Add(work); }
            catch (InvalidOperationException) { }
        }
    }

    static Task<T> RunSta<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>();
        var th = new Thread(() => { try { tcs.SetResult(f()); } catch (Exception ex) { tcs.SetException(ex); } }) { IsBackground = true };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        return tcs.Task;
    }

    public void PortalNavigate(PanelControl fc, string path)
    {
        var tab = fc.Model.Active;
        tab.PortalCurrent = path;
        LoadPortal(tab, true);
        fc.Render(TabEntries(tab));
        SaveSoon();
    }

    public void PortalBack(PanelControl fc)
    {
        var tab = fc.Model.Active;
        if (tab.PortalCurrent == null || tab.PortalPath == null) return;
        if (string.Equals(tab.PortalCurrent, tab.PortalPath, StringComparison.OrdinalIgnoreCase)) return;
        var parent = Path.GetDirectoryName(tab.PortalCurrent.TrimEnd('\\'));
        PortalNavigate(fc, parent == null || parent.Length < tab.PortalPath.Length ? tab.PortalPath : parent);
    }

    // ==== Selection ==============================================================================

    public bool IsSelected(string name) => _selection.Contains(name);
    public IReadOnlyList<string> SelectedNames() => _selection.ToList();

    public void NoteContext(DesktopSurface s, PanelTab? tab) { _ctxSurface = s; _ctxTab = tab; }

    public void SelectOnly(IconView v)
    {
        _selection.Clear();
        _selection.Add(v.Entry.ParsingName);
        _anchor = _focus = v.Entry.ParsingName;
        UpdateSelection();
    }

    public void ToggleSelect(IconView v)
    {
        if (!_selection.Remove(v.Entry.ParsingName)) _selection.Add(v.Entry.ParsingName);
        _anchor = _focus = v.Entry.ParsingName;
        UpdateSelection();
    }

    public void RangeSelect(IconView v)
    {
        var siblings = v.Surface.AllIconViews.Where(x => x.Tab == v.Tab).ToList();
        if (v.Tab == null) siblings = siblings.OrderBy(x => System.Windows.Controls.Canvas.GetLeft(x)).ThenBy(x => System.Windows.Controls.Canvas.GetTop(x)).ToList();
        else siblings = TabEntries(v.Tab).Select(e => siblings.FirstOrDefault(x => x.Entry.ParsingName == e.ParsingName)).Where(x => x != null).ToList()!;
        int a = siblings.FindIndex(x => x.Entry.ParsingName == _anchor), b = siblings.IndexOf(v);
        if (a < 0) { SelectOnly(v); return; }
        _selection.Clear();
        for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++) _selection.Add(siblings[i].Entry.ParsingName);
        _focus = v.Entry.ParsingName;
        UpdateSelection();
    }

    public void SetSelection(IEnumerable<string> names)
    {
        var set = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (set.SetEquals(_selection)) return;
        _selection.Clear();
        _selection.UnionWith(set);
        if (_anchor != null && !_selection.Contains(_anchor)) _anchor = null;
        if (_focus != null && !_selection.Contains(_focus)) _focus = null;
        UpdateSelection();
    }

    public void ClearSelection()
    {
        _anchor = null;
        _focus = null;
        if (_selection.Count == 0) return;
        _selection.Clear();
        UpdateSelection();
    }

    void UpdateSelection() { foreach (var s in Surfaces) s.UpdateSelectionVisuals(); }

    // ==== Item actions ===========================================================================

    public void OpenItem(IconView v)
    {
        var e = v.Entry;
        if (v.Tab?.Kind == TabKind.Portal && e.IsFolder && e.IsFileSystem && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var fc = v.Surface.PanelViews.FirstOrDefault(f => f.Model.Active == v.Tab);
            if (fc != null) { PortalNavigate(fc, e.ParsingName); return; }
        }
        ShellActions.Open(v.Surface.Hwnd, e.ParsingName);
    }

    public void ShowItemMenu(IconView v, bool extended)
    {
        Win32.GetCursorPos(out var pt);
        var names = SelectedNames();
        if (names.Count == 0) names = new[] { v.Entry.ParsingName };
        var extras = new List<MenuSpec>();
        // Contents-locked panel: the shell menu is still shown (open, properties, copy, send to...), but the
        // verbs that would change the panel's contents are removed from it.
        bool locked = AnyItemLocked(names);
        if (v.Tab?.Kind == TabKind.Items && !locked)
            extras.Add(MenuSpec.Item("Move out of panel", () =>
            {
                Remember(Plural(names.Count, "Move item out of panel", "Move {0} items out of panel"));
                MoveToFree(names, v.Surface, null);
            }));
        string? verb = ShellActions.ShowItemMenu(v.Surface.Hwnd, names, pt, extras, v.Entry.CanRename && !locked ? v.BeginRename : null, extended,
            locked ? ShellActions.ContentChangingVerbs : null);
        // Undoable file operations go on Explorer's undo stack; keep their place in our timeline.
        if (verb == "delete" && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && AnyGone(names)) RememberFileOp("Delete");
        else if (verb is "paste" or "pastelink" or "link") RememberFileOp(verb == "paste" ? "Paste" : "Create shortcut");
        ScheduleRefresh();
    }

    public void CommitRename(IconView v, string newName)
    {
        string old = v.Entry.ParsingName;
        if (IsViewLocked(v)) return;
        var renamed = ShellActions.Rename(v.Surface.Hwnd, old, newName);
        if (renamed == null) return;
        if (!string.Equals(old, renamed, StringComparison.Ordinal)) RememberFileOp("Rename");
        if (v.Tab?.Kind != TabKind.Portal)
        {
            RenameInLayout(old, renamed);
            if (_selection.Remove(old)) _selection.Add(renamed);
        }
        else if (v.Tab != null) LoadPortal(v.Tab, true);
        ScheduleRefresh();
    }

    void MoveToFree(IEnumerable<string> names, DesktopSurface s, Point? near)
    {
        var list = names.Where(_desktop.ContainsKey).ToList();
        var occ = Occupied(s, list);
        var (c, r) = near.HasValue ? s.CellAt(near.Value) : (0, 0);
        foreach (var n in list)
        {
            foreach (var t in Layout.Panels.SelectMany(f => f.Tabs)) t.Items.RemoveAll(i => string.Equals(i, n, StringComparison.OrdinalIgnoreCase));
            PlaceFree(n, s, c, r, occ, scan: !near.HasValue);
        }
        RenderAll();
        SaveSoon();
    }

    public void OnKey(DesktopSurface s, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox) return;
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control), shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var names = SelectedNames();
        switch (e.Key)
        {
            case Key.Escape:
                ClearSelection();
                break;
            case Key.Left:
            case Key.Right:
            case Key.Up:
            case Key.Down:
                MoveSelection(s, e.Key, shift);
                break;
            case Key.Delete or Key.F2 or Key.X when names.Count > 0 && (e.Key != Key.X || ctrl) && AnyItemLocked(names):
            case Key.V when ctrl && TabLocked(_ctxTab):
                break; // contents locked: swallow the key
            case Key.Delete when names.Count > 0:
                ShellActions.InvokeVerb(s.Hwnd, names, "delete", shift);
                if (!shift && AnyGone(names)) RememberFileOp("Delete"); // Shift+Del is permanent: nothing to undo
                ScheduleRefresh();
                break;
            case Key.F2 when names.Count == 1:
                FindView(names[0])?.BeginRename();
                break;
            case Key.F5:
                Refresh();
                break;
            case Key.Enter when names.Count > 0:
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) ShellActions.InvokeVerb(s.Hwnd, names, "properties");
                else foreach (var n in names.Take(15)) ShellActions.Open(s.Hwnd, n);
                break;
            case Key.A when ctrl:
                SetSelection(s.AllIconViews.Where(v => v.IsVisible).Select(v => v.Entry.ParsingName));
                break;
            case Key.C when ctrl && names.Count > 0:
                ShellActions.InvokeVerb(s.Hwnd, names, "copy");
                break;
            case Key.X when ctrl && names.Count > 0:
                ShellActions.InvokeVerb(s.Hwnd, names, "cut");
                break;
            case Key.V when ctrl:
                Paste(s);
                break;
            case Key.PageUp when ctrl:
                StepPage(s, -1);
                break;
            case Key.PageDown when ctrl:
                StepPage(s, 1);
                break;
            case Key.Z when ctrl && !shift:
                Undo(s);
                break;
            case Key.Y when ctrl:
            case Key.Z when ctrl && shift:
                Redo(s);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    void MoveSelection(DesktopSurface s, Key key, bool shift)
    {
        var visible = s.AllIconViews.Where(v => v.IsVisible).ToList();
        if (visible.Count == 0) return;

        string? curName = _focus ?? _anchor;
        var cur = _selection.Count > 0 && curName != null
            ? visible.FirstOrDefault(v => string.Equals(v.Entry.ParsingName, curName, StringComparison.OrdinalIgnoreCase))
            : null;
        if (cur == null)
        {
            var first = visible
                .Select(v => (View: v, Pos: v.TranslatePoint(new Point(0, 0), s.Root)))
                .OrderBy(x => x.Pos.Y)
                .ThenBy(x => x.Pos.X)
                .First().View;
            SelectOnly(first);
            first.BringIntoView();
            return;
        }

        var (dx, dy) = key switch
        {
            Key.Left => (-1.0, 0.0),
            Key.Right => (1.0, 0.0),
            Key.Up => (0.0, -1.0),
            _ => (0.0, 1.0),
        };
        var curCenter = cur.TranslatePoint(new Point(cur.ActualWidth / 2, cur.ActualHeight / 2), s.Root);
        IconView? best = null;
        double bestScore = double.MaxValue;
        foreach (var v in visible)
        {
            if (v == cur || v.Tab != cur.Tab) continue;
            var c = v.TranslatePoint(new Point(v.ActualWidth / 2, v.ActualHeight / 2), s.Root);
            double vx = c.X - curCenter.X, vy = c.Y - curCenter.Y;
            double along = vx * dx + vy * dy;
            if (along <= 0) continue;
            double perp = Math.Abs(vx * dy - vy * dx);
            double score = along + 3 * perp;
            if (score < bestScore) { bestScore = score; best = v; }
        }
        if (best == null) return;
        if (shift) RangeSelect(best);
        else SelectOnly(best);
        best.BringIntoView();
    }

    void Paste(DesktopSurface s)
    {
        string? folder = null;
        if (_ctxTab?.Kind == TabKind.Portal) folder = _ctxTab.PortalCurrent ?? _ctxTab.PortalPath;
        else
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                    foreach (var f in Clipboard.GetFileDropList())
                        if (f != null) AddPending(Path.GetFileName(f), _ctxTab?.Kind == TabKind.Items ? _ctxTab.Id : null, s, null, false);
            }
            catch { }
        }
        bool files = false;
        try { files = Clipboard.ContainsFileDropList(); } catch { }
        if (ShellActions.InvokeBackgroundVerb(s.Hwnd, folder, "paste") && files) RememberFileOp("Paste");
        ScheduleRefresh();
    }

    void AddPending(string fileName, string? tabId, DesktopSurface s, Point? at, bool rename)
    {
        var (c, r) = at.HasValue ? s.CellAt(at.Value) : (0, 0);
        _pending.Add(new Pending(fileName, tabId, s.MonitorId, c, r, DateTime.Now.AddSeconds(30), rename));
    }

    // ==== Quick-hide =============================================================================

    public void ToggleQuickHide()
    {
        QuickHidden = !QuickHidden;
        if (QuickHidden) ClearSelection();
        foreach (var s in Surfaces) s.ApplyQuickHide(true);
    }

    // ==== Settings application ===================================================================

    public void ApplyTint()
    {
        uint argb = 0;
        if (Settings.TintMode == TintMode.Fixed)
        {
            var c = PanelControl.ParseColor(Settings.TintColor, Colors.LightSteelBlue);
            argb = 0xFF000000u | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        }
        else if (Settings.TintMode == TintMode.Adaptive && IconLoader.WallpaperAverageColor() is { } wc)
            argb = 0xFF000000u | ((uint)wc.R << 16) | ((uint)wc.G << 8) | wc.B;
        Icons.SetTint(argb, Settings.TintStrength);
        Icons.Clear();
    }

    public void ApplyAppearanceSettings(bool rebuild = false, bool updateBackdrops = false, bool updateTint = false)
    {
        Store.SaveSettings();
        if (updateTint) ApplyTint();
        RenderAll(rebuild: rebuild);
        if (updateTint && !rebuild)
            foreach (var s in Surfaces) s.RefreshIcons();
        if (updateBackdrops) UpdateBackdrops();
    }

    public void ApplySettings()
    {
        Store.SaveSettings();
        ApplyTint();
        Refresh();
        RenderAll(rebuild: true);
        UpdateBackdrops();
    }

    public void OnWallpaperChanged()
    {
        UpdateBackdrops();
        if (Settings.TintMode != TintMode.Adaptive) return;
        ApplyTint();
        RenderAll(rebuild: true);
    }

    public void RequestSettings() => SettingsRequested?.Invoke();
    public void RequestExit() => ExitRequested?.Invoke();

    /// <summary>Applies the rules to every loose desktop icon ("Sort desktop now").</summary>
    public int ApplyRulesNow()
    {
        if (LayoutLocked) return 0;
        string before = CaptureLayout();
        int moved = 0;
        foreach (var name in Layout.FreeIcons.Keys.ToList())
        {
            if (!_desktop.TryGetValue(name, out var e)) continue;
            var tabId = RuleEngine.Match(Settings.Rules, e, Layout);
            if (tabId == null || Layout.FindTab(tabId) is not { } tab) continue;
            if (IsContentsLocked(Layout.PanelOfTab(tab.Id))) continue;
            Layout.FreeIcons.Remove(name);
            tab.Items.Add(name);
            moved++;
        }
        if (moved > 0)
        {
            Remember("Sort icons into panels", before);
            RenderAll();
            SaveSoon();
        }
        return moved;
    }
}
