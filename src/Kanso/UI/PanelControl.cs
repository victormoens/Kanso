using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Kanso.Model;
using Kanso.Shell;

namespace Kanso.UI;

/// <summary>A panel: titled, shaded area on the desktop holding icons (or mirroring a folder).</summary>
public sealed class PanelControl : Border
{
    public const double TitleH = 28;
    const double Edge = 6;
    /// <summary>
    /// Space between the panel edge and its icon grid: border plus padding (always 2px together, see
    /// UpdateBackground) plus the wrap panel's margin.
    /// </summary>
    const double Inset = 2 + 3;

    /// <summary>Height of one icon row in a panel: an IconView with a two-line label (see IconView's margins/padding).</summary>
    public static double RowHeight(int iconDip) => iconDip + 43;

    /// <summary>Panel size that shows exactly <paramref name="cols"/> × <paramref name="rows"/> icons without scrolling.</summary>
    public static Size SizeForGrid(int cols, int rows, int iconDip) =>
        new(cols * DesktopSurface.CellWidth(iconDip) + 2 * Inset, TitleH + rows * RowHeight(iconDip) + 2 * Inset);

    /// <summary>How many icon columns fit in a panel of the given width.</summary>
    public static int ColumnsFor(double width, int iconDip) =>
        Math.Max(1, (int)Math.Floor((width - 2 * Inset) / DesktopSurface.CellWidth(iconDip)));

