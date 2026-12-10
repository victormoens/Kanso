using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Kanso.Core;
using Kanso.Model;

namespace Kanso.UI;

/// <summary>Settings window, built in code: General, Appearance, Icons, Rules, Snapshots, Administration.</summary>
public sealed class SettingsWindow : Window
{
    readonly DesktopController _c;
    readonly List<FrameworkElement> _layoutLockTargets = new();
    System.Windows.Threading.DispatcherTimer? _applyTimer;
    System.Windows.Threading.DispatcherTimer? _pkgDebounce;
    bool _pendingRefreshData, _pendingRebuild, _pendingBackdrop, _pendingTint;
    bool _closed;
    AppSettings S => _c.Settings;

    public SettingsWindow(DesktopController c)
    {
        _c = c;
        Title = "Kanso Settings";
        Width = 720; Height = 600;
        MinWidth = 560; MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontSize = 13;

        var tabs = new TabControl { Margin = new Thickness(10) };
        tabs.Items.Add(Page("General", General()));
        tabs.Items.Add(Page("Panel style", Appearance()));
        tabs.Items.Add(Page("Icons", IconsPage()));
        tabs.Items.Add(Page("Rules", RulesPage()));
        tabs.Items.Add(Page("Snapshots", SnapshotsPage()));
        tabs.Items.Add(Page("Administration", AdminPage()));
        tabs.Items.Add(Page("About", About()));

        var close = new Button { Content = "Close", Width = 90, Margin = new Thickness(10, 0, 10, 10), HorizontalAlignment = HorizontalAlignment.Right, IsCancel = true };
        close.Click += (_, _) => Close();
        var dock = new DockPanel();
        DockPanel.SetDock(close, Dock.Bottom);
        dock.Children.Add(close);
        dock.Children.Add(tabs);
        Content = dock;
        Closed += (_, _) =>
        {
            _closed = true;
            _pkgDebounce?.Stop();
            if (_applyTimer?.IsEnabled == true)
            {
                _applyTimer.Stop();
                if (_pendingRefreshData || _pendingRebuild || _pendingBackdrop || _pendingTint)
                    ApplyPending();
            }
            _c.Store.SaveSettings();
        };
    }

    void RegisterLayoutLockTarget(FrameworkElement el)
    {
        _layoutLockTargets.Add(el);
        ApplyLayoutLockState(el);
    }

    void ApplyLayoutLockState(FrameworkElement el)
    {
        el.IsEnabled = !_c.LayoutLocked;
        el.ToolTip = _c.LayoutLocked
            ? (_c.LayoutLockEnforced ? "Layout is locked by your administrator." : "Layout is locked. Unlock it under Administration first.")
            : null;
    }

    void UpdateLayoutLockTargets()
    {
        foreach (var el in _layoutLockTargets) ApplyLayoutLockState(el);
    }

