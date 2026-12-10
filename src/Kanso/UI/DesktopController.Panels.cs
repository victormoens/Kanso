using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Kanso.Core;
using Kanso.Model;
using Kanso.Native;
using Kanso.Shell;

namespace Kanso.UI;

public sealed partial class DesktopController
{
    // ==== Panel lifecycle ========================================================================

    public PanelModel? CreatePanel(DesktopSurface s, Rect r, string? portalPath = null, bool capture = true)
    {
        if (LayoutLocked) return null;
        var fm = new PanelModel { Monitor = s.MonitorId, Page = CurrentPage(s), X = r.X, Y = r.Y, Width = Math.Max(160, r.Width), Height = Math.Max(100, r.Height) };
        var tab = fm.Tabs[0];
        Remember(portalPath != null ? "Create folder portal" : "Create panel", key: CreateKey(fm));
        if (portalPath != null)
        {
            tab.Kind = TabKind.Portal;
            tab.PortalPath = tab.PortalCurrent = portalPath;
            tab.Title = PortalTitle(portalPath);
            tab.Sort = SortBy.Name;
        }
        else if (capture)
        {
            // Icons inside the drawn rectangle move into the new panel.
            var inside = s.AllIconViews.Where(v => v.Tab == null).Where(v =>
            {
                var tl = v.TranslatePoint(new Point(0, 0), s.Root);
                return r.Contains(new Point(tl.X + v.ActualWidth / 2, tl.Y + v.ActualHeight / 2));
            }).OrderBy(v => Layout.FreeIcons.TryGetValue(v.Entry.ParsingName, out var p) ? p.Col * 1000 + p.Row : 0).ToList();
            foreach (var v in inside)
            {
                Layout.FreeIcons.Remove(v.Entry.ParsingName);
                tab.Items.Add(v.Entry.ParsingName);
            }
        }
        Layout.Panels.Add(fm);
        RenderAll();
        SaveSoon();
        if (portalPath == null) s.ViewOf(fm)?.BeginTitleRename();
        return fm;
    }

    /// <summary>Key of the "create" entry, so the title typed right after creating isn't a separate undo step.</summary>
    static string CreateKey(PanelModel m) => "create:" + m.Id;

    static string PortalTitle(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\'));
        return string.IsNullOrEmpty(name) ? path : name;
    }

    Rect DefaultRectAt(DesktopSurface s, Point p)
    {
        double w = Math.Max(300, DesktopSurface.CellWidth(Settings.IconSize) * 4 + 12), h = Math.Max(200, DesktopSurface.CellHeight(Settings.IconSize) * 2 + PanelControl.TitleH + 12);
        return new Rect(Math.Clamp(p.X - 20, 0, Math.Max(0, s.Root.ActualWidth - w)), Math.Clamp(p.Y - 10, 0, Math.Max(0, s.Root.ActualHeight - h)), w, h);
    }

