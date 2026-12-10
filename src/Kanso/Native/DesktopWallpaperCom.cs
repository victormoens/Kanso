using System;
using System.Runtime.InteropServices;

namespace Kanso.Native;

/// <summary>DESKTOP_WALLPAPER_POSITION (shobjidl_core.h).</summary>
public enum WallpaperPosition { Center = 0, Tile = 1, Stretch = 2, Fit = 3, Fill = 4, Span = 5 }

/// <summary>
/// IDesktopWallpaper (Windows 8+). Only the getters are used by Kanso; the setters are declared
/// solely to keep the vtable layout right and are never called.
/// </summary>
[ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IDesktopWallpaper
{
    [PreserveSig] int SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
    [PreserveSig] int GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId, out IntPtr wallpaper);
    [PreserveSig] int GetMonitorDevicePathAt(uint index, out IntPtr monitorId);
    [PreserveSig] int GetMonitorDevicePathCount(out uint count);
    [PreserveSig] int GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorId, out RECT rect);
    [PreserveSig] int SetBackgroundColor(uint color);
    [PreserveSig] int GetBackgroundColor(out uint color);
    [PreserveSig] int SetPosition(WallpaperPosition position);
    [PreserveSig] int GetPosition(out WallpaperPosition position);
    [PreserveSig] int SetSlideshow(IntPtr items);
    [PreserveSig] int GetSlideshow(out IntPtr items);
    [PreserveSig] int SetSlideshowOptions(uint options, uint tick);
    [PreserveSig] int GetSlideshowOptions(out uint options, out uint tick);
    [PreserveSig] int AdvanceSlideshow([MarshalAs(UnmanagedType.LPWStr)] string? monitorId, int direction);
    [PreserveSig] int GetStatus(out uint state);
    [PreserveSig] int Enable([MarshalAs(UnmanagedType.Bool)] bool enable);
}

public static class DesktopWallpaperCom
{
    public static readonly Guid CLSID_DesktopWallpaper = new("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD");

    /// <summary>Creates the shell's wallpaper object, or null when unavailable.</summary>
    public static IDesktopWallpaper? Create()
    {
        try
        {
            var t = Type.GetTypeFromCLSID(CLSID_DesktopWallpaper, throwOnError: false);
            return t == null ? null : Activator.CreateInstance(t) as IDesktopWallpaper;
        }
        catch { return null; }
    }

    /// <summary>Reads a CoTaskMem string returned by the interface and frees it.</summary>
    public static string? TakeString(IntPtr p)
    {
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }
}
