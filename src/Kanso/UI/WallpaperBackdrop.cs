using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Kanso.Native;
using Kanso.Shell;
using Rectangle = System.Drawing.Rectangle;

namespace Kanso.UI;

/// <summary>
/// The wallpaper of one monitor, composed exactly as Windows draws it, blurred at reduced resolution.
/// Panels paint a crop of it (ImageBrush.Viewbox) under their tint, which gives a blur "through" the panel
/// without any per-frame work: the panel surface only ever sits on top of the wallpaper.
/// </summary>
public sealed class WallpaperBackdrop
{
    /// <summary>Frozen, opaque, blurred image of the whole monitor (not just the work area, so edges blur cleanly).</summary>
    public BitmapSource Image { get; }
    /// <summary>Monitor rectangle in physical pixels the image covers.</summary>
    public Rectangle Monitor { get; }
    public string Key { get; }
    readonly double _sx, _sy; // image pixels per monitor pixel

    WallpaperBackdrop(BitmapSource image, Rectangle monitor, string key)
    {
        Image = image;
        Monitor = monitor;
        Key = key;
        _sx = image.PixelWidth / (double)monitor.Width;
        _sy = image.PixelHeight / (double)monitor.Height;
    }

    /// <summary>
    /// ImageBrush viewbox (absolute, in image units = pixels at 96 dpi) for a rectangle given in the
    /// surface's DIPs. <paramref name="area"/> is the surface window rectangle (work area) in pixels.
    /// </summary>
    public Rect ViewboxFor(Rect dip, Rectangle area, double scale)
    {
        double ox = area.X - Monitor.X, oy = area.Y - Monitor.Y;
        return new Rect((dip.X * scale + ox) * _sx, (dip.Y * scale + oy) * _sy,
                        Math.Max(0, dip.Width * scale * _sx), Math.Max(0, dip.Height * scale * _sy));
    }

    public static string MakeKey(MonitorWallpaper w, double radius, double scale) =>
        $"{w.Key}|{radius:0.##}|{scale:0.###}";

    // ---- Building (any STA thread) -------------------------------------------------------------

    /// <summary>Saturation boost baked into the blurred image (frosted glass looks washed out without it).</summary>
    const double Saturation = 1.2;

