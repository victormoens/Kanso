using System;
using Kanso.Native;

namespace Kanso.Shell;

/// <summary>Finds Explorer's desktop windows and hides/shows its own icon list view.</summary>
public static class DesktopHost
{
    public static IntPtr Progman => Win32.FindWindow("Progman", null);

    /// <summary>SHELLDLL_DefView lives under Progman, or under a WorkerW after wallpaper slideshow / 24H2 changes.</summary>
    public static IntPtr FindDefView()
    {
        IntPtr progman = Progman;
        IntPtr defView = Win32.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView != IntPtr.Zero) return defView;

        IntPtr found = IntPtr.Zero;
        Win32.EnumWindows((hwnd, _) =>
        {
            if (Win32.ClassName(hwnd) is not ("WorkerW" or "Progman")) return true;
            IntPtr dv = Win32.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero) { found = dv; return false; }
            return true;
        }, IntPtr.Zero);
        if (found != IntPtr.Zero) return found;

        // Windows 11 24H2+: WorkerW can be a child of Progman.
        IntPtr worker = IntPtr.Zero;
        while ((worker = Win32.FindWindowEx(progman, worker, "WorkerW", null)) != IntPtr.Zero)
        {
            IntPtr dv = Win32.FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (dv != IntPtr.Zero) return dv;
        }
        return IntPtr.Zero;
    }

    public static IntPtr FindIconListView()
    {
        IntPtr dv = FindDefView();
        return dv == IntPtr.Zero ? IntPtr.Zero : Win32.FindWindowEx(dv, IntPtr.Zero, "SysListView32", null);
    }

    /// <summary>
    /// Hides Explorer's icon list view. This is not persisted by Explorer, so an Explorer restart
    /// (or our watchdog) brings the icons back - nothing is changed in the user's settings or files.
    /// </summary>
    public static bool HideExplorerIcons()
    {
        IntPtr lv = FindIconListView();
        if (lv == IntPtr.Zero) return false;
        if (Win32.IsWindowVisible(lv)) Win32.ShowWindow(lv, Win32.SW_HIDE);
        return true;
    }

    public static void ShowExplorerIcons()
    {
        IntPtr lv = FindIconListView();
        if (lv != IntPtr.Zero && !Win32.IsWindowVisible(lv)) Win32.ShowWindow(lv, Win32.SW_SHOWNA);
    }

    public static bool ExplorerIconsVisible
    {
        get { IntPtr lv = FindIconListView(); return lv != IntPtr.Zero && Win32.IsWindowVisible(lv); }
    }

    /// <summary>Path of the current wallpaper image (may be the transcoded copy).</summary>
    public static string? WallpaperPath
    {
        get
        {
            var sb = new System.Text.StringBuilder(1024);
            return Win32.SystemParametersInfo(0x0073 /* SPI_GETDESKWALLPAPER */, (uint)sb.Capacity, sb, 0) ? sb.ToString() : null;
        }
    }
}
