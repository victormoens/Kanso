using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Kanso.Model;
using Kanso.Native;
using Kanso.Shell;

namespace Kanso.UI;

/// <summary>
/// A transparent, per-monitor window that sits on the desktop layer (above the wallpaper, below all
/// application windows). It draws the loose desktop icons and all panels of that monitor.
/// </summary>
public sealed class DesktopSurface : Window
{
    public const double Origin = 6;

    readonly DesktopController _c;
    readonly Canvas _free = new();
    readonly Canvas _panels = new();
    readonly Canvas _overlay = new() { IsHitTestVisible = false };
    readonly Rectangle _marquee = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(0xD0, 0x66, 0xAA, 0xF0)),
        Fill = new SolidColorBrush(Color.FromArgb(0x40, 0x3D, 0x8B, 0xE0)),
        StrokeThickness = 1,
        Visibility = Visibility.Collapsed,
    };
    readonly Rectangle _drawRect = new()
    {
        Stroke = new SolidColorBrush(Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF)),
        Fill = new SolidColorBrush(Color.FromArgb(0x50, 0, 0, 0)),
        StrokeThickness = 1.5,
        StrokeDashArray = new DoubleCollection { 4, 3 },
        RadiusX = 6, RadiusY = 6,
        Visibility = Visibility.Collapsed,
    };
    readonly Border _tabGhost = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x20, 0x20, 0x20)),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(10, 4, 10, 4),
        Visibility = Visibility.Collapsed,
        Child = new TextBlock { Foreground = Brushes.White },
    };
    // Desktop pages: the free icons and panels sit in one layer that slides when the page changes;
    // a bitmap of the old page slides out beside it.
    readonly Canvas _page = new();
    readonly TranslateTransform _pageShift = new();
    readonly Image _ghost = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    readonly TranslateTransform _ghostShift = new();
    readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal };
    readonly Border _dotsHost = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(0x38, 0, 0, 0)),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(4, 1, 4, 1),
        Visibility = Visibility.Collapsed,
        Opacity = 0,
    };
    readonly System.Windows.Threading.DispatcherTimer _dotsTimer = new() { Interval = TimeSpan.FromMilliseconds(2500) };
    int _dotsCount = -1, _dotsCurrent = -1, _slideVersion;
    PanelControl? _slideCarried;
    readonly Dictionary<string, IconView> _freeViews = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, PanelControl> _panelViews = new();
    HwndSource? _source;
    PanelControl? _mergeTarget;

    // Mouse gesture state on empty desktop
    enum Gesture { None, Marquee, RightDraw }
    Gesture _gesture;
    Point _gStart;
    HashSet<string> _marqueeBase = new(StringComparer.OrdinalIgnoreCase);

    public MonitorInfo Screen { get; private set; }
    public string MonitorId => Screen.DeviceName;
    public IntPtr Hwnd { get; private set; }
    public Canvas Root { get; } = new();
    public double Scale { get; private set; } = 1;
    public IEnumerable<PanelControl> PanelViews => _panelViews.Values;
    public IEnumerable<IconView> AllIconViews => _freeViews.Values.Concat(_panelViews.Values.SelectMany(f => f.Views));
    /// <summary>Blurred wallpaper of this monitor that panels paint behind their tint (null = none / not built yet).</summary>
    public WallpaperBackdrop? Backdrop { get; private set; }
    /// <summary>Where the window was last placed (the work area), in physical pixels.</summary>
    public System.Drawing.Rectangle PlacedArea { get; private set; }

    public DesktopSurface(DesktopController c, MonitorInfo screen)
    {
        _c = c;
        Screen = screen;
        Title = "Kanso Desktop " + screen.DeviceName;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        AllowDrop = true;
        UseLayoutRounding = true;
        Left = -32000; Top = -32000; Width = 100; Height = 100; // placed natively in SourceInitialized

        // Nearly-transparent background so the empty desktop receives clicks.
        Root.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        Root.Focusable = true;
        Root.FocusVisualStyle = null;
        _page.Children.Add(_free);
        _page.Children.Add(_panels);
        _page.RenderTransform = _pageShift;
        _ghost.RenderTransform = _ghostShift;
        _dotsHost.Child = _dots;
        Root.Children.Add(_page);
        Root.Children.Add(_ghost);
        Root.Children.Add(_dotsHost);
        Root.Children.Add(_overlay);
        _overlay.Children.Add(_marquee);
        _overlay.Children.Add(_drawRect);
        _overlay.Children.Add(_tabGhost);
        Content = Root;

        Root.MouseLeftButtonDown += Root_LeftDown;
        Root.MouseRightButtonDown += Root_RightDown;
        Root.MouseMove += Root_Move;
        Root.MouseLeftButtonUp += Root_LeftUp;
        Root.MouseRightButtonUp += Root_RightUp;
        Root.LostMouseCapture += (_, _) => EndGesture(cancel: true);
        Root.SizeChanged += (_, _) => _c.RenderSurface(this);
        PreviewMouseMove += (_, _) => _c.NotePointer(this);

        _dotsTimer.Tick += (_, _) =>
        {
            _dotsTimer.Stop();
            if (SystemParameters.ClientAreaAnimation)
                _dotsHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(600)));
            else
            {
                _dotsHost.BeginAnimation(OpacityProperty, null);
                _dotsHost.Opacity = 0;
            }
        };
        _dotsHost.MouseEnter += (_, _) => ShowDots();
        _dotsHost.MouseLeave += (_, _) => { _dotsTimer.Stop(); _dotsTimer.Start(); };
        _dotsHost.MouseLeftButtonDown += (_, e) => e.Handled = true;

        DragEnter += (_, e) => _c.OnDragOver(this, e);
        DragOver += (_, e) => _c.OnDragOver(this, e);
        DragLeave += (_, e) => _c.OnDragLeave(this, e);
        Drop += (_, e) => _c.OnDrop(this, e);
        PreviewKeyDown += (_, e) => _c.OnKey(this, e);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(Hwnd);
        _source.AddHook(WndProc);
        Win32.MakeToolWindow(Hwnd);
        Win32.ExcludeFromPeek(Hwnd);
        AttachToDesktop();
        Place();
    }

    /// <summary>Owned by Progman: survives Win+D / "Show desktop" and stays out of Alt+Tab.</summary>
    public void AttachToDesktop()
    {
        if (Hwnd == IntPtr.Zero) return;
        IntPtr progman = DesktopHost.Progman;
        if (progman != IntPtr.Zero) Win32.SetWindowLongPtr(Hwnd, Win32.GWLP_HWNDPARENT, progman);
        SendToBottom();
    }

    protected override void OnClosed(EventArgs e)
    {
        _dotsTimer.Stop();
        StopSlide();
        _source?.RemoveHook(WndProc);
        base.OnClosed(e);
    }

    public void SetScreen(MonitorInfo s) { Screen = s; Place(); }

    public void Place()
    {
        if (Hwnd == IntPtr.Zero) return;
        var wa = Screen.WorkingArea;
        Win32.SetWindowPos(Hwnd, Win32.HWND_BOTTOM, wa.X, wa.Y, wa.Width, wa.Height, Win32.SWP_NOACTIVATE);
        PlacedArea = wa;
        Scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
    }

    public void SendToBottom()
    {
        if (Hwnd != IntPtr.Zero)
            Win32.SetWindowPos(Hwnd, Win32.HWND_BOTTOM, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Scale = newDpi.DpiScaleX;
        Dispatcher.BeginInvoke(() => { Place(); _c.RenderSurface(this, rebuild: true); _c.UpdateBackdrops(); });
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == Win32.WM_WINDOWPOSCHANGING)
        {
            unsafe
            {
                var pos = (WINDOWPOS*)l;
                if ((pos->flags & Win32.SWP_NOZORDER) == 0) pos->hwndInsertAfter = Win32.HWND_BOTTOM;
            }
        }
        else if (ShellActions.HandleMenuMessage(msg, w, l, out var result))
        {
            handled = true;
            return result;
        }
        return IntPtr.Zero;
    }

    public new bool Focus()
    {
        if (!IsActive) { Activate(); SendToBottom(); }
        return Root.Focus();
    }

    // ---- Grid --------------------------------------------------------------------------------

    public static double CellWidth(int icon) => Math.Max(76, icon + 32);
    public static double CellHeight(int icon) => icon + 52;
    public double CellW => CellWidth(_c.Settings.IconSize);
    public double CellH => CellHeight(_c.Settings.IconSize);
    public int Cols => Math.Max(1, (int)((Root.ActualWidth - Origin * 2) / CellW));
    public int Rows => Math.Max(1, (int)((Root.ActualHeight - Origin * 2) / CellH));

    public (int col, int row) CellAt(Point p) =>
        (Math.Clamp((int)Math.Floor((p.X - Origin) / CellW), 0, Cols - 1),
         Math.Clamp((int)Math.Floor((p.Y - Origin) / CellH), 0, Rows - 1));

    public Point CellOrigin(int col, int row) => new(Origin + col * CellW, Origin + row * CellH);

    // ---- Rendering ---------------------------------------------------------------------------

    public void Render(bool rebuild = false)
    {
        if (rebuild)
        {
            _freeViews.Clear(); _free.Children.Clear();
            _panelViews.Clear(); _panels.Children.Clear();
            _nextZ = 1;
        }
        int icon = _c.Settings.IconSize;
        double cw = CellW;

        // Free icons
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, pos) in _c.FreeItems(this))
        {
            keep.Add(entry.ParsingName);
            if (!_freeViews.TryGetValue(entry.ParsingName, out var v) || v.IconDip != icon)
            {
                if (v != null) _free.Children.Remove(v);
                v = new IconView(_c, this, entry, null, icon, cw);
                _freeViews[entry.ParsingName] = v;
                _free.Children.Add(v);
            }
            else if (!ReferenceEquals(v.Entry, entry)) v.Update(entry);
            var o = CellOrigin(pos.Col, pos.Row);
            Canvas.SetLeft(v, o.X);
            Canvas.SetTop(v, o.Y);
            v.SetSelected(_c.IsSelected(entry.ParsingName));
            if (_c.Settings.AutoFadeEnabled) v.SetAutoFade(_c.Settings.AutoFadeOpacity); else v.Opacity = 1;
        }
        foreach (var k in _freeViews.Keys.Where(k => !keep.Contains(k)).ToList())
        {
            _free.Children.Remove(_freeViews[k]);
            _freeViews.Remove(k);
        }

        // Panels
        var fkeep = new HashSet<string>();
        foreach (var fm in _c.PanelsOn(this))
        {
            fkeep.Add(fm.Id);
            if (!_panelViews.TryGetValue(fm.Id, out var fc) || !ReferenceEquals(fc.Model, fm))
            {
                if (fc != null) _panels.Children.Remove(fc);
                fc = new PanelControl(_c, this, fm);
                _panelViews[fm.Id] = fc;
                _panels.Children.Add(fc);
            }
            ClampPanel(fm);
            fc.Render(_c.TabEntries(fm.Active));
        }
        foreach (var k in _panelViews.Keys.Where(k => !fkeep.Contains(k)).ToList())
        {
            _panels.Children.Remove(_panelViews[k]);
            _panelViews.Remove(k);
        }
        ApplyQuickHide(false);
    }

    // ---- Desktop pages -----------------------------------------------------------------------

    /// <summary>
    /// Shows the controller's current page. With a direction, the old page slides out and the new
    /// one slides in from that side. A panel being dragged by its title stays under the cursor.
    /// </summary>
    public void SwitchPage(int direction, PanelControl? carried)
    {
        TakeMergeTarget();
        StopSlide();
        double w = Root.ActualWidth, h = Root.ActualHeight;
        bool animate = direction != 0 && SystemParameters.ClientAreaAnimation && w > 0 && h > 0 && IsVisible;
        RenderTargetBitmap? shot = null;
        if (animate)
        {
            try
            {
                // Keep the carried panel out of the picture. (Hiding it would release its mouse capture
                // and end the drag, so it is shifted out of frame instead.)
                if (carried != null) carried.RenderTransform = new TranslateTransform(-4 * w - 1000, 0);
                _page.UpdateLayout();
                shot = new RenderTargetBitmap((int)Math.Ceiling(w * Scale), (int)Math.Ceiling(h * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
                shot.Render(_page);
                shot.Freeze();
            }
            catch { shot = null; }
            finally { if (carried != null) carried.RenderTransform = Transform.Identity; }
            animate = shot != null;
        }

        _c.RenderSurface(this);

        if (animate)
        {
            int version = ++_slideVersion;
            _ghost.Source = shot;
            _ghost.Width = w; _ghost.Height = h;
            Canvas.SetLeft(_ghost, 0); Canvas.SetTop(_ghost, 0);
            _ghost.Visibility = Visibility.Visible;
            var dur = new Duration(TimeSpan.FromMilliseconds(250));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var slideOut = new DoubleAnimation(0, -direction * w, dur) { EasingFunction = ease };
            slideOut.Completed += (_, _) => { if (version == _slideVersion) StopSlide(); };
            _ghostShift.BeginAnimation(TranslateTransform.XProperty, slideOut);
            _pageShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(direction * w, 0, dur) { EasingFunction = ease });
            if (carried != null && ReferenceEquals(ViewOf(carried.Model), carried))
            {
                // Cancel the layer's slide for the carried panel so it stays put.
                var keep = new TranslateTransform();
                carried.RenderTransform = keep;
                keep.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-direction * w, 0, dur) { EasingFunction = ease });
                _slideCarried = carried;
            }
        }
        ShowDots();
    }

    void StopSlide()
    {
        _pageShift.BeginAnimation(TranslateTransform.XProperty, null);
        _pageShift.X = 0;
        _ghostShift.BeginAnimation(TranslateTransform.XProperty, null);
        _ghostShift.X = 0;
        _ghost.Visibility = Visibility.Collapsed;
        _ghost.Source = null;
        if (_slideCarried != null) { _slideCarried.RenderTransform = Transform.Identity; _slideCarried = null; }
    }

    /// <summary>Rebuilds the page dots when the page count or current page changed (shown only with 2+ pages).</summary>
    void UpdateDots()
    {
        int count = _c.PageCount(this), cur = _c.CurrentPage(this);
        if (!_c.Settings.PagesEnabled || count < 2 || _c.QuickHidden)
        {
            _dotsHost.Visibility = Visibility.Collapsed;
            _dotsCount = -1;
            return;
        }
        bool appeared = _dotsHost.Visibility != Visibility.Visible;
        if (count != _dotsCount || cur != _dotsCurrent)
        {
            _dotsCount = count; _dotsCurrent = cur;
            _dots.Children.Clear();
            for (int i = 0; i < count; i++)
            {
                int index = i;
                bool on = i == cur;
                var dot = new Ellipse
                {
                    Width = on ? 9 : 7, Height = on ? 9 : 7,
                    Fill = Brushes.White,
                    Opacity = on ? 1 : 0.5,
                    Stroke = new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)),
                    StrokeThickness = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var hit = new Border
                {
                    Child = dot, Width = 18, Height = 18, Background = Brushes.Transparent, Cursor = Cursors.Hand,
                    ToolTip = $"Page {i + 1}",
                };
                hit.MouseLeftButtonDown += (_, e) => { e.Handled = true; _c.GoToPage(this, index); };
                _dots.Children.Add(hit);
            }
        }
        _dotsHost.Visibility = Visibility.Visible;
        _dotsHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = _dotsHost.DesiredSize;
        Canvas.SetLeft(_dotsHost, Math.Max(0, (Root.ActualWidth - size.Width) / 2));
        Canvas.SetTop(_dotsHost, Math.Max(0, Root.ActualHeight - size.Height - 10));
        if (appeared) ShowDots();
    }

    /// <summary>Fades the page dots in; they fade out again after a short idle time.</summary>
    public void ShowDots()
    {
        if (_dotsHost.Visibility != Visibility.Visible) return;
        if (SystemParameters.ClientAreaAnimation)
            _dotsHost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
        else
        {
            _dotsHost.BeginAnimation(OpacityProperty, null);
            _dotsHost.Opacity = 1;
        }
        _dotsTimer.Stop();
        if (!_dotsHost.IsMouseOver) _dotsTimer.Start();
    }

    void ClampPanel(PanelModel f)
    {
        double w = Root.ActualWidth, h = Root.ActualHeight;
        if (w <= 0 || h <= 0) return;
        f.Width = Math.Clamp(f.Width, Math.Min(120, w), w);
        f.Height = Math.Clamp(f.Height, Math.Min(70, h), h);
        f.X = Math.Clamp(f.X, 0, Math.Max(0, w - f.Width));
        f.Y = Math.Clamp(f.Y, 0, Math.Max(0, h - PanelControl.TitleH));
    }

    int _nextZ = 1;

    public void BringToFront(PanelControl fc)
    {
        if (_nextZ > 10000)
        {
            int z = 1;
            foreach (var f in _panelViews.Values.OrderBy(Panel.GetZIndex))
                Panel.SetZIndex(f, z++);
            _nextZ = z;
        }
        Panel.SetZIndex(fc, _nextZ++);
    }

    public void SetBackdrop(WallpaperBackdrop? b)
    {
        if (ReferenceEquals(Backdrop, b)) return;
        Backdrop = b;
        foreach (var f in _panelViews.Values) f.RefreshBackground();
    }

    public PanelControl? ViewOf(PanelModel m) => _panelViews.TryGetValue(m.Id, out var f) ? f : null;

    public void RefreshIcons() { foreach (var v in AllIconViews) v.Update(v.Entry); }

    public void UpdateSelectionVisuals()
    {
        foreach (var v in AllIconViews) v.SetSelected(_c.IsSelected(v.Entry.ParsingName));
    }

    public void ApplyQuickHide(bool animate)
    {
        bool hidden = _c.QuickHidden;
        SetHidden(_free, hidden, animate);
        foreach (var f in _panelViews.Values)
            SetHidden(f, hidden && _c.Settings.HidePanelsToo && !f.Model.ExcludeFromQuickHide, animate);
        UpdateDots();
    }

    static void SetHidden(UIElement el, bool hidden, bool animate)
    {
        el.IsHitTestVisible = !hidden;
        double to = hidden ? 0 : 1;
        if (animate && SystemParameters.ClientAreaAnimation) el.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(220)));
        else { el.BeginAnimation(OpacityProperty, null); el.Opacity = to; }
    }

    // ---- Hit testing -------------------------------------------------------------------------

    public (IconView? icon, PanelControl? panel) HitTest(Point p)
    {
        IconView? icon = null;
        PanelControl? panel = null;
        var hit = Root.InputHitTest(p) as DependencyObject;
        while (hit != null && hit != Root)
        {
            if (icon == null && hit is IconView iv) icon = iv;
            if (hit is PanelControl fc) { panel = fc; break; }
            hit = hit is Visual ? VisualTreeHelper.GetParent(hit) : LogicalTreeHelper.GetParent(hit);
        }
        return (icon, panel);
    }

    public bool ContainsScreenPoint(POINT pt)
    {
        var wa = Screen.Bounds;
        return pt.X >= wa.Left && pt.X < wa.Right && pt.Y >= wa.Top && pt.Y < wa.Bottom;
    }

    public Point FromScreen(POINT pt) => Root.PointFromScreen(new Point(pt.X, pt.Y));

    // ---- Snapping & merge targets ------------------------------------------------------------

    public Rect Snap(Rect r, PanelControl self, bool moving, int edges)
    {
        const double T = 10, Gap = 6;
        var xs = new List<double> { 0, Root.ActualWidth };
        var ys = new List<double> { 0, Root.ActualHeight };
        foreach (var f in _panelViews.Values)
        {
            if (f == self) continue;
            var m = f.Model;
            double h = f.IsRolledUpVisual ? PanelControl.TitleH : m.Height;
            xs.AddRange(new[] { m.X, m.X + m.Width, m.X - Gap, m.X + m.Width + Gap });
            ys.AddRange(new[] { m.Y, m.Y + h, m.Y - Gap, m.Y + h + Gap });
        }
        static double Best(double v, List<double> c, double t) { double best = 0, bd = t; foreach (var x in c) { double d = Math.Abs(x - v); if (d < bd) { bd = d; best = x - v; } } return best; }

        if (moving)
        {
            double dl = Best(r.Left, xs, T), dr = Best(r.Right, xs, T);
            double dx = dl != 0 && (dr == 0 || Math.Abs(dl) <= Math.Abs(dr)) ? dl : dr;
            double dt = Best(r.Top, ys, T), db = Best(r.Bottom, ys, T);
            double dy = dt != 0 && (db == 0 || Math.Abs(dt) <= Math.Abs(db)) ? dt : db;
            r.X += dx; r.Y += dy;
            r.X = Math.Clamp(r.X, 0, Math.Max(0, Root.ActualWidth - r.Width));
            r.Y = Math.Clamp(r.Y, 0, Math.Max(0, Root.ActualHeight - PanelControl.TitleH));
            return r;
        }
        double left = r.Left, right = r.Right, top = r.Top, bottom = r.Bottom;
        if ((edges & 1) != 0) left += Best(left, xs, T);
        if ((edges & 2) != 0) right += Best(right, xs, T);
        if ((edges & 4) != 0) top += Best(top, ys, T);
        if ((edges & 8) != 0) bottom += Best(bottom, ys, T);
        double maxW = Root.ActualWidth, maxH = Root.ActualHeight;
        left = Math.Clamp(left, 0, maxW);
        right = Math.Clamp(right, 0, maxW);
        top = Math.Clamp(top, 0, maxH);
        bottom = Math.Clamp(bottom, 0, maxH);
        if (right - left < 120)
        {
            if ((edges & 1) != 0 && (edges & 2) == 0)
            {
                left = Math.Max(0, right - 120);
                right = Math.Max(right, left + Math.Min(120, maxW));
            }
            else
            {
                right = Math.Min(maxW, left + 120);
                left = Math.Min(left, Math.Max(0, right - Math.Min(120, maxW)));
            }
        }
        if (bottom - top < 70)
        {
            if ((edges & 4) != 0 && (edges & 8) == 0)
            {
                top = Math.Max(0, bottom - 70);
                bottom = Math.Max(bottom, top + Math.Min(70, maxH));
            }
            else
            {
                bottom = Math.Min(maxH, top + 70);
                top = Math.Min(top, Math.Max(0, bottom - Math.Min(70, maxH)));
            }
        }
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    public void UpdateMergeTarget(PanelControl source, Point p)
    {
        PanelControl? target = _panelViews.Values.FirstOrDefault(f => f != source && f.TitleContains(p));
        if (target != _mergeTarget)
        {
            _mergeTarget?.SetMergeHighlight(false);
            _mergeTarget = target;
            _mergeTarget?.SetMergeHighlight(true);
        }
    }

    public PanelControl? TakeMergeTarget()
    {
        var t = _mergeTarget;
        _mergeTarget?.SetMergeHighlight(false);
        _mergeTarget = null;
        return t;
    }

    public void ShowTabGhost(string text, Point p)
    {
        ((TextBlock)_tabGhost.Child).Text = text;
        _tabGhost.Visibility = Visibility.Visible;
        Canvas.SetLeft(_tabGhost, p.X + 12);
        Canvas.SetTop(_tabGhost, p.Y + 8);
    }

    public void HideTabGhost() => _tabGhost.Visibility = Visibility.Collapsed;

    // ---- Empty-desktop mouse gestures --------------------------------------------------------

    void Root_LeftDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        Focus();
        _c.NoteContext(this, null);
        if (e.ClickCount == 2)
        {
            if (_c.Settings.QuickHideEnabled) _c.ToggleQuickHide();
            return;
        }
        BeginMarquee(e);
    }

    public void BeginMarquee(MouseButtonEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        _marqueeBase = ctrl ? new HashSet<string>(_c.SelectedNames(), StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        if (!ctrl) _c.ClearSelection();
        _gesture = Gesture.Marquee;
        _gStart = e.GetPosition(Root);
        Root.CaptureMouse();
    }

    void Root_RightDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        Focus();
        _c.NoteContext(this, null);
        _gesture = Gesture.RightDraw;
        _gStart = e.GetPosition(Root);
        Root.CaptureMouse();
        e.Handled = true;
    }

    void Root_Move(object sender, MouseEventArgs e)
    {
        if (_gesture == Gesture.None) return;
        var p = e.GetPosition(Root);
        var r = new Rect(_gStart, p);
        if (_gesture == Gesture.Marquee)
        {
            if (r.Width < 3 && r.Height < 3) return;
            _marquee.Visibility = Visibility.Visible;
            Canvas.SetLeft(_marquee, r.X); Canvas.SetTop(_marquee, r.Y);
            _marquee.Width = r.Width; _marquee.Height = r.Height;
            var sel = new HashSet<string>(_marqueeBase, StringComparer.OrdinalIgnoreCase);
            foreach (var v in AllIconViews)
            {
                if (!v.IsVisible) continue;
                var tl = v.TranslatePoint(new Point(0, 0), Root);
                if (r.IntersectsWith(new Rect(tl, new Size(v.ActualWidth, v.ActualHeight)))) sel.Add(v.Entry.ParsingName);
            }
            _c.SetSelection(sel);
        }
        else if (_gesture == Gesture.RightDraw)
        {
            if (r.Width < 8 && r.Height < 8) return;
            _drawRect.Visibility = Visibility.Visible;
            Canvas.SetLeft(_drawRect, r.X); Canvas.SetTop(_drawRect, r.Y);
            _drawRect.Width = r.Width; _drawRect.Height = r.Height;
        }
    }

    void Root_LeftUp(object sender, MouseButtonEventArgs e)
    {
        if (_gesture == Gesture.Marquee) EndGesture(false);
    }

    void Root_RightUp(object sender, MouseButtonEventArgs e)
    {
        if (_gesture != Gesture.RightDraw) return;
        e.Handled = true;
        var p = e.GetPosition(Root);
        var r = new Rect(_gStart, p);
        bool drew = _drawRect.Visibility == Visibility.Visible && r.Width >= 60 && r.Height >= 40;
        EndGesture(false, keepDrawRect: drew);
        if (drew) _c.ShowDrawnPanelMenu(this, r, () => _drawRect.Visibility = Visibility.Collapsed);
        else _c.ShowDesktopMenu(this, p);
    }

    void EndGesture(bool cancel, bool keepDrawRect = false)
    {
        if (_gesture == Gesture.None) return;
        _gesture = Gesture.None;
        _marquee.Visibility = Visibility.Collapsed;
        if (!keepDrawRect) _drawRect.Visibility = Visibility.Collapsed;
        if (Root.IsMouseCaptured) Root.ReleaseMouseCapture();
    }
}