    static TabItem Page(string header, UIElement content) =>
        new() { Header = header, Content = new ScrollViewer { Content = content, Padding = new Thickness(14), VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };

    static StackPanel Stack() => new() { Orientation = Orientation.Vertical };
    static TextBlock H(string t) => new() { Text = t, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, 12, 0, 6) };
    static TextBlock Note(string t) => new() { Text = t, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) };

    CheckBox Check(string label, bool value, Action<bool> set, bool rerender = true, bool rebuild = false, bool refreshData = false)
    {
        var cb = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 4, 0, 4) };
        cb.Checked += (_, _) => { set(true); Changed(rerender, rebuild: rebuild, refreshData: refreshData); };
        cb.Unchecked += (_, _) => { set(false); Changed(rerender, rebuild: rebuild, refreshData: refreshData); };
        return cb;
    }

    UIElement Slider(string label, double min, double max, double value, Action<double> set, string format = "0%", bool backdrop = false, bool tint = false)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        var lbl = new TextBlock { Text = label, Width = 200, VerticalAlignment = VerticalAlignment.Center };
        var val = new TextBlock { Width = 50, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Text = value.ToString(format) };
        var sl = new System.Windows.Controls.Slider { Minimum = min, Maximum = max, Value = value, VerticalAlignment = VerticalAlignment.Center };
        sl.ValueChanged += (_, e) => { val.Text = e.NewValue.ToString(format); set(e.NewValue); Changed(true, light: true, backdrop: backdrop, tint: tint); };
        DockPanel.SetDock(lbl, Dock.Left);
        DockPanel.SetDock(val, Dock.Right);
        row.Children.Add(lbl); row.Children.Add(val); row.Children.Add(sl);
        return row;
    }

    UIElement Combo<T>(string label, IEnumerable<(string, T)> options, T current, Action<T> set, bool backdrop = false, bool tint = false, bool rebuild = false, bool refreshData = false)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        var lbl = new TextBlock { Text = label, Width = 200, VerticalAlignment = VerticalAlignment.Center };
        var cb = new ComboBox { MinWidth = 180, HorizontalAlignment = HorizontalAlignment.Left };
        var opts = options.ToList();
        foreach (var (text, _) in opts) cb.Items.Add(text);
        cb.SelectedIndex = Math.Max(0, opts.FindIndex(o => Equals(o.Item2, current)));
        cb.SelectionChanged += (_, _) => { if (cb.SelectedIndex >= 0) { set(opts[cb.SelectedIndex].Item2); Changed(true, backdrop: backdrop, tint: tint, rebuild: rebuild, refreshData: refreshData); } };
        DockPanel.SetDock(lbl, Dock.Left);
        row.Children.Add(lbl); row.Children.Add(cb);
        return row;
    }

    UIElement ColorRow(string label, string current, Action<string> set, bool tint = false)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        var lbl = new TextBlock { Text = label, Width = 200, VerticalAlignment = VerticalAlignment.Center };
        var swatch = new Border { Width = 40, Height = 22, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Background = new SolidColorBrush(PanelControl.ParseColor(current, Colors.Black)), Margin = new Thickness(0, 0, 8, 0) };
        var btn = new Button { Content = "Choose…", Padding = new Thickness(10, 2, 10, 2), HorizontalAlignment = HorizontalAlignment.Left };
        btn.Click += (_, _) =>
        {
            var c = ((SolidColorBrush)swatch.Background).Color;
            using var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true, Color = System.Drawing.Color.FromArgb(c.R, c.G, c.B) };
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            string hex = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
            swatch.Background = new SolidColorBrush(PanelControl.ParseColor(hex, Colors.Black));
            set(hex);
            Changed(true, tint: tint);
        };
        DockPanel.SetDock(lbl, Dock.Left);
        DockPanel.SetDock(swatch, Dock.Left);
        row.Children.Add(lbl); row.Children.Add(swatch); row.Children.Add(btn);
        return row;
    }

    void ApplyPending()
    {
        bool refreshData = _pendingRefreshData, rebuild = _pendingRebuild, backdrop = _pendingBackdrop, tint = _pendingTint;
        _pendingRefreshData = _pendingRebuild = _pendingBackdrop = _pendingTint = false;
        if (refreshData) _c.ApplySettings();
        else _c.ApplyAppearanceSettings(rebuild: rebuild, updateBackdrops: backdrop, updateTint: tint);
    }

    void Changed(bool rerender, bool light = false, bool backdrop = false, bool tint = false, bool rebuild = false, bool refreshData = false)
    {
        if (!rerender)
        {
            _c.Store.SaveSettings();
            return;
        }
        _pendingRefreshData |= refreshData;
        _pendingRebuild |= rebuild;
        _pendingBackdrop |= backdrop;
        _pendingTint |= tint;

        if (!light)
        {
            _applyTimer?.Stop();
            _c.Store.SaveSettings();
            ApplyPending();
            return;
        }

        if (!_pendingRefreshData && !_pendingRebuild && !_pendingBackdrop && !_pendingTint)
            _c.ApplyAppearanceSettings(rebuild: false, updateBackdrops: false, updateTint: false);

        _applyTimer ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(250), System.Windows.Threading.DispatcherPriority.Background, (_, _) =>
        {
            _applyTimer!.Stop();
            _c.Store.SaveSettings();
            if (_pendingRefreshData || _pendingRebuild || _pendingBackdrop || _pendingTint)
                ApplyPending();
        }, Dispatcher);
        _applyTimer.Stop();
        _applyTimer.Start();
    }

    // ---- Pages -------------------------------------------------------------------------------

    UIElement General()
    {
        var p = Stack();
        p.Children.Add(H("Startup"));
        var startup = Check("Start Kanso when I sign in to Windows", S.StartWithWindows, v => { S.StartWithWindows = v; App.ApplyStartup(v); }, false);
        if (_c.Policy.ForceStartWithWindows.HasValue) { startup.IsEnabled = false; startup.Content += " (set by your administrator)"; }
        p.Children.Add(startup);

        p.Children.Add(H("Quick-hide"));
        p.Children.Add(Check("Double-click empty desktop to hide / show icons", S.QuickHideEnabled, v => S.QuickHideEnabled = v, false));
        p.Children.Add(Check("Hide panels too (panels set to \"Stay visible\" are kept)", S.HidePanelsToo, v => S.HidePanelsToo = v, false));

        p.Children.Add(H("Panels"));
        p.Children.Add(Combo("Rolled-up panels open on", new[] { ("Mouse hover", RollupMode.Hover), ("Click on the title", RollupMode.Click) }, S.RollupMode, v => S.RollupMode = v));
        p.Children.Add(Check("Snap panels to screen edges and to each other (hold Alt to disable)", S.SnapEnabled, v => S.SnapEnabled = v, false));
        p.Children.Add(Check("Sort new desktop items into panels using my rules", S.AutoApplyRules, v => S.AutoApplyRules = v, false));

        p.Children.Add(H("Desktop"));
        p.Children.Add(Combo("Desktop icon size", new[] { ("Large", 96), ("Medium", 48), ("Small", 32) }, S.IconSize, v => S.IconSize = v, rebuild: true));
        p.Children.Add(Check("Auto arrange desktop icons", S.AutoArrange, v => S.AutoArrange = v, refreshData: true));
        p.Children.Add(Check("Show hidden files", S.ShowHiddenFiles, v => S.ShowHiddenFiles = v, refreshData: true));

        p.Children.Add(H("Desktop pages"));
        p.Children.Add(Note("Pages give each monitor several desktops of panels and icons. Add pages from the desktop's right-click menu (Pages), switch with Ctrl+PageUp / Ctrl+PageDown or the dots at the bottom of the screen. Turning pages off gathers everything onto one page; no files are touched."));
        p.Children.Add(Check("Enable desktop pages", S.PagesEnabled, v => { S.PagesEnabled = v; _c.PagesSettingChanged(); }, false));
        p.Children.Add(Check("Switch pages by pushing the mouse against the screen edge", S.PageEdgeSwitch, v => { S.PageEdgeSwitch = v; _c.PagesSettingChanged(); }, false));
        return p;
    }

    UIElement Appearance()
    {
        var p = Stack();
        p.Children.Add(Note("These are the defaults for every panel. Individual panels can override the color, transparency, background effect and icon size from their right-click menu."));
        p.Children.Add(H("Background"));
        p.Children.Add(ColorRow("Panel color", S.PanelColor, v => S.PanelColor = v));
        p.Children.Add(Slider("Panel opacity", 0, 1, S.PanelOpacity, v => S.PanelOpacity = v));
        p.Children.Add(Slider("Title bar darkness", 0, 1, S.TitleBarOpacity, v => S.TitleBarOpacity = v));
        p.Children.Add(Slider("Corner radius", 0, 16, S.CornerRadius, v => S.CornerRadius = Math.Round(v), "0"));
        p.Children.Add(H("Background effect"));
        p.Children.Add(Note("Blur shows a frosted view of your wallpaper through the panel; Acrylic adds a light lift and a fine grain. The panel color and opacity above are laid on top as a tint."));
        p.Children.Add(Combo("Background effect", new[] { ("Blur", BackgroundEffect.Blur), ("Acrylic", BackgroundEffect.Acrylic), ("None (transparent)", BackgroundEffect.None) }, S.PanelEffect, v => S.PanelEffect = v, backdrop: true));
        p.Children.Add(Slider("Blur strength", 4, 80, S.BlurRadius, v => S.BlurRadius = Math.Round(v), "0", backdrop: true));
        p.Children.Add(Check("Acrylic grain texture", S.AcrylicNoise, v => S.AcrylicNoise = v));
        p.Children.Add(H("Title"));
        p.Children.Add(ColorRow("Title color", S.TitleColor, v => S.TitleColor = v));
        p.Children.Add(Combo("Title alignment", new[] { ("Left", "Left"), ("Center", "Center"), ("Right", "Right") }, S.TitleAlign, v => S.TitleAlign = v));
        p.Children.Add(Combo("Title size", new[] { ("Small", 12), ("Normal", 13), ("Large", 15), ("Extra large", 18) }, S.TitleFontSize, v => S.TitleFontSize = v));
        p.Children.Add(H("Labels"));
        p.Children.Add(Check("Drop shadow under icon labels", S.LabelShadow, v => S.LabelShadow = v, rebuild: true));
        return p;
    }

    UIElement IconsPage()
    {
        var p = Stack();
        p.Children.Add(H("Icon tint"));
        p.Children.Add(Note("Recolors every desktop icon toward one color for a calmer desktop. \"Match wallpaper\" picks the color from your wallpaper and follows it when the wallpaper changes."));
        p.Children.Add(Combo("Tint", new[] { ("Off", TintMode.Off), ("Fixed color", TintMode.Fixed), ("Match wallpaper", TintMode.Adaptive) }, S.TintMode, v => S.TintMode = v, tint: true));
        p.Children.Add(ColorRow("Tint color", S.TintColor, v => S.TintColor = v, tint: true));
        p.Children.Add(Slider("Tint strength", 0.1, 1, S.TintStrength, v => S.TintStrength = v, tint: true));

        p.Children.Add(H("Auto-fade icons"));
        p.Children.Add(Note("Icons fade into the background and come back when you point at them or at their panel."));
        p.Children.Add(Check("Fade icons until I point at them", S.AutoFadeEnabled, v => S.AutoFadeEnabled = v));
        p.Children.Add(Slider("Faded opacity", 0.05, 0.9, S.AutoFadeOpacity, v => S.AutoFadeOpacity = v));
        return p;
    }

    // ---- Rules -------------------------------------------------------------------------------

    UIElement RulesPage()
    {
        var root = new DockPanel();
        var intro = Note("Rules decide which panel a new desktop item goes into. They are checked from top to bottom and the first match wins. Tip: a panel's right-click menu has quick rules for common types.");
        DockPanel.SetDock(intro, Dock.Top);
        root.Children.Add(intro);

        var list = new ListBox { Width = 220, Margin = new Thickness(0, 6, 10, 0), DisplayMemberPath = "Name" };
        var editor = Stack();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        Button B(string t, Action a) { var b = new Button { Content = t, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 6, 0) }; b.Click += (_, _) => a(); return b; }

        void Reload(Rule? select = null)
        {
            list.ItemsSource = null;
            list.ItemsSource = S.Rules;
            list.SelectedItem = select;
        }

        buttons.Children.Add(B("Add", () =>
        {
            var r = new Rule
            {
                Name = "New rule",
                TargetTabId = _c.Layout.Panels.SelectMany(f => f.Tabs).FirstOrDefault(t => t.Kind == TabKind.Items)?.Id ?? "",
                Conditions = { new RuleCondition { Field = RuleField.Extension, Value = ".pdf" } },
            };
            S.Rules.Add(r);
            _c.Store.SaveSettings();
            Reload(r);
        }));
        buttons.Children.Add(B("Remove", () =>
        {
            if (list.SelectedItem is Rule r) { S.Rules.Remove(r); _c.Store.SaveSettings(); Reload(); }
        }));
        buttons.Children.Add(B("Up", () => Move(-1)));
        buttons.Children.Add(B("Down", () => Move(1)));
        buttons.Children.Add(B("Sort desktop now", () =>
        {
            int n = _c.ApplyRulesNow();
            MessageBox.Show(this, n == 0 ? "No desktop icons matched your rules." : $"Moved {n} icon(s) into panels.", "Kanso");
        }));
        void Move(int d)
        {
            if (list.SelectedItem is not Rule r) return;
            int i = S.Rules.IndexOf(r), j = i + d;
            if (j < 0 || j >= S.Rules.Count) return;
            S.Rules.RemoveAt(i); S.Rules.Insert(j, r);
            _c.Store.SaveSettings();
            Reload(r);
        }
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        DockPanel.SetDock(list, Dock.Left);
        root.Children.Add(list);
        root.Children.Add(new ScrollViewer { Content = editor, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 6, 0, 0) });

        list.SelectionChanged += (_, _) => BuildRuleEditor(editor, list.SelectedItem as Rule, () => { var sel = list.SelectedItem as Rule; Reload(sel); });
        Reload(S.Rules.FirstOrDefault());
        return root;
    }

    void BuildRuleEditor(StackPanel editor, Rule? rule, Action refreshList)
    {
        editor.Children.Clear();
        if (rule == null) { editor.Children.Add(Note("Select a rule or click Add.")); return; }
        void Save() => _c.Store.SaveSettings();

        var name = new TextBox { Text = rule.Name, Margin = new Thickness(0, 2, 0, 6) };
        name.TextChanged += (_, _) => { rule.Name = name.Text; Save(); };
        name.LostFocus += (_, _) => { rule.Name = name.Text; Save(); refreshList(); };
        editor.Children.Add(new TextBlock { Text = "Rule name" });
        editor.Children.Add(name);

        var enabled = new CheckBox { Content = "Enabled", IsChecked = rule.Enabled, Margin = new Thickness(0, 2, 0, 6) };
        enabled.Checked += (_, _) => { rule.Enabled = true; Save(); };
        enabled.Unchecked += (_, _) => { rule.Enabled = false; Save(); };
        editor.Children.Add(enabled);

        editor.Children.Add(new TextBlock { Text = "Put matching items into" });
        var target = new ComboBox { Margin = new Thickness(0, 2, 0, 6) };
        var tabs = _c.Layout.Panels.SelectMany(f => f.Tabs).Where(t => t.Kind == TabKind.Items).ToList();
        foreach (var t in tabs) target.Items.Add(t.Title);
        target.SelectedIndex = tabs.FindIndex(t => t.Id == rule.TargetTabId);
        target.SelectionChanged += (_, _) => { if (target.SelectedIndex >= 0) { rule.TargetTabId = tabs[target.SelectedIndex].Id; Save(); } };
        editor.Children.Add(target);
        if (tabs.Count == 0) editor.Children.Add(Note("Create a panel first (right-click drag on the desktop)."));

        var mode = new ComboBox { Margin = new Thickness(0, 2, 0, 6), Items = { "All conditions must match", "Any condition may match" }, SelectedIndex = rule.MatchAll ? 0 : 1 };
        mode.SelectionChanged += (_, _) => { rule.MatchAll = mode.SelectedIndex == 0; Save(); };
        editor.Children.Add(mode);

        editor.Children.Add(H("Conditions"));
        var condPanel = Stack();
        editor.Children.Add(condPanel);
        void BuildConds()
        {
            condPanel.Children.Clear();
            foreach (var cond in rule.Conditions.ToList())
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                var field = new ComboBox { Width = 170 };
                var fields = Enum.GetValues<RuleField>().ToList();
                foreach (var f in fields) field.Items.Add(FieldLabel(f));
                field.SelectedIndex = fields.IndexOf(cond.Field);
                var value = new TextBox { Text = cond.Value, Margin = new Thickness(6, 0, 6, 0) };
                var del = new Button { Content = "✕", Width = 26 };
                field.SelectionChanged += (_, _) => { cond.Field = fields[field.SelectedIndex]; Save(); value.ToolTip = FieldHint(cond.Field); };
                value.ToolTip = FieldHint(cond.Field);
                value.TextChanged += (_, _) => { cond.Value = value.Text; Save(); };
                value.LostFocus += (_, _) => { cond.Value = value.Text; Save(); };
                del.Click += (_, _) => { rule.Conditions.Remove(cond); Save(); BuildConds(); };
                DockPanel.SetDock(field, Dock.Left);
                DockPanel.SetDock(del, Dock.Right);
                row.Children.Add(field); row.Children.Add(del); row.Children.Add(value);
                condPanel.Children.Add(row);
            }
            var add = new Button { Content = "Add condition", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 4, 0, 0) };
            add.Click += (_, _) => { rule.Conditions.Add(new RuleCondition { Field = RuleField.Name, Value = "" }); Save(); BuildConds(); };
            condPanel.Children.Add(add);
        }
        BuildConds();
        editor.Children.Add(Note("Separate several values with ;  Names accept wildcards (Screenshot*). Kinds: " + string.Join(", ", RuleEngine.Kinds) + "."));
    }

    static string FieldLabel(RuleField f) => f switch
    {
        RuleField.Name => "Name contains / matches",
        RuleField.Extension => "Extension is",
        RuleField.Kind => "Kind is",
        RuleField.ShortcutTarget => "Shortcut target contains",
        RuleField.ModifiedWithinDays => "Modified within (days)",
        RuleField.ModifiedOlderThanDays => "Older than (days)",
        _ => f.ToString(),
    };

    static string FieldHint(RuleField f) => f switch
    {
        RuleField.Name => "e.g. Screenshot*;invoice",
        RuleField.Extension => "e.g. .pdf;.docx",
        RuleField.Kind => "e.g. Image;Video",
        RuleField.ShortcutTarget => @"e.g. Steam\steamapps",
        _ => "a number of days",
    };

    // ---- Snapshots ---------------------------------------------------------------------------

    UIElement SnapshotsPage()
    {
        var root = new DockPanel();
        var intro = Note("Snapshots save the position of every panel and icon. One is made automatically each day (the last 14 are kept). Layouts are also remembered separately for each monitor setup, so docking and undocking restores the right one.");
        DockPanel.SetDock(intro, Dock.Top);
        root.Children.Add(intro);

        var list = new ListBox { Margin = new Thickness(0, 6, 0, 0) };
        void Reload()
        {
            list.Items.Clear();
            foreach (var s in _c.Store.ListSnapshots())
                list.Items.Add(new ListBoxItem { Content = $"{s.Time:yyyy-MM-dd HH:mm:ss}   {s.Label}", Tag = s });
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        Button B(string t, Action a) { var b = new Button { Content = t, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 6, 0) }; b.Click += (_, _) => a(); buttons.Children.Add(b); return b; }
        B("Take snapshot", () => { _c.Store.TakeSnapshot("manual"); Reload(); });
        var restoreBtn = B("Restore", () =>
        {
            if (_c.LayoutLocked) return;
            if (list.SelectedItem is not ListBoxItem { Tag: Store.SnapshotInfo s }) return;
            if (MessageBox.Show(this, "Restore this layout? Your current layout is saved as a snapshot first.", "Kanso", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            if (_c.Store.RestoreSnapshot(s.Path)) { _c.OnDisplayChanged(); _c.Refresh(); UpdateLayoutLockTargets(); }
            Reload();
        });
        RegisterLayoutLockTarget(restoreBtn);
        B("Delete", () =>
        {
            if (list.SelectedItem is ListBoxItem { Tag: Store.SnapshotInfo s }) { try { System.IO.File.Delete(s.Path); } catch { } Reload(); }
        });
        B("Export layout…", () =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "Kanso layout (*.kanso)|*.kanso", FileName = "desktop.kanso" };
            if (dlg.ShowDialog(this) == true) _c.Store.Export(dlg.FileName);
        });
        var importBtn = B("Import layout…", () =>
        {
            if (_c.LayoutLocked) return;
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Kanso layout (*.kanso)|*.kanso" };
            if (dlg.ShowDialog(this) != true) return;
            var r = _c.Store.ImportPackage(dlg.FileName, null, null);
            if (r.Ok) { _c.OnDisplayChanged(); _c.ApplySettings(); UpdateLayoutLockTargets(); Reload(); }
            else MessageBox.Show(this, "Import failed: " + r.Message, "Kanso");
        });
        RegisterLayoutLockTarget(importBtn);
        B("Open folder", () => Shell.ShellActions.OpenPath(_c.Store.Dir));
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(list);
        Reload();
        return root;
    }

    // ---- Administration ----------------------------------------------------------------------

    UIElement AdminPage()
    {
        var p = Stack();
        var pol = _c.Policy;

        p.Children.Add(H("Administrator policy"));
        p.Children.Add(Note($@"Read from HKLM\{Policy.KeyPath}, then HKCU\{Policy.KeyPath}. A value under HKLM wins over the same value under HKCU. See docs\ADMIN.md."));
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        int row = 0;
        foreach (var (name, value, src) in pol.Describe())
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            void Cell(string text, int col, double opacity)
            {
                var tb = new TextBlock { Text = text, Opacity = opacity, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 8, 1), ToolTip = text };
                Grid.SetRow(tb, row); Grid.SetColumn(tb, col);
                grid.Children.Add(tb);
            }
            Cell(name, 0, 1); Cell(value, 1, src.Length > 0 ? 1 : 0.55); Cell(src, 2, 0.7);
            row++;
        }
        p.Children.Add(grid);

        p.Children.Add(H("Locks"));
        CheckBox LockBox(string label, bool value, bool enforced, Action<bool> set)
        {
            var cb = new CheckBox { Content = label + (enforced ? " (set by your administrator)" : ""), IsChecked = value, IsEnabled = !enforced, Margin = new Thickness(0, 4, 0, 4) };
            cb.Checked += (_, _) => set(true);
            cb.Unchecked += (_, _) => set(false);
            return cb;
        }
        p.Children.Add(LockBox("Lock layout: panels can't be moved, resized, created, removed, merged or split, and loose icons stay put",
            _c.LayoutLocked, _c.LayoutLockEnforced, v => { _c.SetLayoutLock(v); UpdateLayoutLockTargets(); }));
        p.Children.Add(LockBox("Lock the contents of all panels: nothing can be dragged in or out, renamed, deleted or cut",
            _c.AllContentsLocked, _c.ContentsLockEnforced, _c.SetContentsLock));
        p.Children.Add(Note("Single panels can be locked from their right-click menu (\"Lock position and size\", \"Lock contents\"). Opening items always works."));

        p.Children.Add(H("Central configuration"));
        if (pol.ConfigPath == null) p.Children.Add(Note("No central configuration (the ConfigPath policy is not set)."));
        else
        {
            var st = Deployment.ReadState(_c.Store);
            p.Children.Add(Note($"Source: {pol.ConfigPath}" + (pol.ConfigName != null ? $"   Configuration: {pol.ConfigName}" : "") +
                                $"\nRe-applied at every start: {(pol.ReapplyConfigAtLogon ? "yes" : "no (only when the source is newer)")}" +
                                (st != null ? $"\nLast applied: \"{st.Config}\" from {st.Source} on {st.AppliedAt:g}" : "\nNot applied yet.")));
            var apply = new Button { Content = "Apply central configuration now", Padding = new Thickness(8, 2, 8, 2), HorizontalAlignment = HorizontalAlignment.Left };
            apply.Click += (_, _) =>
            {
                if (_c.LayoutLocked) return;
                if (MessageBox.Show(this, "Replace your current layout and settings with the central configuration? A snapshot is taken first.", "Kanso", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
                var msg = Deployment.ApplyAtStartup(_c.Store, pol, null, force: true);
                _c.OnDisplayChanged(); _c.ApplySettings(); UpdateLayoutLockTargets();
                MessageBox.Show(this, msg ?? "", "Kanso");
            };
            RegisterLayoutLockTarget(apply);
            p.Children.Add(apply);
        }

        p.Children.Add(H("Configuration packages"));
        p.Children.Add(Note("A .kanso package can hold several named configurations (for example \"Developers\" and \"Sales\"). Selection rules pick one by user name, computer name or group; the default is used when no rule matches."));
        Button B(string t, Action a) { var b = new Button { Content = t, Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 6, 4) }; b.Click += (_, _) => a(); return b; }

        var pathBox = new TextBox { Margin = new Thickness(0, 0, 6, 0) };
        var pathRow = new DockPanel { Margin = new Thickness(0, 2, 0, 6) };
        var list = new ListBox { Height = 110, Margin = new Thickness(0, 0, 0, 4) };
        var status = Note("");
        var rules = new TextBox { AcceptsReturn = true, Height = 110, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        KansoPackage? pkg = null;
        int loadGen = 0;

        void LoadPkg()
        {
            _pkgDebounce?.Stop();
            int gen = ++loadGen;
            list.Items.Clear(); pkg = null; rules.Text = "";
            var path = pathBox.Text.Trim();
            if (path.Length == 0) { status.Text = "Choose a package file."; return; }
            status.Text = "Loading package…";
            string? configName = pol.ConfigName;
            Task.Run(() =>
            {
                if (!System.IO.File.Exists(path) && !System.IO.Directory.Exists(path))
                    return (Exists: false, Pkg: (KansoPackage?)null, Chosen: (string?)null, Reason: "", RulesJson: "", Error: (string?)null);
                try
                {
                    var loaded = KansoPackage.Load(path);
                    var chosen = loaded.Choose(configName, SelectionContext.Current(), out var reason);
                    var rulesJson = System.Text.Json.JsonSerializer.Serialize(loaded.Manifest.Selection, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                    return (Exists: true, Pkg: (KansoPackage?)loaded, Chosen: chosen, Reason: reason, RulesJson: rulesJson, Error: (string?)null);
                }
                catch (Exception ex)
                {
                    return (Exists: true, Pkg: (KansoPackage?)null, Chosen: (string?)null, Reason: "", RulesJson: "", Error: (string?)ex.Message);
                }
            }).ContinueWith(t => Dispatcher.BeginInvoke(() =>
            {
                if (gen != loadGen || _closed) return;
                if (t.IsFaulted)
                {
                    status.Text = "Can't read the package: " + (t.Exception?.GetBaseException().Message ?? "error");
                    return;
                }
                var r = t.Result;
                if (!r.Exists) { status.Text = "New package: add a configuration to create it."; return; }
                if (r.Error != null) { status.Text = "Can't read the package: " + r.Error; return; }
                pkg = r.Pkg!;
                foreach (var c in pkg.Manifest.Configs)
                    list.Items.Add(new ListBoxItem { Content = c.Name + (string.Equals(c.Name, pkg.Manifest.Default, StringComparison.OrdinalIgnoreCase) ? "   (default)" : "") + (c.Description != null ? "  - " + c.Description : ""), Tag = c.Name });
                rules.Text = r.RulesJson;
                status.Text = (pkg.IsLegacy ? "Single-layout package. " : "") + (r.Chosen != null ? $"For you, importing picks \"{r.Chosen}\" ({r.Reason})." : r.Reason);
            }), TaskScheduler.Default);
        }

        _pkgDebounce = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(400), System.Windows.Threading.DispatcherPriority.Background, (_, _) =>
        {
            _pkgDebounce!.Stop();
            LoadPkg();
        }, Dispatcher);
        _pkgDebounce.Stop();
        pathBox.TextChanged += (_, _) => { _pkgDebounce.Stop(); _pkgDebounce.Start(); };

        var browse = B("Browse…", () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Kanso package (*.kanso)|*.kanso", CheckFileExists = false, FileName = "configurations.kanso", Title = "Open or create a package" };
            if (dlg.ShowDialog(this) == true) { pathBox.Text = dlg.FileName; LoadPkg(); }
        });
        DockPanel.SetDock(browse, Dock.Right);
        pathRow.Children.Add(browse);
        pathRow.Children.Add(pathBox);
        p.Children.Add(new TextBlock { Text = "Package file" });
        p.Children.Add(pathRow);
        string? Selected() => (list.SelectedItem as ListBoxItem)?.Tag as string;

        var nameBox = new TextBox { Width = 160, Margin = new Thickness(0, 0, 6, 4), Text = "Default" };
        var addRow = new StackPanel { Orientation = Orientation.Horizontal };
        addRow.Children.Add(B("Add current layout as", () =>
        {
            var path = pathBox.Text.Trim();
            if (path.Length == 0 || nameBox.Text.Trim().Length == 0) return;
            try { _c.Store.ExportConfig(path, nameBox.Text.Trim(), append: true); LoadPkg(); }
            catch (Exception ex) { MessageBox.Show(this, "Could not save the package: " + ex.Message, "Kanso"); }
        }));
        addRow.Children.Add(nameBox);
        p.Children.Add(list);
        p.Children.Add(addRow);

        var buttons = new WrapPanel();
        void Edit(Action<KansoPackage> change)
        {
            if (pkg == null) return;
            try { change(pkg); pkg.Save(pathBox.Text.Trim()); LoadPkg(); }
            catch (Exception ex) { MessageBox.Show(this, "Could not save the package: " + ex.Message, "Kanso"); }
        }
        buttons.Children.Add(B("Remove", () => { if (Selected() is { } n) Edit(k => k.RemoveConfig(n)); }));
        buttons.Children.Add(B("Make default", () => { if (Selected() is { } n) Edit(k => k.Manifest.Default = n); }));
        void Import(string? name)
        {
            if (_c.LayoutLocked) return;
            var path = pathBox.Text.Trim();
            if (path.Length == 0) return;
            if (MessageBox.Show(this, "Replace your current layout and settings? A snapshot is taken first.", "Kanso", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            var r = _c.Store.ImportPackage(path, name, null);
            if (r.Ok) { _c.OnDisplayChanged(); _c.ApplySettings(); UpdateLayoutLockTargets(); }
            MessageBox.Show(this, r.Ok ? "Imported " + r.Message.Replace("imported ", "") : "Import failed: " + r.Message, "Kanso");
        }
        var importSelBtn = B("Import selected", () => { if (Selected() is { } n) Import(n); });
        RegisterLayoutLockTarget(importSelBtn);
        buttons.Children.Add(importSelBtn);
        var importMeBtn = B("Import for me (selection rules)", () => Import(pol.ConfigName));
        RegisterLayoutLockTarget(importMeBtn);
        buttons.Children.Add(importMeBtn);
        p.Children.Add(buttons);
        p.Children.Add(status);

        p.Children.Add(new TextBlock { Text = "Selection rules (JSON, checked top to bottom)", Margin = new Thickness(0, 6, 0, 2) });
        p.Children.Add(rules);
        p.Children.Add(Note("Example: [ { \"config\": \"Developers\", \"groups\": [\"CONTOSO\\\\Dev*\"] }, { \"config\": \"Sales\", \"computers\": [\"SALES-*\"] } ]. Users, computers and groups accept * and ? wildcards."));
        p.Children.Add(B("Save rules", () =>
        {
            if (pkg == null) return;
            try
            {
                var sel = System.Text.Json.JsonSerializer.Deserialize<List<SelectionRule>>(rules.Text, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true, AllowTrailingCommas = true, ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip }) ?? new();
                var unknown = sel.Where(r => !pkg.Configs.ContainsKey(r.Config)).Select(r => r.Config).ToList();
                if (unknown.Count > 0) { MessageBox.Show(this, "Unknown configuration(s): " + string.Join(", ", unknown), "Kanso"); return; }
                Edit(k => k.Manifest.Selection = sel);
            }
            catch (Exception ex) { MessageBox.Show(this, "The rules are not valid JSON: " + ex.Message, "Kanso"); }
        }));
        LoadPkg();
        return p;
    }

    UIElement About()
    {
        var p = Stack();
        string ver = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
        p.Children.Add(new TextBlock { Text = $"Kanso {ver}", FontSize = 22, FontWeight = FontWeights.SemiBold });
        p.Children.Add(Note("Open-source desktop organizer: panels, folder portals, tabs, roll-up, quick-hide, rules, icon tint and snapshots."));
        p.Children.Add(new TextBlock { Text = "License: GNU General Public License v3.0 (GPL-3.0-or-later)", Opacity = 0.8, Margin = new Thickness(0, 0, 0, 6) });
        p.Children.Add(H("Tips"));
        foreach (var tip in new[]
        {
            "Right-click and drag on the desktop to draw a new panel. Icons inside the rectangle move into it.",
            "Double-click a panel's title to roll it up; point at it to expand.",
            "Double-click empty desktop to hide everything; double-click again to bring it back.",
            "Drag a panel by its title onto another panel's title to combine them into tabs. Drag a tab away to split it off.",
            "Hold Alt while moving or resizing a panel to turn off snapping.",
            "Inside a folder portal, double-click a folder to browse into it; Ctrl+double-click opens it in Explorer.",
            "Kanso never moves your files to hide them. If it closes unexpectedly, Windows' own desktop icons come back automatically.",
        })
            p.Children.Add(new TextBlock { Text = "•  " + tip, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
        p.Children.Add(H("Data folder"));
        p.Children.Add(new TextBlock { Text = _c.Store.Dir, TextWrapping = TextWrapping.Wrap });
        return p;
    }
}
