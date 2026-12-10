using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Kanso.Native;

namespace Kanso.Shell;

/// <summary>Loads shell icons/thumbnails on a background STA thread and caches them.</summary>
public sealed class IconLoader : IDisposable
{
    const int MaxCacheEntries = 1024;

    readonly record struct Key(string Name, int Size, long Stamp, uint Tint, int Strength);
    sealed record LoadRequest(Key Key, uint Tint, double Strength);

    readonly BlockingCollection<LoadRequest> _queue = new();
    readonly object _sync = new();
    readonly Dictionary<Key, LinkedListNode<(Key Key, ImageSource Image)>> _cache = new();
    readonly LinkedList<(Key Key, ImageSource Image)> _lru = new();
    readonly Dictionary<Key, List<Action<ImageSource>>> _pending = new();
    volatile bool _disposed;
    readonly Dispatcher _ui;
    readonly Thread _thread;

    uint _tintColor;
    double _tintStrength = 0.85;

    /// <summary>Tint color (ARGB, 0 = off) and strength applied to every icon.</summary>
    public uint TintColor
    {
        get { lock (_sync) return _tintColor; }
        private set { lock (_sync) _tintColor = value; }
    }
    public double TintStrength
    {
        get { lock (_sync) return _tintStrength; }
        private set { lock (_sync) _tintStrength = value; }
    }