    readonly DesktopController _c;
    readonly Grid _root = new();
    readonly Border _titleBar = new();
    readonly Grid _titleGrid = new();
    readonly TextBlock _titleText = new();
    readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
    readonly TextBlock _back = new() { Text = "‹", FontSize = 18, Margin = new Thickness(8, -3, 4, 0), Cursor = Cursors.Hand, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _lockGlyph = new() { Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Margin = new Thickness(9, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    readonly TextBlock _menuBtn =new() { Text = "⋯", FontSize = 15, Margin = new Thickness(4, -2, 8, 0), Cursor = Cursors.Hand, Opacity = 0, VerticalAlignment = VerticalAlignment.Center };
    readonly ScrollViewer _scroll = new();
    readonly WrapPanel _wrap = new() { Margin = new Thickness(3) };
    readonly TextBlock _empty = new() { Text = "Drag items here", Opacity = 0.45, Foreground = Brushes.White, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    readonly Dictionary<string, IconView> _views = new(StringComparer.OrdinalIgnoreCase);
    readonly DispatcherTimer _rollTimer = new() { Interval = TimeSpan.FromMilliseconds(280) };

    TextBox? _titleEditor;
    bool _hover, _expanded, _dropHighlight, _mergeHighlight;

    // Interaction state
    enum Mode { None, Move, Resize, TabDrag }
    Mode _mode;
    Point _start;
    Rect _startRect;
    int _resizeEdges; // 1=L 2=R 4=T 8=B
    int _pressedTab = -1;
    bool _moved;
    string? _before; // layout when the current move/resize started (one undo step per gesture)

    public PanelModel Model { get; private set; }
    public DesktopSurface Surface { get; }
    public IEnumerable<IconView> Views => _views.Values;
    public bool IsRolledUpVisual => Model.RolledUp && !_expanded;
    /// <summary>The user is dragging this panel by its title (it travels along when the page switches).</summary>
    public bool IsMovingByTitle => _mode == Mode.Move && _moved && !Model.Locked;

    public PanelControl(DesktopController c, DesktopSurface surface, PanelModel model)
    {
        _c = c;
        Surface = surface;
        Model = model;

        SnapsToDevicePixels = true;
        BorderThickness = new Thickness(1);
        ClipToBounds = true;

        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TitleH) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _titleText.Foreground = Brushes.White;
        _titleText.HorizontalAlignment = HorizontalAlignment.Center;
        _titleText.VerticalAlignment = VerticalAlignment.Center;
        _titleText.TextTrimming = TextTrimming.CharacterEllipsis;
        _titleText.Margin = new Thickness(6, 0, 6, 0);
        _back.Foreground = Brushes.White;
        _menuBtn.Foreground = Brushes.White;

        _titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(_lockGlyph);
        left.Children.Add(_back);
        Grid.SetColumn(left, 0);
        Grid.SetColumn(_titleText, 1);
        Grid.SetColumn(_tabs, 1);
        Grid.SetColumn(_menuBtn, 2);
        _titleGrid.Children.Add(left);
        _titleGrid.Children.Add(_titleText);
        _titleGrid.Children.Add(_tabs);
        _titleGrid.Children.Add(_menuBtn);
        _titleBar.Child = _titleGrid;
        _titleBar.Background = Brushes.Transparent;
        Grid.SetRow(_titleBar, 0);
        _root.Children.Add(_titleBar);

        _scroll.Content = _wrap;
        _scroll.Template = OverlayScrollTemplate.Value;
        _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        _scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        _scroll.Background = Brushes.Transparent;
        _scroll.Focusable = false;
        var contentGrid = new Grid();
        contentGrid.Children.Add(_scroll);
        contentGrid.Children.Add(_empty);
        Grid.SetRow(contentGrid, 1);
        _root.Children.Add(contentGrid);
        Child = _root;

        _titleBar.MouseLeftButtonDown += Title_Down;
        _titleBar.MouseRightButtonUp += (_, e) => { e.Handled = true; _c.ShowPanelMenu(this, false); };
        _back.MouseLeftButtonDown += (_, e) => { e.Handled = true; _c.PortalBack(this); };
        _menuBtn.MouseLeftButtonDown += (_, e) => { e.Handled = true; _c.ShowPanelMenu(this, false); };
        _scroll.PreviewMouseLeftButtonDown += Content_Down;
        _scroll.MouseRightButtonUp += (_, e) => { if (!e.Handled) { e.Handled = true; _c.ShowPanelMenu(this, true); } };

        _lockGlyph.IsHitTestVisible = true;
        _rollTimer.Tick += (_, _) => { _rollTimer.Stop(); SetExpanded(_hover); };
        SizeChanged += (_, _) => { if (_fx != null) UpdateEffectGeometry(); };
    }

    static readonly Dictionary<uint, SolidColorBrush> BrushCache = new();

    static SolidColorBrush FrozenBrush(Color c)
    {
        uint key = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        if (BrushCache.TryGetValue(key, out var b)) return b;
        b = new SolidColorBrush(c);
        b.Freeze();
        if (BrushCache.Count < 512) BrushCache[key] = b;
        return b;
    }

    // ---- Rendering ---------------------------------------------------------------------------

    public void Render(IReadOnlyList<ShellEntry> entries)
    {
        var s = _c.Settings;
        Canvas.SetLeft(this, Model.X);
        Canvas.SetTop(this, Model.Y);
        Width = Model.Width;
        if (!IsAnimatingHeight) Height = IsRolledUpVisual ? TitleH : Model.Height;
        CornerRadius = new CornerRadius(s.CornerRadius);

        UpdateBackground();
        _titleBar.CornerRadius = new CornerRadius(s.CornerRadius, s.CornerRadius, IsRolledUpVisual ? s.CornerRadius : 0, IsRolledUpVisual ? s.CornerRadius : 0);
        _titleText.FontSize = s.TitleFontSize;
        _titleText.HorizontalAlignment = s.TitleAlign switch { "Left" => HorizontalAlignment.Left, "Right" => HorizontalAlignment.Right, _ => HorizontalAlignment.Center };
        var titleBrush = FrozenBrush(ParseColor(s.TitleColor, Colors.White));
        _titleText.Foreground = titleBrush;

        bool layoutLocked = _c.LayoutLocked, posLocked = Model.Locked, contentsLocked = _c.IsContentsLocked(Model);
        if (layoutLocked || posLocked || contentsLocked)
        {
            var locks = new List<string>();
            if (layoutLocked)
                locks.Add(_c.LayoutLockEnforced ? "Layout locked (by administrator)" : "Layout locked");
            if (posLocked)
                locks.Add("Position and size locked");
            if (contentsLocked)
                locks.Add(_c.AllContentsLocked && _c.ContentsLockEnforced ? "Contents locked (by administrator)" : "Contents locked");
            _lockGlyph.BeginAnimation(OpacityProperty, null);
            _lockGlyph.Foreground = titleBrush;
            _lockGlyph.Opacity = 0.75;
            _lockGlyph.Visibility = Visibility.Visible;
            _lockGlyph.ToolTip = string.Join("\n", locks);
        }
        else
        {
            _lockGlyph.BeginAnimation(OpacityProperty, null);
            _lockGlyph.Visibility = Visibility.Collapsed;
            _lockGlyph.ToolTip = null;
        }

        var tab = Model.Active;
        // Title / tabs
        if (Model.Tabs.Count > 1)
        {
            _titleText.Visibility = Visibility.Collapsed;
            _tabs.Visibility = Visibility.Visible;
            _tabs.Children.Clear();
            for (int i = 0; i < Model.Tabs.Count; i++)
            {
                bool active = i == Model.ActiveTab;
                var tb = new TextBlock
                {
                    Text = TabTitle(Model.Tabs[i]),
                    Foreground = titleBrush,
                    FontSize = s.TitleFontSize - 1,
                    FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                    Opacity = active ? 1 : 0.7,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 140,
                };
                var border = new Border
                {
                    Child = tb,
                    Padding = new Thickness(9, 3, 9, 3),
                    Margin = new Thickness(1, 3, 1, 0),
                    CornerRadius = new CornerRadius(4, 4, 0, 0),
                    Background = FrozenBrush(Color.FromArgb(active ? (byte)0x40 : (byte)0x10, 255, 255, 255)),
                    Tag = i,
                };
                _tabs.Children.Add(border);
            }
        }
        else
        {
            _tabs.Visibility = Visibility.Collapsed;
            _titleText.Visibility = Visibility.Visible;
            _titleText.Text = TabTitle(tab);
        }
        _back.Visibility = tab.Kind == TabKind.Portal && tab.PortalCurrent != null &&
                           !string.Equals(tab.PortalCurrent, tab.PortalPath, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
        _menuBtn.Opacity = _hover ? 0.8 : 0;

        // Items
        int iconDip = Model.IconSize ?? s.IconSize;
        double cellW = DesktopSurface.CellWidth(iconDip);
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<IconView>();
        foreach (var e in entries)
        {
            keep.Add(e.ParsingName);
            if (!_views.TryGetValue(e.ParsingName, out var v) || v.IconDip != iconDip || v.Tab != tab)
            {
                // Every icon takes a full row height (minus its 1px margins), even with a one-line label.
                // Otherwise a row of short names is lower than SizeForGrid assumes and the next row peeks in.
                v = new IconView(_c, Surface, e, tab, iconDip, cellW) { MinHeight = RowHeight(iconDip) - 2 };
                _views[e.ParsingName] = v;
            }
            else if (!ReferenceEquals(v.Entry, e)) v.Update(e);
            v.SetSelected(_c.IsSelected(e.ParsingName));
            ordered.Add(v);
        }
        foreach (var k in _views.Keys.Where(k => !keep.Contains(k)).ToList()) _views.Remove(k);

        bool same = _wrap.Children.Count == ordered.Count;
        for (int i = 0; same && i < ordered.Count; i++) same = ReferenceEquals(_wrap.Children[i], ordered[i]);
        if (!same)
        {
            _wrap.Children.Clear();
            foreach (var v in ordered) _wrap.Children.Add(v);
        }
        _empty.Visibility = ordered.Count == 0 && !IsRolledUpVisual
            ? Visibility.Visible : Visibility.Collapsed;
        _empty.Text = tab.Kind == TabKind.Portal ? (_c.IsPortalAvailable(tab) ? "Empty folder" : "Folder not available") : "Drag items here";
        ApplyAutoFade();
    }

    string TabTitle(PanelTab t)
    {
        if (t.Kind != TabKind.Portal || t.PortalCurrent == null || t.PortalPath == null ||
            string.Equals(t.PortalCurrent, t.PortalPath, StringComparison.OrdinalIgnoreCase)) return t.Title;
        string rel = Path.GetRelativePath(t.PortalPath, t.PortalCurrent);
        return t.Title + "  ›  " + rel.Replace("\\", "  ›  ");
    }

    public static Color ParseColor(string? s, Color fallback)
    {
        try { return string.IsNullOrEmpty(s) ? fallback : (Color)ColorConverter.ConvertFromString(s); }
        catch { return fallback; }
    }

    public void RefreshBackground() => UpdateBackground();

    void UpdateBackground()
    {
        var s = _c.Settings;
        var col = ParseColor(Model.Color ?? s.PanelColor, Colors.Black);
        double op = Model.Opacity ?? s.PanelOpacity;
        if (_hover) op = Math.Min(1, op + 0.08);
        var tint = Color.FromArgb((byte)(op * 255), col.R, col.G, col.B);
        var effect = Model.Effect ?? s.PanelEffect;
        if (effect == BackgroundEffect.None || Surface.Backdrop == null)
        {
            _fx = null;
            Background = FrozenBrush(tint);
        }
        else
        {
            EnsureEffectBrush(effect, Surface.Backdrop, s.AcrylicNoise);
            _fxTint!.Color = tint;
            if (!ReferenceEquals(Background, _fx)) Background = _fx;
        }
        _titleBar.Background = FrozenBrush(Color.FromArgb((byte)(s.TitleBarOpacity * 255), 0, 0, 0));
        Color border = _mergeHighlight ? Color.FromArgb(0xE0, 0x66, 0xAA, 0xF0)
                     : _dropHighlight ? Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)
                     : _hover ? Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)
                     : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF);
        BorderBrush = FrozenBrush(border);
        // The highlight border is thicker; padding makes up the difference so the content area keeps its
        // size. Otherwise the icons can re-wrap when the highlight toggles, which during a drag moves a
        // folder out from under the cursor, toggles the highlight again, and so on (flicker).
        bool thick = _mergeHighlight || _dropHighlight;
        BorderThickness = new Thickness(thick ? 2 : 1);
        Padding = new Thickness(thick ? 0 : 1);
        if (_fx != null) UpdateEffectGeometry();
    }

    // ---- Blur / acrylic background ------------------------------------------------------------
    //
    // Background = DrawingBrush of layers sized to the panel: blurred wallpaper crop (ImageBrush whose
    // Viewbox follows the panel's rectangle on the surface), [acrylic light layer], tint, [grain].
    // Moving/resizing only updates the Viewbox and the layer rectangle: no bitmap work.

    DrawingBrush? _fx;
    ImageBrush? _fxImage;
    SolidColorBrush? _fxTint;
    RectangleGeometry? _fxRect;
    (BackgroundEffect, WallpaperBackdrop, bool, double) _fxKey;
    Rect _fxLast;

    void EnsureEffectBrush(BackgroundEffect effect, WallpaperBackdrop backdrop, bool noise)
    {
        var key = (effect, backdrop, noise, Surface.Scale);
        if (_fx != null && _fxKey == key) return;
        _fxKey = key;
        _fxRect = new RectangleGeometry(new Rect(0, 0, 1, 1));
        _fxImage = new ImageBrush(backdrop.Image) { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(_fxImage, BitmapScalingMode.HighQuality);
        _fxTint = new SolidColorBrush();
        var group = new DrawingGroup();
        RenderOptions.SetBitmapScalingMode(group, BitmapScalingMode.HighQuality);
        group.Children.Add(new GeometryDrawing(_fxImage, null, _fxRect));
        if (effect == BackgroundEffect.Acrylic)
        {
            // A faint luminosity lift before the tint, like Fluent acrylic.
            group.Children.Add(new GeometryDrawing(FrozenBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)), null, _fxRect));
        }
        group.Children.Add(new GeometryDrawing(_fxTint, null, _fxRect));
        if (effect == BackgroundEffect.Acrylic && noise)
            group.Children.Add(new GeometryDrawing(WallpaperBackdrop.NoiseBrush(Surface.Scale), null, _fxRect));
        _fx = new DrawingBrush(group) { Stretch = Stretch.Fill };
        _fxLast = Rect.Empty;
        UpdateEffectGeometry();
    }

