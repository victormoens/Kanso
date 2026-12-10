using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Kanso.Model;
using Kanso.Shell;

namespace Kanso.UI;

/// <summary>One desktop-style icon (image + label) used both on the free desktop and inside panels.</summary>
public sealed class IconView : Border
{
    static readonly Brush HoverBg = Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
    static readonly Brush HoverBorder = Frozen(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF));
    static readonly Brush SelBg = Frozen(Color.FromArgb(0x66, 0x3D, 0x8B, 0xE0));
    static readonly Brush SelBorder = Frozen(Color.FromArgb(0xB0, 0x66, 0xAA, 0xF0));
    static readonly Brush ShadowBrush = Frozen(Color.FromArgb(0xD8, 0, 0, 0));
    static readonly Dictionary<int, ImageSource?> LinkOverlays = new();

    readonly DesktopController _c;
    readonly Image _image = new();
    readonly Image _overlay = new();
    readonly Grid _labelHost = new() { Margin = new Thickness(0, 3, 0, 0) };
    readonly TextBlock _label = new();
    readonly TextBlock? _labelShadow;
    readonly StackPanel _stack = new();
    TextBox? _editor;
    Point _downPos;
    bool _down, _dragStarted;
    bool _hover;

    public ShellEntry Entry { get; private set; }
    /// <summary>The panel tab showing this icon, or null for the free desktop.</summary>
    public PanelTab? Tab { get; }
    public DesktopSurface Surface { get; }
    public int IconDip { get; private set; }
    public bool IsSelectedView { get; private set; }

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public IconView(DesktopController c, DesktopSurface surface, ShellEntry entry, PanelTab? tab, int iconDip, double width)
    {
        _c = c;
        Surface = surface;
        Tab = tab;
        Entry = entry;
        IconDip = iconDip;

        Width = width - 2; // + 1px margin on each side = one grid cell
        Padding = new Thickness(2, 3, 2, 3);
        Margin = new Thickness(1);
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(3);
        Background = Brushes.Transparent;
        BorderBrush = Brushes.Transparent;
        SnapsToDevicePixels = true;
        Focusable = false;

        var imgHost = new Grid { Width = iconDip, Height = iconDip, HorizontalAlignment = HorizontalAlignment.Center };
        _image.Width = iconDip; _image.Height = iconDip;
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        _overlay.Width = Math.Max(12, iconDip * 0.42); _overlay.Height = _overlay.Width;
        _overlay.HorizontalAlignment = HorizontalAlignment.Left; _overlay.VerticalAlignment = VerticalAlignment.Bottom;
        imgHost.Children.Add(_image);
        imgHost.Children.Add(_overlay);

        ConfigureLabel(_label);
        _label.Foreground = Brushes.White;
        _label.Margin = new Thickness(0);
        if (c.Settings.LabelShadow)
        {
            _labelShadow = new TextBlock
            {
                Foreground = ShadowBrush,
                Margin = new Thickness(1, 1, -1, -1),
                IsHitTestVisible = false,
            };
            ConfigureLabel(_labelShadow);
            _labelHost.Children.Add(_labelShadow);
        }
        _labelHost.Children.Add(_label);

        _stack.Children.Add(imgHost);
        _stack.Children.Add(_labelHost);
        Child = _stack;

        ToolTipService.SetInitialShowDelay(this, 900);
        Update(entry);
    }

    static void ConfigureLabel(TextBlock tb)
    {
        tb.FontSize = 12;
        tb.TextAlignment = TextAlignment.Center;
        tb.TextWrapping = TextWrapping.Wrap;
        tb.TextTrimming = TextTrimming.CharacterEllipsis;
        tb.LineHeight = 15;
        tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        tb.MaxHeight = 30;
    }

    public void Update(ShellEntry entry)
    {
        Entry = entry;
        _label.Text = entry.DisplayName;
        if (_labelShadow != null) _labelShadow.Text = entry.DisplayName;
        ToolTip = entry.IsFileSystem ? $"{entry.DisplayName}\n{(entry.IsFolder ? "Folder" : FormatSize(entry.Size))}  ·  {entry.Modified:g}" : entry.DisplayName;
        int px = (int)Math.Round(IconDip * Surface.Scale);
        var cached = _c.Icons.TryGetCached(entry, px);
        if (cached != null) _image.Source = cached;
        else _c.Icons.Request(entry, px, img => { if (ReferenceEquals(Entry, entry) || Entry.ParsingName == entry.ParsingName) _image.Source = img; });

        if (entry.IsLink)
        {
            int ov = (int)Math.Round(_overlay.Width * Surface.Scale);
            if (!LinkOverlays.TryGetValue(ov, out var overlay))
            {
                overlay = IconLoader.LinkOverlay(ov);
                LinkOverlays[ov] = overlay;
            }
            _overlay.Source = overlay;
        }
        else _overlay.Source = null;
    }

    static string FormatSize(long b) =>
        b < 1024 ? $"{b} bytes" : b < 1 << 20 ? $"{b / 1024.0:0.#} KB" : b < 1 << 30 ? $"{b / 1048576.0:0.#} MB" : $"{b / 1073741824.0:0.##} GB";

    public void SetSelected(bool selected)
    {
        if (IsSelectedView == selected) return;
        IsSelectedView = selected;
        double maxH = selected ? double.PositiveInfinity : 30;
        _label.MaxHeight = maxH;
        if (_labelShadow != null) _labelShadow.MaxHeight = maxH;
        Panel.SetZIndex(this, selected ? 10 : 0);
        Refresh();
    }

    public void SetAutoFade(double opacity) => Opacity = _hover || IsSelectedView ? 1 : opacity;

    void Refresh()
    {
        if (IsSelectedView) { Background = SelBg; BorderBrush = SelBorder; }
        else if (_hover) { Background = HoverBg; BorderBrush = HoverBorder; }
        else { Background = Brushes.Transparent; BorderBrush = Brushes.Transparent; }
        if (_c.Settings.AutoFadeEnabled && Tab == null) Opacity = _hover || IsSelectedView ? 1 : _c.Settings.AutoFadeOpacity;
    }

    protected override void OnMouseEnter(MouseEventArgs e) { _hover = true; Refresh(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(MouseEventArgs e) { _hover = false; Refresh(); base.OnMouseLeave(e); }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_editor != null) return;
        Surface.Focus();
        _c.NoteContext(Surface, Tab);
        if (e.ClickCount == 2) { _c.OpenItem(this); return; }

        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (ctrl) _c.ToggleSelect(this);
        else if (shift) _c.RangeSelect(this);
        else if (!IsSelectedView) _c.SelectOnly(this);

        _downPos = e.GetPosition(Surface);
        _down = true;
        _dragStarted = false;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!_down || _dragStarted || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(Surface);
        if (Math.Abs(p.X - _downPos.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - _downPos.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragStarted = true;
        _down = false;
        ReleaseMouseCapture();
        _c.BeginDrag(this, e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        bool click = _down && !_dragStarted;
        _down = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (click && Keyboard.Modifiers == ModifierKeys.None && IsSelectedView) _c.SelectOnly(this);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _down = false;
        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e) => e.Handled = true;

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        _c.NoteContext(Surface, Tab);
        if (!IsSelectedView) _c.SelectOnly(this);
        _c.ShowItemMenu(this, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
    }

    // ---- In-place rename -----------------------------------------------------------------

    public void BeginRename()
    {
        if (_editor != null || !Entry.CanRename || _c.IsViewLocked(this)) return;
        string text = ShellActions.GetEditName(Entry.ParsingName) ?? Entry.DisplayName;
        _editor = new TextBox
        {
            Text = text,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            MaxHeight = 80,
            Margin = new Thickness(0, 3, 0, 0),
            Padding = new Thickness(1),
            BorderThickness = new Thickness(1),
        };
        _labelHost.Visibility = Visibility.Collapsed;
        _stack.Children.Add(_editor);
        Panel.SetZIndex(this, 20);
        _editor.Loaded += (_, _) =>
        {
            _editor.Focus();
            int dot = Entry.IsFolder ? -1 : text.LastIndexOf('.');
            _editor.Select(0, dot > 0 ? dot : text.Length);
        };
        _editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; EndRename(true); }
            else if (e.Key == Key.Escape) { e.Handled = true; EndRename(false); }
        };
        _editor.LostKeyboardFocus += (_, _) => EndRename(true);
    }

    void EndRename(bool commit)
    {
        if (_editor == null) return;
        var ed = _editor;
        _editor = null;
        string newName = ed.Text.Trim();
        _stack.Children.Remove(ed);
        _labelHost.Visibility = Visibility.Visible;
        Panel.SetZIndex(this, IsSelectedView ? 10 : 0);
        if (commit && newName.Length > 0) _c.CommitRename(this, newName);
        Surface.Focus();
    }

    public bool IsRenaming => _editor != null;
}