    public IconLoader(Dispatcher ui)
    {
        _ui = ui;
        _thread = new Thread(Run) { IsBackground = true, Name = "IconLoader" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void SetTint(uint argb, double strength)
    {
        lock (_sync)
        {
            _tintColor = argb;
            _tintStrength = strength;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _cache.Clear();
            _lru.Clear();
        }
    }

    public ImageSource? TryGetCached(ShellEntry e, int sizePx)
    {
        lock (_sync)
        {
            var key = MakeKey(e, sizePx, _tintColor, _tintStrength);
            if (!_cache.TryGetValue(key, out var node)) return null;
            MoveToFront(node);
            return node.Value.Image;
        }
    }

    public void Request(ShellEntry e, int sizePx, Action<ImageSource> done)
    {
        Key key;
        uint tint;
        double strength;
        ImageSource? cached = null;
        lock (_sync)
        {
            if (_disposed) return;
            tint = _tintColor;
            strength = _tintStrength;
            key = MakeKey(e, sizePx, tint, strength);
            if (_cache.TryGetValue(key, out var node))
            {
                MoveToFront(node);
                cached = node.Value.Image;
            }
            else if (_pending.TryGetValue(key, out var waiters))
            {
                waiters.Add(done);
                return;
            }
            else
            {
                _pending[key] = new List<Action<ImageSource>> { done };
            }
        }
        if (cached != null)
        {
            done(cached);
            return;
        }
        try { _queue.Add(new LoadRequest(key, tint, strength)); }
        catch (InvalidOperationException) { }
    }

    static Key MakeKey(ShellEntry e, int sizePx, uint tint, double strength)
        => new(e.ParsingName, sizePx, e.Modified.Ticks ^ e.Size, tint, tint == 0 ? 0 : (int)Math.Round(strength * 100));

    void MoveToFront(LinkedListNode<(Key Key, ImageSource Image)> node)
    {
        if (node != _lru.First)
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    void Run()
    {
        foreach (var req in _queue.GetConsumingEnumerable())
        {
            if (_disposed) break;
            ImageSource? img = null;
            try { img = Load(req.Key.Name, req.Key.Size, req.Tint, req.Strength); } catch { }
            img ??= Placeholder(req.Key.Size);

            Action<ImageSource>[]? waiters = null;
            lock (_sync)
            {
                if (!_disposed)
                {
                    if (_cache.TryGetValue(req.Key, out var existing))
                    {
                        existing.Value = (req.Key, img);
                        MoveToFront(existing);
                    }
                    else
                    {
                        var node = new LinkedListNode<(Key Key, ImageSource Image)>((req.Key, img));
                        _lru.AddFirst(node);
                        _cache[req.Key] = node;
                        while (_cache.Count > MaxCacheEntries && _lru.Last is { } oldest)
                        {
                            _lru.RemoveLast();
                            _cache.Remove(oldest.Value.Key);
                        }
                    }
                    if (_pending.Remove(req.Key, out var list))
                        waiters = list.ToArray();
                }
            }
            if (!_disposed && waiters != null)
                _ui.BeginInvoke(() => { foreach (var w in waiters) w(img); });
        }
    }

    static ImageSource Placeholder(int size)
    {
        var wb = new WriteableBitmap(size, size, 96, 96, PixelFormats.Pbgra32, null);
        wb.Freeze();
        return wb;
    }

    ImageSource? Load(string parsingName, int size, uint tint, double strength)
    {
        bool placeholder = false;
        if (Path.IsPathRooted(parsingName))
        {
            try
            {
                var attrs = File.GetAttributes(parsingName);
                placeholder = (attrs & (FileAttributes)(0x00400000 | 0x00040000 | 0x1000)) != 0;
            }
            catch { }
        }

        var iid = Shell32.IID_IShellItemImageFactory;
        if (Shell32.SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out var ppv) != 0) return null;
        var factory = Shell32.ComFromPtr<IShellItemImageFactory>(ppv);
        if (factory == null) return null;
        try
        {
            IntPtr hbm;
            int firstFlag = placeholder ? Shell32.SIIGBF_INCACHEONLY : 0;
            if (factory.GetImage(new SIZE(size, size), firstFlag, out hbm) != 0 &&
                factory.GetImage(new SIZE(size, size), Shell32.SIIGBF_ICONONLY, out hbm) != 0)
                return null;
            if (hbm == IntPtr.Zero) return null;
            try
            {
                var bmp = FromHBitmap(hbm);
                if (bmp == null) return null;
                if (tint != 0) bmp = Tint(bmp, tint, strength);
                bmp.Freeze();
                return bmp;
            }
            finally { Win32.DeleteObject(hbm); }
        }
        finally { Marshal.ReleaseComObject(factory); }
    }

    /// <summary>Converts a 32bpp DIB section (premultiplied alpha) to a WPF bitmap, keeping transparency.</summary>
    static BitmapSource? FromHBitmap(IntPtr hbm)
    {
        var ds = new DIBSECTION();
        int got = Win32.GetObject(hbm, Marshal.SizeOf<DIBSECTION>(), ref ds);
        if (got == 0 || ds.dsBm.bmBits == IntPtr.Zero || ds.dsBm.bmBitsPixel != 32)
            return Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

        int w = ds.dsBm.bmWidth, h = Math.Abs(ds.dsBm.bmHeight), stride = w * 4;
        var buf = new byte[stride * h];
        // GetObject reports a positive height even for some top-down DIBs (folder thumbnails from the
        // thumbnail cache), so guessing the row order flipped them. Let GDI copy the rows out top-down.
        var bi = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var dc = Win32.CreateCompatibleDC(IntPtr.Zero);
        try { if (Win32.GetDIBits(dc, hbm, 0, (uint)h, buf, ref bi, 0 /* DIB_RGB_COLORS */) != h) return null; }
        finally { Win32.DeleteDC(dc); }
        // Some thumbnails have no alpha channel at all: treat them as opaque.
        bool anyAlpha = false;
        for (int i = 3; i < buf.Length; i += 4) if (buf[i] != 0) { anyAlpha = true; break; }
        if (!anyAlpha) for (int i = 3; i < buf.Length; i += 4) buf[i] = 255;
        else
        {
            // Icons usually come back with straight (not premultiplied) alpha, often with color left in
            // fully transparent pixels. Shown as Pbgra32 that gives light fringes and stray white pixels,
            // so premultiply when any color channel exceeds its alpha (impossible in premultiplied data).
            bool straight = false;
            for (int i = 0; i < buf.Length && !straight; i += 4)
                straight = buf[i] > buf[i + 3] || buf[i + 1] > buf[i + 3] || buf[i + 2] > buf[i + 3];
            if (straight)
                for (int i = 0; i < buf.Length; i += 4)
                {
                    int a = buf[i + 3];
                    if (a == 255) continue;
                    buf[i] = (byte)((buf[i] * a + 127) / 255);
                    buf[i + 1] = (byte)((buf[i + 1] * a + 127) / 255);
                    buf[i + 2] = (byte)((buf[i + 2] * a + 127) / 255);
                }
        }

        return BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, buf, stride);
    }

    /// <summary>Recolors an icon toward a single tint, keeping its shading.</summary>
    static BitmapSource Tint(BitmapSource src, uint argb, double strength)
    {
        int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
        var buf = new byte[stride * h];
        new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0).CopyPixels(buf, stride, 0);
        double tr = (argb >> 16) & 0xFF, tg = (argb >> 8) & 0xFF, tb = argb & 0xFF;
        for (int i = 0; i < buf.Length; i += 4)
        {
            int a = buf[i + 3];
            if (a == 0) continue;
            double b = buf[i] * 255.0 / a, g = buf[i + 1] * 255.0 / a, r = buf[i + 2] * 255.0 / a;
            double l = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
            double k = 0.35 + 0.9 * l;
            double nr = Math.Min(255, tr * k), ng = Math.Min(255, tg * k), nb = Math.Min(255, tb * k);
            r += (nr - r) * strength; g += (ng - g) * strength; b += (nb - b) * strength;
            buf[i] = (byte)(b * a / 255); buf[i + 1] = (byte)(g * a / 255); buf[i + 2] = (byte)(r * a / 255);
        }
        return BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, buf, stride);
    }

    /// <summary>The shortcut arrow overlay, at the given pixel size.</summary>
    public static ImageSource? LinkOverlay(int sizePx)
    {
        var info = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf<SHSTOCKICONINFO>() };
        // SIID_LINK = 29, SHGSI_ICON = 0x100, SHGSI_LARGEICON = 0
        if (Shell32.SHGetStockIconInfo(29, 0x100, ref info) != 0 || info.hIcon == IntPtr.Zero) return null;
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(sizePx, sizePx));
            src.Freeze();
            return src;
        }
        finally { Win32.DestroyIcon(info.hIcon); }
    }

    /// <summary>Average color of the wallpaper, for adaptive icon tint.</summary>
    public static Color? WallpaperAverageColor()
    {
        try
        {
            var path = DesktopHost.WallpaperPath;
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.UriSource = new Uri(path);
            bi.DecodePixelWidth = 64;
            bi.EndInit();
            var conv = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            var px = new byte[w * h * 4];
            conv.CopyPixels(px, w * 4, 0);
            long r = 0, g = 0, b = 0; int n = w * h;
            for (int i = 0; i < px.Length; i += 4) { b += px[i]; g += px[i + 1]; r += px[i + 2]; }
            var c = Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(b / n));
            // Lift it so tinted icons stay readable on the wallpaper they came from.
            return Lighten(c, 0.45);
        }
        catch { return null; }
    }

    static Color Lighten(Color c, double t) =>
        Color.FromRgb((byte)(c.R + (255 - c.R) * t), (byte)(c.G + (255 - c.G) * t), (byte)(c.B + (255 - c.B) * t));

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _pending.Clear();
        }
        _queue.CompleteAdding();
    }
}
