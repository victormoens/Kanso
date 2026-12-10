using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Kanso.Native;
using Rectangle = System.Drawing.Rectangle;

namespace Kanso.Shell;

/// <summary>How the wallpaper is drawn on one monitor (all rectangles in physical pixels).</summary>
public sealed record MonitorWallpaper(
    string? Path,
    WallpaperPosition Position,
    uint BackgroundRgb,          // 0xRRGGBB
    Rectangle Monitor,
    Rectangle VirtualScreen,     // used by Span
    long Stamp)                  // last-write ticks of the image, 0 if none
{
    public bool HasImage => Path != null;

    /// <summary>Stable key: equal keys produce identical composed wallpapers.</summary>
    public string Key => $"{Path}|{Stamp}|{Position}|{BackgroundRgb:X6}|{Monitor}|{(Position == WallpaperPosition.Span ? VirtualScreen.ToString() : "")}";
}

/// <summary>Reads (never writes) the current wallpaper configuration.</summary>
public static class Wallpaper
{
    /// <summary>
    /// Wallpaper for each monitor rectangle (physical pixels, e.g. Screen.Bounds), in the same order.
    /// Uses IDesktopWallpaper; falls back to SPI_GETDESKWALLPAPER + registry; then to a solid color.
    /// Call from an STA thread.
    /// </summary>
    public static List<MonitorWallpaper> Query(IReadOnlyList<Rectangle> monitors)
    {
        var virt = monitors.Count == 0 ? Rectangle.Empty : monitors.Aggregate(Rectangle.Union);

        var result = new List<MonitorWallpaper>();
        var dw = DesktopWallpaperCom.Create();
        try
        {
            if (dw != null)
            {
                var ids = new List<(string Id, Rectangle Rect)>();
                if (dw.GetMonitorDevicePathCount(out uint n) == 0)
                    for (uint i = 0; i < n; i++)
                    {
                        if (dw.GetMonitorDevicePathAt(i, out var p) != 0) continue;
                        var id = DesktopWallpaperCom.TakeString(p);
                        // Detached monitors stay in the list but have no rectangle.
                        if (id != null && dw.GetMonitorRECT(id, out var r) == 0 && r.Right > r.Left)
                            ids.Add((id, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)));
                    }
                var pos = dw.GetPosition(out var wp) == 0 ? wp : WallpaperPosition.Fill;
                uint bg = dw.GetBackgroundColor(out var cr) == 0 ? ColorRefToRgb(cr) : RegistryBackground();
                bool disabled = dw.GetStatus(out uint status) == 0 && (status & 4) != 0; // DSS_DISABLED_BY_REMOTE_SESSION

                foreach (var mon in monitors)
                {
                    string? path = null;
                    var match = ids.Where(x => x.Rect == mon).Select(x => x.Id).FirstOrDefault()
                             ?? ids.OrderByDescending(x => Overlap(x.Rect, mon)).Where(x => Overlap(x.Rect, mon) > 0).Select(x => x.Id).FirstOrDefault();
                    if (!disabled && match != null && dw.GetWallpaper(match, out var wpPtr) == 0)
                        path = DesktopWallpaperCom.TakeString(wpPtr);
                    if (!disabled && string.IsNullOrEmpty(path) && pos == WallpaperPosition.Span && dw.GetWallpaper(null, out var allPtr) == 0)
                        path = DesktopWallpaperCom.TakeString(allPtr);
                    result.Add(Make(path, pos, bg, mon, virt));
                }
                return result;
            }
        }
        catch { result.Clear(); }
        finally { if (dw != null) Marshal.ReleaseComObject(dw); }

        // Fallback: one wallpaper for every monitor.
        var spiPath = DesktopHost.WallpaperPath;
        var (style, tile) = RegistryStyle();
        var fpos = tile ? WallpaperPosition.Tile : style switch
        {
            0 => WallpaperPosition.Center,
            2 => WallpaperPosition.Stretch,
            6 => WallpaperPosition.Fit,
            22 => WallpaperPosition.Span,
            _ => WallpaperPosition.Fill,
        };
        uint fbg = RegistryBackground();
        foreach (var mon in monitors) result.Add(Make(spiPath, fpos, fbg, mon, virt));
        return result;
    }

    static MonitorWallpaper Make(string? path, WallpaperPosition pos, uint bg, Rectangle mon, Rectangle virt)
    {
        path = ResolveImage(path);
        long stamp = 0;
        if (path != null) try { stamp = File.GetLastWriteTimeUtc(path).Ticks ^ new FileInfo(path).Length; } catch { }
        return new MonitorWallpaper(path, pos, bg, mon, virt, stamp);
    }

    /// <summary>
    /// The image file to read. An empty path means "solid color". A configured file that no longer
    /// exists (deleted original, Spotlight/slideshow asset swapped out) falls back to the copy
    /// Windows keeps of the wallpaper it is actually showing.
    /// </summary>
    static string? ResolveImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (File.Exists(path)) return path;
        var transcoded = TranscodedWallpaperPath;
        return File.Exists(transcoded) ? transcoded : null;
    }

    public static string TranscodedWallpaperPath =>
        System.IO.Path.Combine(ThemesFolder, "TranscodedWallpaper");

    /// <summary>Folder where Windows writes the active wallpaper copy (changes on every switch, incl. slideshow).</summary>
    public static string ThemesFolder =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Themes");

    static long Overlap(Rectangle a, Rectangle b)
    {
        var i = Rectangle.Intersect(a, b);
        return i.IsEmpty ? 0 : (long)i.Width * i.Height;
    }

    static uint ColorRefToRgb(uint colorref) =>
        ((colorref & 0xFF) << 16) | (colorref & 0xFF00) | ((colorref >> 16) & 0xFF);

    static uint RegistryBackground()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
            var parts = (k?.GetValue("Background") as string)?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts is { Length: 3 } && byte.TryParse(parts[0], out var r) && byte.TryParse(parts[1], out var g) && byte.TryParse(parts[2], out var b))
                return ((uint)r << 16) | ((uint)g << 8) | b;
        }
        catch { }
        return 0;
    }

    static (int style, bool tile) RegistryStyle()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            int.TryParse(k?.GetValue("WallpaperStyle") as string, out int style);
            int.TryParse(k?.GetValue("TileWallpaper") as string, out int tile);
            return (style, tile == 1);
        }
        catch { return (10, false); }
    }
}