    public void CreatePortalInteractive(DesktopSurface s, Rect r)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder to show in the portal" };
        if (dlg.ShowDialog() == true) CreatePanel(s, r, dlg.FolderName);
    }

    public void DeletePanel(PanelControl fc)
    {
        var m = fc.Model;
        if (LayoutLocked || IsContentsLocked(m)) return;
        bool hasItems = m.Tabs.Any(t => t.Kind == TabKind.Items && t.Items.Count > 0);
        string msg = hasItems
            ? $"Remove the panel \"{m.Active.Title}\"?\n\nIts icons go back onto the desktop. No files are deleted."
            : $"Remove the panel \"{m.Active.Title}\"?";
        if (MessageBox.Show(msg, "Kanso", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        Remember("Remove panel");
        var items = m.Tabs.Where(t => t.Kind == TabKind.Items).SelectMany(t => t.Items).ToList();
        Layout.Panels.Remove(m);
        foreach (var t in m.Tabs) RemoveTabState(t);
        MoveToFree(items, fc.Surface, new Point(m.X, m.Y));
    }

    void RemoveTabState(PanelTab t)
    {
        if (_portals.Remove(t.Id, out var ps))
        {
            ps.Version++;
            ps.Debounce?.Stop();
            ps.Watcher?.Dispose();
        }
        Settings.Rules.RemoveAll(r => r.TargetTabId == t.Id);
    }

    public void ToggleRollup(PanelControl fc)
    {
        Remember(fc.Model.RolledUp ? "Unroll panel" : "Roll up panel");
        fc.Model.RolledUp = !fc.Model.RolledUp;
        fc.SetExpanded(false);
        fc.AnimateHeight(fc.Model.RolledUp ? PanelControl.TitleH : fc.Model.Height);
        fc.Render(TabEntries(fc.Model.Active));
        SaveSoon();
    }

    /// <summary>A move or resize gesture ended. <paramref name="before"/> is the layout when it started.</summary>
    public void PanelMoved(PanelControl fc, string? before = null, string description = "Move panel")
    {
        // Dropped on another monitor? Move the panel to that surface.
        Win32.GetCursorPos(out var pt);
        var target = Surfaces.FirstOrDefault(s => s.ContainsScreenPoint(pt));
        if (target != null && target != fc.Surface)
        {
            var local = target.FromScreen(pt);
            fc.Model.Monitor = target.MonitorId;
            fc.Model.Page = CurrentPage(target);
            fc.Model.X = Math.Max(0, local.X - fc.Model.Width / 2);
            fc.Model.Y = Math.Max(0, local.Y - PanelControl.TitleH / 2);
            RenderAll();
        }
        if (before != null) Remember(description, before);
        SaveSoon();
    }

    public void SetActiveTab(PanelControl fc, int index)
    {
        fc.Model.ActiveTab = Math.Clamp(index, 0, fc.Model.Tabs.Count - 1);
        fc.Render(TabEntries(fc.Model.Active));
        SaveSoon();
    }

    public void RenameTab(PanelControl fc, string title)
    {
        if (fc.Model.Active.Title != title)
        {
            // Naming a panel/tab right after creating it belongs to the "create" step.
            if (History.NextUndo is { } top && top.Key == CreateKey(fc.Model) && DateTime.Now - top.Time < TimeSpan.FromMinutes(2)) top.Key = null;
            else Remember(fc.Model.Tabs.Count > 1 ? "Rename tab" : "Rename panel");
        }
        fc.Model.Active.Title = title;
        fc.Render(TabEntries(fc.Model.Active));
        SaveSoon();
    }

    public void NewTab(PanelControl fc, string? portalPath = null)
    {
        if (LayoutLocked) return;
        Remember("New tab", key: CreateKey(fc.Model));
        var tab = new PanelTab { Title = "New Tab" };
        if (portalPath != null)
        {
            tab.Kind = TabKind.Portal; tab.PortalPath = tab.PortalCurrent = portalPath; tab.Title = PortalTitle(portalPath); tab.Sort = SortBy.Name;
        }
        fc.Model.Tabs.Add(tab);
        fc.Model.ActiveTab = fc.Model.Tabs.Count - 1;
        fc.Render(TabEntries(tab));
        SaveSoon();
        if (portalPath == null) fc.BeginTitleRename();
    }

    public void CloseTab(PanelControl fc, int index)
    {
        var m = fc.Model;
        if (LayoutLocked || (m.Tabs[index].Kind == TabKind.Items && IsContentsLocked(m))) return;
        if (m.Tabs.Count <= 1) { DeletePanel(fc); return; }
        Remember("Close tab");
        var tab = m.Tabs[index];
        m.Tabs.RemoveAt(index);
        m.ActiveTab = Math.Clamp(m.ActiveTab >= index ? m.ActiveTab - 1 : m.ActiveTab, 0, m.Tabs.Count - 1);
        RemoveTabState(tab);
        if (tab.Kind == TabKind.Items) MoveToFree(tab.Items, fc.Surface, new Point(m.X, m.Y));
        else RenderAll();
        SaveSoon();
    }

    public void MergePanels(PanelControl source, PanelControl target, string? before = null)
    {
        var s = source.Model; var t = target.Model;
        if (LayoutLocked || IsPanelFixed(s) || IsPanelFixed(t)) return;
        Remember("Combine panels", before);
        int first = t.Tabs.Count;
        t.Tabs.AddRange(s.Tabs);
        t.ActiveTab = first + s.ActiveTab;
        Layout.Panels.Remove(s);
        RenderAll();
        SaveSoon();
    }

    public void MoveTabToPanel(PanelControl source, int index, PanelControl target)
    {
        if (index < 0 || index >= source.Model.Tabs.Count) return;
        if (LayoutLocked || IsPanelFixed(source.Model) || IsPanelFixed(target.Model)) return;
        Remember("Move tab");
        var tab = source.Model.Tabs[index];
        source.Model.Tabs.RemoveAt(index);
        source.Model.ActiveTab = Math.Clamp(source.Model.ActiveTab, 0, Math.Max(0, source.Model.Tabs.Count - 1));
        target.Model.Tabs.Add(tab);
        target.Model.ActiveTab = target.Model.Tabs.Count - 1;
        if (source.Model.Tabs.Count == 0) Layout.Panels.Remove(source.Model);
        RenderAll();
        SaveSoon();
    }

    public void DetachTab(PanelControl source, int index, Point surfacePt)
    {
        var m = source.Model;
        if (index < 0 || index >= m.Tabs.Count || m.Tabs.Count < 2) return;
        if (IsPanelFixed(m)) return;
        Remember("Detach tab");
        var tab = m.Tabs[index];
        m.Tabs.RemoveAt(index);
        m.ActiveTab = Math.Clamp(m.ActiveTab, 0, m.Tabs.Count - 1);

        Win32.GetCursorPos(out var pt);
        var s = Surfaces.FirstOrDefault(x => x.ContainsScreenPoint(pt)) ?? source.Surface;
        var p = s == source.Surface ? surfacePt : s.FromScreen(pt);
        var fm = new PanelModel
        {
            Monitor = s.MonitorId, Page = CurrentPage(s), X = Math.Max(0, p.X - m.Width / 2), Y = Math.Max(0, p.Y - 10),
            Width = m.Width, Height = m.Height, Color = m.Color, Opacity = m.Opacity, Effect = m.Effect, IconSize = m.IconSize,
            Tabs = new List<PanelTab> { tab },
        };
        Layout.Panels.Add(fm);
        RenderAll();
        SaveSoon();
    }

    // ==== Menus ==================================================================================

    static readonly (string Name, string Color)[] Palette =
    {
        ("Black", "#000000"), ("Graphite", "#3A3A3A"), ("White", "#FFFFFF"), ("Blue", "#1E5AA8"), ("Sky", "#3FA7D6"),
        ("Teal", "#138D90"), ("Green", "#2E8B3E"), ("Lime", "#8CBF26"), ("Yellow", "#D9A400"), ("Orange", "#D9622B"),
        ("Red", "#C4314B"), ("Pink", "#D8478C"), ("Purple", "#7E4BC4"),
    };

    List<MenuSpec> PanelMenuItems(PanelControl fc)
    {
        var m = fc.Model;
        var tab = m.Active;
        var s = fc.Surface;
        bool layoutLocked = LayoutLocked, contentsLocked = IsContentsLocked(m);
        var items = new List<MenuSpec>();
        if (!layoutLocked) items.Add(MenuSpec.Item(m.Tabs.Count > 1 ? "Rename tab" : "Rename panel", fc.BeginTitleRename));

        var sort = new List<MenuSpec>();
        foreach (var (label, by) in new[] { ("Name", SortBy.Name), ("Item type", SortBy.Type), ("Size", SortBy.Size), ("Date modified", SortBy.Date) })
            sort.Add(MenuSpec.Item(label, () => Change(fc, "Sort panel", () => tab.Sort = by), tab.Sort == by));
        if (tab.Kind == TabKind.Items) sort.Add(MenuSpec.Item("Manual (drag to arrange)", () => Change(fc, "Sort panel", () => tab.Sort = SortBy.Manual), tab.Sort == SortBy.Manual));
        sort.Add(MenuSpec.Sep);
        sort.Add(MenuSpec.Item("Descending", () => Change(fc, "Sort panel", () => tab.SortDescending = !tab.SortDescending), tab.SortDescending));
        items.Add(new MenuSpec { Text = "Sort by", Children = sort });

        items.Add(MenuSpec.Sub("Icon size",
            MenuSpec.Item("Large icons", () => Change(fc, "Change icon size", () => m.IconSize = 96), m.IconSize == 96),
            MenuSpec.Item("Medium icons", () => Change(fc, "Change icon size", () => m.IconSize = 48), m.IconSize == 48),
            MenuSpec.Item("Small icons", () => Change(fc, "Change icon size", () => m.IconSize = 32), m.IconSize == 32),
            MenuSpec.Sep,
            MenuSpec.Item("Same as desktop", () => Change(fc, "Change icon size", () => m.IconSize = null), m.IconSize == null)));

        if (!IsPanelFixed(m)) items.Add(new MenuSpec { Text = "Size", Children = SizeMenu(fc) });
        if (LineUpMenu(s) is { } lineUp) items.Add(lineUp);

        var colors = Palette.Select(p => MenuSpec.Item(p.Name, () => Change(fc, "Change panel color", () => m.Color = p.Color, "color:" + m.Id), string.Equals(m.Color, p.Color, StringComparison.OrdinalIgnoreCase))).ToList();
        colors.Add(MenuSpec.Sep);
        colors.Add(MenuSpec.Item("Custom…", () => PickColor(fc)));
        colors.Add(MenuSpec.Item("Default", () => Change(fc, "Change panel color", () => m.Color = null, "color:" + m.Id), m.Color == null));
        items.Add(new MenuSpec { Text = "Color", Children = colors });

        var trans = new List<MenuSpec>();
        foreach (var pct in new[] { 0, 20, 40, 60, 75, 90, 100 })
        {
            double op = 1 - pct / 100.0;
            trans.Add(MenuSpec.Item($"{pct}%", () => Change(fc, "Change panel transparency", () => m.Opacity = op, "opacity:" + m.Id), m.Opacity.HasValue && Math.Abs(m.Opacity.Value - op) < 0.01));
        }
        trans.Add(MenuSpec.Sep);
        trans.Add(MenuSpec.Item("Default", () => Change(fc, "Change panel transparency", () => m.Opacity = null, "opacity:" + m.Id), m.Opacity == null));
        items.Add(new MenuSpec { Text = "Transparency", Children = trans });

        void SetEffect(BackgroundEffect? fx) { Change(fc, "Change background effect", () => m.Effect = fx, "effect:" + m.Id); UpdateBackdrops(); }
        items.Add(MenuSpec.Sub("Background effect",
            MenuSpec.Item("Blur", () => SetEffect(BackgroundEffect.Blur), m.Effect == BackgroundEffect.Blur),
            MenuSpec.Item("Acrylic", () => SetEffect(BackgroundEffect.Acrylic), m.Effect == BackgroundEffect.Acrylic),
            MenuSpec.Item("None (transparent)", () => SetEffect(BackgroundEffect.None), m.Effect == BackgroundEffect.None),
            MenuSpec.Sep,
            MenuSpec.Item("Default", () => SetEffect(null), m.Effect == null)));

        if (tab.Kind == TabKind.Items && !contentsLocked && !Policy.DisableSettings)
        {
            var auto = RuleEngine.Kinds.Select(k => MenuSpec.Item(KindLabel(k), () => ToggleKindRule(tab, k), HasKindRule(tab, k))).ToList();
            auto.Add(MenuSpec.Sep);
            auto.Add(MenuSpec.Item("Edit rules…", RequestSettings));
            items.Add(new MenuSpec { Text = "Automatically sort into this panel", Children = auto });
        }
        items.Add(MenuSpec.Sep);
        items.Add(MenuSpec.Item("Roll up", () => ToggleRollup(fc), m.RolledUp));
        items.Add(MenuSpec.Item("Lock position and size", () => { Remember(m.Locked ? "Unlock panel" : "Lock panel"); m.Locked = !m.Locked; Rerender(fc); }, m.Locked || layoutLocked, disabled: layoutLocked));
        items.Add(MenuSpec.Item("Lock contents", () => { Remember(m.LockContents ? "Unlock panel contents" : "Lock panel contents"); m.LockContents = !m.LockContents; Rerender(fc); }, contentsLocked, disabled: AllContentsLocked));
        items.Add(MenuSpec.Item("Stay visible on quick-hide", () => { m.ExcludeFromQuickHide = !m.ExcludeFromQuickHide; SaveSoon(); }, m.ExcludeFromQuickHide));
        if (MovePageMenu(fc) is { } movePage) items.Add(movePage);

        if (tab.Kind == TabKind.Portal)
        {
            string cur = tab.PortalCurrent ?? tab.PortalPath ?? "";
            items.Add(MenuSpec.Sep);
            items.Add(MenuSpec.Item("Open folder in Explorer", () => ShellActions.OpenPath(cur)));
            items.Add(MenuSpec.Item("Back to top folder", () => PortalNavigate(fc, tab.PortalPath!), disabled: string.Equals(cur, tab.PortalPath, StringComparison.OrdinalIgnoreCase)));
            if (!contentsLocked) items.Add(MenuSpec.Item("Change folder…", () =>
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder to show in the portal", InitialDirectory = tab.PortalPath };
                if (dlg.ShowDialog() != true) return;
                Remember("Change portal folder");
                bool defaultTitle = tab.Title == PortalTitle(tab.PortalPath ?? "");
                tab.PortalPath = tab.PortalCurrent = dlg.FolderName;
                if (defaultTitle) tab.Title = PortalTitle(dlg.FolderName);
                LoadPortal(tab, true);
                Rerender(fc);
            }));
        }

        if (!layoutLocked)
        {
            items.Add(MenuSpec.Sep);
            items.Add(MenuSpec.Item("New tab", () => NewTab(fc)));
            items.Add(MenuSpec.Item("New folder portal tab…", () =>
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder for the new tab" };
                if (dlg.ShowDialog() == true) NewTab(fc, dlg.FolderName);
            }));
            if (m.Tabs.Count > 1)
            {
                int idx = m.ActiveTab;
                if (!m.Locked) items.Add(MenuSpec.Item("Detach this tab", () => DetachTab(fc, idx, new Point(m.X + 40, m.Y + 40))));
                if (!(contentsLocked && tab.Kind == TabKind.Items)) items.Add(MenuSpec.Item("Close this tab", () => CloseTab(fc, idx)));
            }
            if (!contentsLocked)
            {
                items.Add(MenuSpec.Sep);
                items.Add(MenuSpec.Item("Remove panel…", () => DeletePanel(fc)));
            }
            items.Add(MenuSpec.Sep);
            items.Add(MenuSpec.Item("Create new panel", () => CreatePanel(s, DefaultRectAt(s, new Point(m.X + 30, m.Y + m.Height + 12)), capture: false)));
        }
        if (!Policy.DisableSettings) { items.Add(MenuSpec.Sep); items.Add(MenuSpec.Item("Kanso settings…", RequestSettings)); }
        return items;
    }

    // ==== Grid sizes and lining up ===============================================================

    static readonly (int Rows, int Cols)[][] GridPresets =
    {
        new[] { (1, 2), (1, 3), (1, 4), (1, 5), (1, 6) },
        new[] { (2, 2), (2, 3), (2, 4), (2, 5), (2, 6) },
        new[] { (3, 3), (3, 4), (3, 5), (3, 6), (4, 4), (4, 5), (4, 6) },
        new[] { (2, 1), (3, 1), (4, 1), (5, 1) },
    };

    List<MenuSpec> SizeMenu(PanelControl fc)
    {
        var m = fc.Model;
        int icon = m.IconSize ?? Settings.IconSize;
        var items = new List<MenuSpec> { MenuSpec.Item("Rows × icons", () => { }, disabled: true) };
        foreach (var group in GridPresets)
        {
            foreach (var (rows, cols) in group)
            {
                var size = PanelControl.SizeForGrid(cols, rows, icon);
                bool current = Math.Abs(m.Width - size.Width) < 0.5 && Math.Abs(m.Height - size.Height) < 0.5;
                items.Add(MenuSpec.Item($"{rows} × {cols}", () => SetGridSize(fc, cols, rows), current));
            }
            items.Add(MenuSpec.Sep);
        }
        // Keep the current number of columns and add or remove rows so every icon shows.
        int fitCols = PanelControl.ColumnsFor(m.Width, icon);
        int count = TabEntries(m.Active).Count;
        int fitRows = Math.Max(1, (count + fitCols - 1) / fitCols);
        items.Add(MenuSpec.Item($"Fit to contents ({fitRows} × {fitCols})", () => SetGridSize(fc, fitCols, fitRows)));
        return items;
    }

    void SetGridSize(PanelControl fc, int cols, int rows)
    {
        var m = fc.Model;
        var root = fc.Surface.Root;
        var size = PanelControl.SizeForGrid(cols, rows, m.IconSize ?? Settings.IconSize);
        Change(fc, "Resize panel", () =>
        {
            m.Width = Math.Min(size.Width, root.ActualWidth);
            m.Height = Math.Min(size.Height, root.ActualHeight);
            // Grow toward the free side when the new size would run off the screen.
            m.X = Math.Clamp(m.X, 0, Math.Max(0, root.ActualWidth - m.Width));
            m.Y = Math.Clamp(m.Y, 0, Math.Max(0, root.ActualHeight - m.Height));
        });
    }

    enum LineUp { Row, RowSpread, Column }

    MenuSpec? LineUpMenu(DesktopSurface s)
    {
        if (LayoutLocked || PanelsOn(s).Count(f => !f.Locked) < 2) return null;
        return MenuSpec.Sub("Line up panels",
            MenuSpec.Item("In a row", () => LineUpPanels(s, LineUp.Row)),
            MenuSpec.Item("In a row, spread across the screen", () => LineUpPanels(s, LineUp.RowSpread)),
            MenuSpec.Item("In a column", () => LineUpPanels(s, LineUp.Column)));
    }

    /// <summary>
    /// Puts the movable panels on this page next to each other with even gaps, keeping their current order.
    /// Rows start at the top-left panel and wrap to a new row when the screen is full; columns likewise.
    /// </summary>
    void LineUpPanels(DesktopSurface s, LineUp how)
    {
        var panels = PanelsOn(s).Where(f => !IsPanelFixed(f)).ToList();
        if (panels.Count < 2) return;
        const double Gap = 6; // same gap the snapping uses
        double screenW = s.Root.ActualWidth, screenH = s.Root.ActualHeight;
        double x0 = panels.Min(f => f.X), y0 = panels.Min(f => f.Y);
        static double VisibleHeight(PanelModel f) => f.RolledUp ? PanelControl.TitleH : f.Height;

        string before = CaptureLayout();
        if (how == LineUp.Column)
        {
            double x = x0, y = y0, colW = 0;
            foreach (var f in panels.OrderBy(f => f.Y).ThenBy(f => f.X))
            {
                if (y > y0 && y + VisibleHeight(f) > screenH) { x += colW + Gap; y = y0; colW = 0; }
                f.X = x; f.Y = y;
                y += VisibleHeight(f) + Gap;
                colW = Math.Max(colW, f.Width);
            }
        }
        else
        {
            if (how == LineUp.RowSpread) x0 = 0;
            var rows = new List<List<PanelModel>>();
            var row = new List<PanelModel>();
            double used = 0;
            foreach (var f in panels.OrderBy(f => f.X).ThenBy(f => f.Y))
            {
                if (row.Count > 0 && x0 + used + f.Width > screenW) { rows.Add(row); row = new(); used = 0; }
                row.Add(f);
                used += f.Width + Gap;
            }
            rows.Add(row);

            double y = y0;
            foreach (var r in rows)
            {
                double gap = Gap, x = x0;
                if (how == LineUp.RowSpread)
                {
                    // Equal space between the panels and at both screen edges.
                    gap = Math.Max(0, (screenW - r.Sum(f => f.Width)) / (r.Count + 1));
                    x = gap;
                }
                foreach (var f in r) { f.X = Math.Round(x); f.Y = y; x += f.Width + gap; }
                y += r.Max(VisibleHeight) + Gap;
            }
        }
        foreach (var f in panels) f.Y = Math.Clamp(f.Y, 0, Math.Max(0, screenH - PanelControl.TitleH));
        Remember("Line up panels", before);
        RenderAll();
        SaveSoon();
    }

    static string KindLabel(string k) => k switch
    {
        "Folder" => "Folders", "Shortcut" => "Shortcuts", "Application" => "Programs", "Image" => "Pictures",
        "Video" => "Videos", "Audio" => "Music", "Document" => "Documents", "Archive" => "Archives", "Code" => "Code files", _ => k,
    };

    Rule? KindRule(PanelTab tab) => Settings.Rules.FirstOrDefault(r => r.TargetTabId == tab.Id && r.Name.StartsWith("Auto:") &&
        r.Conditions.Count == 1 && r.Conditions[0].Field == RuleField.Kind);

    static readonly char[] RuleSeparators = { ';', ',' };

    bool HasKindRule(PanelTab tab, string kind) =>
        KindRule(tab)?.Conditions[0].Value.Split(RuleSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(kind) == true;

    void ToggleKindRule(PanelTab tab, string kind)
    {
        var rule = KindRule(tab);
        if (rule == null)
        {
            rule = new Rule { Name = "Auto: " + tab.Title, TargetTabId = tab.Id, MatchAll = true, Conditions = { new RuleCondition { Field = RuleField.Kind, Value = "" } } };
            Settings.Rules.Add(rule);
        }
        var kinds = rule.Conditions[0].Value.Split(RuleSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (!kinds.Remove(kind)) kinds.Add(kind);
        rule.Conditions[0].Value = string.Join(";", kinds);
        if (kinds.Count == 0) Settings.Rules.Remove(rule);
        Store.SaveSettings();
        if (kinds.Contains(kind) &&
            MessageBox.Show($"Move the {KindLabel(kind).ToLower()} that are on the desktop now into \"{tab.Title}\"?", "Kanso",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            ApplyRulesNow();
    }

    void PickColor(PanelControl fc)
    {
        var cur = PanelControl.ParseColor(fc.Model.Color ?? Settings.PanelColor, Colors.Black);
        using var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true, Color = System.Drawing.Color.FromArgb(cur.R, cur.G, cur.B) };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        Change(fc, "Change panel color", () => fc.Model.Color = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}", "color:" + fc.Model.Id);
    }

    /// <summary>Applies a change from the panel menu as one undo step.</summary>
    void Change(PanelControl fc, string description, Action change, string? key = null)
    {
        string before = CaptureLayout();
        change();
        Remember(description, before, key);
        Rerender(fc);
    }

    void Rerender(PanelControl fc)
    {
        fc.Render(TabEntries(fc.Model.Active));
        SaveSoon();
    }

    public void ShowPanelMenu(PanelControl fc, bool contentArea)
    {
        Win32.GetCursorPos(out var pt);
        var tab = fc.Model.Active;
        NoteContext(fc.Surface, tab);
        ClearSelection();
        var items = PanelMenuItems(fc);
        if (contentArea && tab.Kind == TabKind.Portal)
        {
            string folder = tab.PortalCurrent ?? tab.PortalPath ?? "";
            ShellActions.ShowBackgroundMenu(fc.Surface.Hwnd, folder, pt, Array.Empty<MenuSpec>(), new[] { new MenuSpec { Text = "Panel", Children = items } });
            LoadPortal(tab, true);
        }
        else ShellActions.ShowOwnMenu(fc.Surface.Hwnd, pt, items);
    }

    public void ShowDesktopMenu(DesktopSurface s, Point p)
    {
        Win32.GetCursorPos(out var pt);
        ClearSelection();
        bool locked = LayoutLocked;
        int icon = Settings.IconSize;
        void SetIcon(int size) { Settings.IconSize = size; Store.SaveSettings(); RenderAll(rebuild: true); }
        var top = new List<MenuSpec>
        {
            MenuSpec.Sub("View",
                MenuSpec.Item("Large icons", () => SetIcon(96), icon == 96),
                MenuSpec.Item("Medium icons", () => SetIcon(48), icon == 48),
                MenuSpec.Item("Small icons", () => SetIcon(32), icon == 32),
                MenuSpec.Sep,
                MenuSpec.Item("Auto arrange icons", () => { Settings.AutoArrange = !Settings.AutoArrange; if (Settings.AutoArrange) ArrangeFree(Settings.DesktopSort); Store.SaveSettings(); }, Settings.AutoArrange, disabled: locked),
                MenuSpec.Sep,
                MenuSpec.Item("Show desktop icons", ToggleQuickHide, !QuickHidden)),
            new MenuSpec { Text = "Sort by", Disabled = locked, Children = new List<MenuSpec> {
                MenuSpec.Item("Name", () => SortDesktop(SortBy.Name)),
                MenuSpec.Item("Size", () => SortDesktop(SortBy.Size)),
                MenuSpec.Item("Item type", () => SortDesktop(SortBy.Type)),
                MenuSpec.Item("Date modified", () => SortDesktop(SortBy.Date)) } },
            MenuSpec.Item("Refresh", () => { Icons.Clear(); Refresh(); RenderAll(rebuild: true); }),
        };
        top.InsertRange(0, UndoMenuItems(s));
        var kanso = new List<MenuSpec>
        {
            MenuSpec.Item("Sort desktop icons into panels now", () => ApplyRulesNow()),
            MenuSpec.Item("Take layout snapshot", () => { Store.TakeSnapshot("manual"); }),
            MenuSpec.Sep,
            MenuSpec.Item(LayoutLockEnforced ? "Lock layout (set by administrator)" : "Lock layout", () => SetLayoutLock(!Settings.LockLayout), locked, disabled: LayoutLockEnforced),
            MenuSpec.Item(ContentsLockEnforced ? "Lock contents of all panels (set by administrator)" : "Lock contents of all panels", () => SetContentsLock(!Settings.LockContents), AllContentsLocked, disabled: ContentsLockEnforced),
            MenuSpec.Sep,
        };
        if (!Policy.DisableSettings) kanso.Add(MenuSpec.Item("Settings…", RequestSettings));
        if (!Policy.DisableExit) kanso.Add(MenuSpec.Item("Exit Kanso", RequestExit));
        var bottom = new List<MenuSpec>();
        if (!locked)
        {
            bottom.Add(MenuSpec.Item("Create panel here", () => CreatePanel(s, DefaultRectAt(s, p), capture: false)));
            bottom.Add(MenuSpec.Item("Create folder portal here…", () => CreatePortalInteractive(s, DefaultRectAt(s, p))));
            if (LineUpMenu(s) is { } lineUp) bottom.Add(lineUp);
        }
        if (Settings.PagesEnabled) bottom.Add(PagesMenu(s));
        bottom.Add(new MenuSpec { Text = "Kanso", Children = kanso });
        string? verb = ShellActions.ShowBackgroundMenu(s.Hwnd, null, pt, top, bottom);
        if (verb != null)
        {
            // A "New ▸ ..." item: put the new item where the user right-clicked and start renaming it.
            bool creates = verb is not ("paste" or "pastelink" or "undo" or "redo" or "refresh" or "properties" or "display" or "personalize");
            if (verb.StartsWith("paste", StringComparison.OrdinalIgnoreCase)) AddPending("*", null, s, p, false);
            else if (creates) AddPending("*", null, s, p, true);
            // Other "New ▸" items have no reliable verb; Explorer's changed "Undo New" label still orders them.
            if (verb is "paste" or "pastelink" or "NewFolder") RememberFileOp(verb == "NewFolder" ? "New" : "Paste");
            ScheduleRefresh();
        }
    }

    void SortDesktop(SortBy by)
    {
        string before = CaptureLayout();
        ArrangeFree(by);
        Remember("Sort desktop icons", before);
    }

    public void ShowDrawnPanelMenu(DesktopSurface s, Rect r, Action done)
    {
        if (LayoutLocked) { done(); ShowDesktopMenu(s, r.BottomRight); return; }
        Win32.GetCursorPos(out var pt);
        ShellActions.ShowOwnMenu(s.Hwnd, pt, new[]
        {
            MenuSpec.Item("Create panel here", () => CreatePanel(s, r)),
            MenuSpec.Item("Create folder portal here…", () => CreatePortalInteractive(s, r)),
            MenuSpec.Sep,
            MenuSpec.Item("Cancel", () => { }),
        });
        done();
    }
}