    /// <summary>
    /// Composes the wallpaper for one monitor and blurs it. <paramref name="radius"/> is in DIPs at
    /// <paramref name="scale"/>; the image is built at 1/2 - 1/8 resolution depending on the radius.
    /// </summary>
    public static WallpaperBackdrop? Build(MonitorWallpaper w, double radius, double scale)
    {
        var mon = w.Monitor;
        if (mon.Width <= 0 || mon.Height <= 0) return null;
        double sigmaPx = Math.Max(1, radius * scale * 0.75);       // gaussian sigma in screen pixels
        double factor = Math.Clamp(sigmaPx / 3.5, 1, 8);           // downscale so sigma is ~3.5 image px
        int tw = Math.Max(1, (int)Math.Round(mon.Width / factor));
        int th = Math.Max(1, (int)Math.Round(mon.Height / factor));
        double sx = tw / (double)mon.Width, sy = th / (double)mon.Height;

        var composed = Compose(w, tw, th, sx, sy);
        var px = new byte[tw * th * 4];
        composed.CopyPixels(px, tw * 4, 0);

        GaussianBlur(px, tw, th, sigmaPx * (sx + sy) / 2);
        Saturate(px, Saturation);

        var bmp = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgra32, null, px, tw * 4);
        bmp.Freeze();
        return new WallpaperBackdrop(bmp, mon, MakeKey(w, radius, scale));
    }

    /// <summary>
    /// The monitor's wallpaper as Windows draws it (background color + image per position mode),
    /// rendered at <paramref name="tw"/>×<paramref name="th"/>. Public for the test harness.
    /// </summary>
    public static BitmapSource Compose(MonitorWallpaper w, int tw, int th, double sx, double sy)
    {
        var mon = w.Monitor;
        uint rgb = w.BackgroundRgb;
        var bg = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        bg.Freeze();

        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(bg, null, new Rect(0, 0, tw, th));
            if (w.Path != null)
            {
                try { DrawImage(dc, w, mon, sx, sy); }
                catch { /* unreadable image: background color only */ }
            }
        }
        var rtb = new RenderTargetBitmap(tw, th, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    static void DrawImage(DrawingContext dc, MonitorWallpaper w, Rectangle mon, double sx, double sy)
    {
        var (iw, ih) = ImageSize(w.Path!);
        if (iw <= 0 || ih <= 0) return;
        double mw = mon.Width, mh = mon.Height;

        // Destination rectangle in monitor pixels (relative to the monitor's top-left).
        Rect dest;
        switch (w.Position)
        {
            case WallpaperPosition.Center:
                dest = new Rect(Math.Floor((mw - iw) / 2), Math.Floor((mh - ih) / 2), iw, ih);
                break;
            case WallpaperPosition.Stretch:
                dest = new Rect(0, 0, mw, mh);
                break;
            case WallpaperPosition.Fit:
            {
                double k = Math.Min(mw / iw, mh / ih);
                dest = new Rect((mw - iw * k) / 2, (mh - ih * k) / 2, iw * k, ih * k);
                break;
            }
            case WallpaperPosition.Span:
            {
                // One image filling the bounding box of all monitors.
                var v = w.VirtualScreen.IsEmpty ? mon : w.VirtualScreen;
                double k = Math.Max(v.Width / (double)iw, v.Height / (double)ih);
                dest = new Rect(v.X - mon.X + (v.Width - iw * k) / 2, v.Y - mon.Y + (v.Height - ih * k) / 2, iw * k, ih * k);
                break;
            }
            case WallpaperPosition.Tile:
                dest = new Rect(0, 0, iw, ih);
                break;
            default: // Fill
            {
                double k = Math.Max(mw / iw, mh / ih);
                dest = new Rect((mw - iw * k) / 2, (mh - ih * k) / 2, iw * k, ih * k);
                break;
            }
        }

        // Decode only as many pixels as end up in the reduced image (x1.5 for a clean downscale).
        int decodeW = (int)Math.Ceiling(Math.Min(iw, dest.Width * sx * 1.5));
        var img = LoadImage(w.Path!, Math.Max(1, decodeW));
        var scaled = new Rect(dest.X * sx, dest.Y * sy, dest.Width * sx, dest.Height * sy);

        if (w.Position == WallpaperPosition.Tile)
        {
            var tile = new ImageBrush(img)
            {
                TileMode = TileMode.Tile,
                Stretch = Stretch.Fill,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = scaled,
            };
            RenderOptions.SetBitmapScalingMode(tile, BitmapScalingMode.HighQuality);
            tile.Freeze();
            dc.DrawRectangle(tile, null, new Rect(0, 0, mw * sx, mh * sy));
        }
        else dc.DrawImage(img, scaled);
    }

    static (int w, int h) ImageSize(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        var f = dec.Frames[0];
        return (f.PixelWidth, f.PixelHeight);
    }

    static BitmapSource LoadImage(string path, int decodeWidth)
    {
        // Read into memory: the file (e.g. TranscodedWallpaper) can be rewritten by Explorer at any time.
        using var ms = new MemoryStream(File.ReadAllBytes(path));
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bi.StreamSource = ms;
        bi.DecodePixelWidth = decodeWidth;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }

    // ---- Pixel work ----------------------------------------------------------------------------

    /// <summary>Gaussian blur approximated by three box blurs (separable, clamped edges), in place on BGRA.</summary>
    public static void GaussianBlur(byte[] px, int w, int h, double sigma)
    {
        if (sigma < 0.5) return;
        int n = w * h;
        var ch = new[] { new int[n], new int[n], new int[n] };
        var tmp = new int[n];
        for (int i = 0; i < n; i++)
        {
            // 8 extra bits of precision keep smooth gradients from banding across passes.
            ch[0][i] = px[i * 4] << 8; ch[1][i] = px[i * 4 + 1] << 8; ch[2][i] = px[i * 4 + 2] << 8;
        }
        var boxes = BoxSizes(sigma, 3);
        foreach (var c in ch)
            foreach (int r in boxes)
            {
                if (r <= 0) continue;
                BoxH(c, tmp, w, h, r);
                BoxV(tmp, c, w, h, r);
            }
        for (int i = 0; i < n; i++)
        {
            px[i * 4] = (byte)Math.Clamp((ch[0][i] + 128) >> 8, 0, 255);
            px[i * 4 + 1] = (byte)Math.Clamp((ch[1][i] + 128) >> 8, 0, 255);
            px[i * 4 + 2] = (byte)Math.Clamp((ch[2][i] + 128) >> 8, 0, 255);
            px[i * 4 + 3] = 255;
        }
    }

    /// <summary>Box radii whose repeated application approximates a gaussian of the given sigma.</summary>
    static int[] BoxSizes(double sigma, int n)
    {
        double ideal = Math.Sqrt(12 * sigma * sigma / n + 1);
        int wl = (int)Math.Floor(ideal);
        if (wl % 2 == 0) wl--;
        int wu = wl + 2;
        double mIdeal = (12 * sigma * sigma - n * wl * wl - 4 * n * wl - 3 * n) / (-4 * wl - 4);
        int m = (int)Math.Round(mIdeal);
        var r = new int[n];
        for (int i = 0; i < n; i++) r[i] = ((i < m ? wl : wu) - 1) / 2;
        return r;
    }

    static void BoxH(int[] src, int[] dst, int w, int h, int r)
    {
        int div = 2 * r + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            long acc = 0;
            for (int k = -r; k <= r; k++) acc += src[row + Math.Clamp(k, 0, w - 1)];
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = (int)(acc / div);
                acc += src[row + Math.Min(x + r + 1, w - 1)] - src[row + Math.Max(x - r, 0)];
            }
        }
    }

    static void BoxV(int[] src, int[] dst, int w, int h, int r)
    {
        int div = 2 * r + 1;
        for (int x = 0; x < w; x++)
        {
            long acc = 0;
            for (int k = -r; k <= r; k++) acc += src[Math.Clamp(k, 0, h - 1) * w + x];
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = (int)(acc / div);
                acc += src[Math.Min(y + r + 1, h - 1) * w + x] - src[Math.Max(y - r, 0) * w + x];
            }
        }
    }

    static void Saturate(byte[] px, double s)
    {
        for (int i = 0; i < px.Length; i += 4)
        {
            double b = px[i], g = px[i + 1], r = px[i + 2];
            double l = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            px[i] = (byte)Math.Clamp(l + (b - l) * s, 0, 255);
            px[i + 1] = (byte)Math.Clamp(l + (g - l) * s, 0, 255);
            px[i + 2] = (byte)Math.Clamp(l + (r - l) * s, 0, 255);
        }
    }

    // ---- Acrylic noise -------------------------------------------------------------------------

    static readonly Dictionary<int, ImageBrush> _noise = new();

    /// <summary>A shared, frozen, tiled grain texture mapped 1:1 to device pixels at the given scale.</summary>
    public static ImageBrush NoiseBrush(double scale)
    {
        int key = (int)Math.Round(scale * 100);
        if (_noise.TryGetValue(key, out var b)) return b;
        const int N = 128;
        var px = new byte[N * N * 4];
        var rnd = new Random(1234);
        for (int i = 0; i < px.Length; i += 4)
        {
            // Light and dark specks, very low alpha (premultiplied).
            bool light = rnd.Next(2) == 0;
            int a = rnd.Next(0, 22);
            byte v = (byte)(light ? a : 0);
            px[i] = v; px[i + 1] = v; px[i + 2] = v; px[i + 3] = (byte)a;
        }
        var bmp = BitmapSource.Create(N, N, 96, 96, PixelFormats.Pbgra32, null, px, N * 4);
        bmp.Freeze();
        b = new ImageBrush(bmp)
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.Fill,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, N / scale, N / scale),
        };
        RenderOptions.SetBitmapScalingMode(b, BitmapScalingMode.NearestNeighbor);
        b.Freeze();
        _noise[key] = b;
        return b;
    }
}