    /// <summary>Points the blurred-wallpaper crop at where the panel currently is.</summary>
    void UpdateEffectGeometry()
    {
        var bd = Surface.Backdrop;
        if (_fx == null || _fxImage == null || _fxRect == null || bd == null) return;
        double x = Canvas.GetLeft(this), y = Canvas.GetTop(this);
        if (double.IsNaN(x)) x = Model.X;
        if (double.IsNaN(y)) y = Model.Y;
        double w = ActualWidth > 0 ? ActualWidth : Width, h = ActualHeight > 0 ? ActualHeight : Height;
        if (double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0) return;
        // Border paints its background inside the border line.
        var bt = BorderThickness;
        var r = new Rect(x + bt.Left, y + bt.Top, Math.Max(1, w - bt.Left - bt.Right), Math.Max(1, h - bt.Top - bt.Bottom));
        if (r == _fxLast) return;
        _fxLast = r;
        _fxRect.Rect = new Rect(0, 0, r.Width, r.Height);
        _fxImage.Viewbox = bd.ViewboxFor(r, Surface.PlacedArea, Surface.Scale);
    }

    public void SetDropHighlight(bool on) { if (_dropHighlight != on) { _dropHighlight = on; UpdateBackground(); } }
    public void SetMergeHighlight(bool on) { if (_mergeHighlight != on) { _mergeHighlight = on; UpdateBackground(); } }

    void ApplyAutoFade()
    {
        var s = _c.Settings;
        double o = s.AutoFadeEnabled && !_hover ? s.AutoFadeOpacity : 1;
        _wrap.Opacity = o;
    }

    // ---- Hover / roll-up ---------------------------------------------------------------------

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        _hover = true;
        UpdateBackground();
        _menuBtn.Opacity = 0.8;
        _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        ApplyAutoFade();
        if (Model.RolledUp && _c.Settings.RollupMode == RollupMode.Hover) { _rollTimer.Stop(); _rollTimer.Start(); }
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover = false;
        UpdateBackground();
        _menuBtn.Opacity = 0;
        _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        ApplyAutoFade();
        if (Model.RolledUp && _expanded && _mode == Mode.None) { _rollTimer.Stop(); _rollTimer.Start(); }
        if (_mode == Mode.None) Cursor = null;
        base.OnMouseLeave(e);
    }

    public void SetExpanded(bool expanded)
    {
        if (!Model.RolledUp) expanded = false;
        if (_expanded == expanded) return;
        _expanded = expanded;
        if (expanded) Surface.BringToFront(this);
        AnimateHeight(IsRolledUpVisual ? TitleH : Model.Height);
        _empty.Visibility = _wrap.Children.Count == 0 && !IsRolledUpVisual ? Visibility.Visible : Visibility.Collapsed;
        _titleBar.CornerRadius = new CornerRadius(_c.Settings.CornerRadius, _c.Settings.CornerRadius, IsRolledUpVisual ? _c.Settings.CornerRadius : 0, IsRolledUpVisual ? _c.Settings.CornerRadius : 0);
    }

    bool IsAnimatingHeight;
    int _heightAnimVersion;
    public void AnimateHeight(double to)
    {
        int version = ++_heightAnimVersion;
        if (!SystemParameters.ClientAreaAnimation)
        {
            BeginAnimation(HeightProperty, null);
            IsAnimatingHeight = false;
            Height = to;
            if (_fx != null) UpdateEffectGeometry();
            return;
        }
        var anim = new DoubleAnimation(ActualHeight > 0 ? ActualHeight : Height, to, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        IsAnimatingHeight = true;
        anim.Completed += (_, _) =>
        {
            if (version != _heightAnimVersion) return;
            IsAnimatingHeight = false;
            Height = to;
            if (_fx != null) UpdateEffectGeometry();
        };
        Height = to;
        BeginAnimation(HeightProperty, anim);
    }

    // ---- Title: move, tabs, roll-up ----------------------------------------------------------

    void Title_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Surface.Focus();
        _c.NoteContext(Surface, Model.Active);
        Surface.BringToFront(this);
        if (e.ClickCount == 2)
        {
            _c.ToggleRollup(this);
            return;
        }
        _pressedTab = -1;
        if (Model.Tabs.Count > 1)
            foreach (Border b in _tabs.Children)
                if (b.IsMouseOver) _pressedTab = (int)b.Tag;

        _mode = Mode.Move;
        _moved = false;
        _before = null;
        _start = e.GetPosition(Surface.Root);
        _startRect = new Rect(Model.X, Model.Y, Model.Width, Model.Height);
        _titleBar.CaptureMouse();
        _titleBar.MouseMove += Title_Move;
        _titleBar.MouseLeftButtonUp += Title_Up;
        _titleBar.LostMouseCapture += Title_Lost;
    }

    void Title_Move(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Surface.Root);
        double dx = p.X - _start.X, dy = p.Y - _start.Y;
        if (!_moved && Math.Abs(dx) < 4 && Math.Abs(dy) < 4) return;
        _moved = true;

        if (_pressedTab >= 0 && Model.Tabs.Count > 1 && !_c.IsPanelFixed(Model))
        {
            _mode = Mode.TabDrag;
            Cursor = Cursors.Hand;
            Surface.ShowTabGhost(Model.Tabs[_pressedTab].Title, p);
            Surface.UpdateMergeTarget(this, p);
            return;
        }
        if (_c.IsPanelFixed(Model)) return;
        _before ??= _c.CaptureLayout();
        Cursor = Cursors.SizeAll;
        var r = new Rect(_startRect.X + dx, _startRect.Y + dy, _startRect.Width, _startRect.Height);
        if (_c.Settings.SnapEnabled && !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) r = Surface.Snap(r, this, true, 0);
        Model.X = r.X; Model.Y = r.Y;
        Canvas.SetLeft(this, r.X);
        Canvas.SetTop(this, r.Y);
        if (_fx != null) UpdateEffectGeometry();
        Surface.UpdateMergeTarget(this, p);
    }

    void Title_Up(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(Surface.Root);
        var mode = _mode;
        EndTitleDrag();
        // A fixed panel doesn't move, so a wobbly click on one of its tabs still counts as a click.
        if (!_moved || (_pressedTab >= 0 && mode != Mode.TabDrag && _c.IsPanelFixed(Model)))
        {
            if (_pressedTab >= 0 && _pressedTab != Model.ActiveTab) _c.SetActiveTab(this, _pressedTab);
            else if (Model.RolledUp && _c.Settings.RollupMode == RollupMode.Click) SetExpanded(!_expanded);
            return;
        }
        var target = Surface.TakeMergeTarget();
        if (mode == Mode.TabDrag)
        {
            if (target != null) _c.MoveTabToPanel(this, _pressedTab, target);
            else if (!IsPointInTitle(p)) _c.DetachTab(this, _pressedTab, p);
        }
        else if (target != null) _c.MergePanels(this, target, _before);
        else _c.PanelMoved(this, _before);
    }

    bool IsPointInTitle(Point surfacePt) =>
        new Rect(Model.X, Model.Y, Model.Width, TitleH).Contains(surfacePt);

    void Title_Lost(object sender, MouseEventArgs e)
    {
        if (_mode == Mode.None) return;
        var prevMode = _mode;
        bool moved = _moved;
        EndTitleDrag();
        Surface.TakeMergeTarget();
        if (prevMode == Mode.Move && moved) _c.PanelMoved(this, _before);
    }

    void EndTitleDrag()
    {
        _mode = Mode.None;
        Cursor = null;
        _titleBar.MouseMove -= Title_Move;
        _titleBar.MouseLeftButtonUp -= Title_Up;
        _titleBar.LostMouseCapture -= Title_Lost;
        if (_titleBar.IsMouseCaptured) _titleBar.ReleaseMouseCapture();
        Surface.HideTabGhost();
    }

    public bool TitleContains(Point surfacePt) =>
        new Rect(Canvas.GetLeft(this), Canvas.GetTop(this), ActualWidth, TitleH).Contains(surfacePt);

    // ---- Resize ------------------------------------------------------------------------------

    int EdgesAt(Point p)
    {
        if (_c.IsPanelFixed(Model) || IsRolledUpVisual) return 0;
        int edges = 0;
        if (p.X < Edge) edges |= 1;
        if (p.X > ActualWidth - Edge) edges |= 2;
        if (p.Y < 3) edges |= 4;
        if (p.Y > ActualHeight - Edge) edges |= 8;
        return edges;
    }

    static Cursor? CursorFor(int edges) => edges switch
    {
        1 or 2 => Cursors.SizeWE,
        4 or 8 => Cursors.SizeNS,
        5 or 10 => Cursors.SizeNWSE,
        6 or 9 => Cursors.SizeNESW,
        _ => null,
    };

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        if (_mode == Mode.Resize)
        {
            var p = e.GetPosition(Surface.Root);
            double dx = p.X - _start.X, dy = p.Y - _start.Y;
            double x = _startRect.X, y = _startRect.Y, w = _startRect.Width, h = _startRect.Height;
            const double minW = 120, minH = 70;
            if ((_resizeEdges & 1) != 0) { x = Math.Min(_startRect.Right - minW, _startRect.X + dx); w = _startRect.Right - x; }
            if ((_resizeEdges & 2) != 0) w = Math.Max(minW, _startRect.Width + dx);
            if ((_resizeEdges & 4) != 0) { y = Math.Min(_startRect.Bottom - minH, _startRect.Y + dy); h = _startRect.Bottom - y; }
            if ((_resizeEdges & 8) != 0) h = Math.Max(minH, _startRect.Height + dy);
            var r = new Rect(x, y, w, h);
            if (_c.Settings.SnapEnabled && !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) r = Surface.Snap(r, this, false, _resizeEdges);
            Model.X = r.X; Model.Y = r.Y; Model.Width = r.Width; Model.Height = r.Height;
            Canvas.SetLeft(this, r.X); Canvas.SetTop(this, r.Y);
            Width = r.Width; Height = r.Height;
            if (_fx != null) UpdateEffectGeometry();
            e.Handled = true;
            return;
        }
        if (_mode == Mode.None) Cursor = CursorFor(EdgesAt(e.GetPosition(this)));
        base.OnPreviewMouseMove(e);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        int edges = EdgesAt(e.GetPosition(this));
        if (edges != 0 && _mode == Mode.None)
        {
            e.Handled = true;
            _mode = Mode.Resize;
            _resizeEdges = edges;
            _before = _c.CaptureLayout();
            _start = e.GetPosition(Surface.Root);
            _startRect = new Rect(Model.X, Model.Y, Model.Width, Model.Height);
            CaptureMouse();
            return;
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_mode == Mode.Resize)
        {
            e.Handled = true;
            _mode = Mode.None;
            var before = _before;
            _before = null;
            ReleaseMouseCapture();
            _c.PanelMoved(this, before, "Resize panel");
            return;
        }
        base.OnPreviewMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_mode == Mode.Resize)
        {
            _mode = Mode.None;
            Cursor = null;
            var before = _before;
            _before = null;
            _c.PanelMoved(this, before, "Resize panel");
        }
        base.OnLostMouseCapture(e);
    }

    // Clicks on the panel's own chrome must not fall through to the desktop.
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { e.Handled = true; base.OnMouseLeftButtonDown(e); }
    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e) { e.Handled = true; base.OnMouseRightButtonDown(e); }
    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (!e.Handled) { e.Handled = true; _c.ShowPanelMenu(this, true); }
        base.OnMouseRightButtonUp(e);
    }

    // ---- Content area ------------------------------------------------------------------------

    void Content_Down(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindIcon(d) != null) return; // icon handles it
        if (IsOverScrollBar(e.OriginalSource as DependencyObject)) return;
        e.Handled = true;
        _c.NoteContext(Surface, Model.Active);
        Surface.Focus();
        Surface.BeginMarquee(e);
    }

    static IconView? FindIcon(DependencyObject? d)
    {
        while (d != null && d is not PanelControl)
        {
            if (d is IconView iv) return iv;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    /// <summary>
    /// A slim scrollbar floating over the icons (so showing it on hover doesn't reflow them): no arrows,
    /// a rounded white-alpha thumb like the panel's border and tabs, which widens while pointed at.
    /// </summary>
    static readonly Lazy<ControlTemplate> OverlayScrollTemplate = new(() => (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="ScrollViewer"
                         xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <ControlTemplate.Resources>
            <ControlTemplate x:Key="Blank" TargetType="RepeatButton"><Border Background="Transparent"/></ControlTemplate>
          </ControlTemplate.Resources>
          <Grid>
            <ScrollContentPresenter x:Name="PART_ScrollContentPresenter" CanContentScroll="{TemplateBinding CanContentScroll}"/>
            <ScrollBar x:Name="PART_VerticalScrollBar" Orientation="Vertical" HorizontalAlignment="Right" Width="10" Margin="0,4,2,4"
                       Cursor="Arrow" Minimum="0"
                       Maximum="{TemplateBinding ScrollableHeight}" ViewportSize="{TemplateBinding ViewportHeight}"
                       Value="{Binding VerticalOffset, RelativeSource={RelativeSource TemplatedParent}, Mode=OneWay}"
                       Visibility="{TemplateBinding ComputedVerticalScrollBarVisibility}">
              <ScrollBar.Template>
                <ControlTemplate TargetType="ScrollBar">
                  <Track x:Name="PART_Track" IsDirectionReversed="True">
                    <Track.DecreaseRepeatButton><RepeatButton Command="ScrollBar.PageUpCommand" Template="{StaticResource Blank}"/></Track.DecreaseRepeatButton>
                    <Track.IncreaseRepeatButton><RepeatButton Command="ScrollBar.PageDownCommand" Template="{StaticResource Blank}"/></Track.IncreaseRepeatButton>
                    <Track.Thumb>
                      <Thumb>
                        <Thumb.Template>
                          <ControlTemplate TargetType="Thumb">
                            <Grid Background="Transparent">
                              <Border x:Name="Bar" Width="4" MinHeight="20" HorizontalAlignment="Right" CornerRadius="2" Background="#55FFFFFF"/>
                            </Grid>
                            <ControlTemplate.Triggers>
                              <DataTrigger Binding="{Binding IsMouseOver, RelativeSource={RelativeSource AncestorType=ScrollBar}}" Value="True">
                                <Setter TargetName="Bar" Property="Width" Value="6"/>
                                <Setter TargetName="Bar" Property="CornerRadius" Value="3"/>
                                <Setter TargetName="Bar" Property="Background" Value="#85FFFFFF"/>
                              </DataTrigger>
                              <Trigger Property="IsDragging" Value="True">
                                <Setter TargetName="Bar" Property="Width" Value="6"/>
                                <Setter TargetName="Bar" Property="CornerRadius" Value="3"/>
                                <Setter TargetName="Bar" Property="Background" Value="#B0FFFFFF"/>
                              </Trigger>
                            </ControlTemplate.Triggers>
                          </ControlTemplate>
                        </Thumb.Template>
                      </Thumb>
                    </Track.Thumb>
                  </Track>
                </ControlTemplate>
              </ScrollBar.Template>
            </ScrollBar>
          </Grid>
        </ControlTemplate>
        """));

    static bool IsOverScrollBar(DependencyObject? d)
    {
        while (d != null && d is not PanelControl)
        {
            if (d is System.Windows.Controls.Primitives.ScrollBar) return true;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    /// <summary>Index at which a drop at the given surface point should insert into the item list.</summary>
    public int InsertIndexAt(Point surfacePt)
    {
        var p = Surface.Root.TranslatePoint(surfacePt, _wrap);
        int i = 0;
        foreach (UIElement child in _wrap.Children)
        {
            if (child is FrameworkElement fe)
            {
                var tl = fe.TranslatePoint(new Point(0, 0), _wrap);
                var r = new Rect(tl, new Size(fe.ActualWidth, fe.ActualHeight));
                if (p.Y < r.Top || (p.Y < r.Bottom && p.X < r.Left + r.Width / 2)) return i;
            }
            i++;
        }
        return i;
    }

    // ---- Title rename ------------------------------------------------------------------------

    public void BeginTitleRename()
    {
        if (_titleEditor != null || _c.LayoutLocked) return;
        var tab = Model.Active;
        _titleEditor = new TextBox
        {
            Text = tab.Title,
            FontSize = _c.Settings.TitleFontSize,
            Margin = new Thickness(30, 3, 30, 3),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_titleEditor, 1);
        _titleGrid.Children.Add(_titleEditor);
        _titleEditor.Loaded += (_, _) => { _titleEditor?.Focus(); _titleEditor?.SelectAll(); };
        _titleEditor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; EndTitleRename(true); }
            else if (e.Key == Key.Escape) { e.Handled = true; EndTitleRename(false); }
        };
        _titleEditor.LostKeyboardFocus += (_, _) => EndTitleRename(true);
    }

    void EndTitleRename(bool commit)
    {
        if (_titleEditor == null) return;
        var ed = _titleEditor;
        _titleEditor = null;
        _titleGrid.Children.Remove(ed);
        if (commit && ed.Text.Trim().Length > 0) _c.RenameTab(this, ed.Text.Trim());
        Surface.Focus();
    }
}
