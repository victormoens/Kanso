using System;
using System.Collections.Generic;
using Rectangle = System.Drawing.Rectangle;

namespace Kanso.Native;

/// <summary>One monitor's geometry in physical pixels, as the display APIs report it.</summary>
public readonly record struct MonitorInfo(string DeviceName, Rectangle Bounds, Rectangle WorkingArea, bool Primary);

/// <summary>
/// Monitor enumeration through EnumDisplayMonitors. System.Windows.Forms.Screen would do the same,
/// but asking it loads WinForms and System.Drawing process-wide, which is avoidable work on the way
/// to the first frame.
/// </summary>
public static class Monitors
{
    public static List<MonitorInfo> All()
    {
        var list = new List<MonitorInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string NextFallback()
        {
            for (int n = 1; ; n++)
            {
                string candidate = $"\\\\.\\DISPLAY{n}";
                if (seen.Add(candidate)) return candidate;
            }
        }
        try
        {
            Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var mi = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
                if (Win32.GetMonitorInfo(hMonitor, ref mi))
                {
                    string name = !string.IsNullOrWhiteSpace(mi.szDevice) && seen.Add(mi.szDevice)
                        ? mi.szDevice
                        : NextFallback();
                    list.Add(new MonitorInfo(name, ToRectangle(mi.rcMonitor), ToRectangle(mi.rcWork),
                        (mi.dwFlags & Win32.MONITORINFOF_PRIMARY) != 0));
                }
                else
                {
                    // The monitor query failed but the rectangle is still valid: use it as a plain screen.
                    list.Add(new MonitorInfo(NextFallback(), ToRectangle(rect), ToRectangle(rect), list.Count == 0));
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        if (list.Count == 0) list.Add(PrimaryFallback());
        return list;
    }

    const string FallbackName = @"\\.\DISPLAY1";

    /// <summary>Enumerating failed entirely (remote session, driver trouble): use the primary screen metrics.</summary>
    static MonitorInfo PrimaryFallback()
    {
        var bounds = new Rectangle(0, 0, Math.Max(1024, Win32.GetSystemMetrics(Win32.SM_CXSCREEN)),
            Math.Max(768, Win32.GetSystemMetrics(Win32.SM_CYSCREEN)));
        var work = bounds;
        try
        {
            if (Win32.SystemParametersInfoRect(Win32.SPI_GETWORKAREA, 0, out var r, 0))
                work = ToRectangle(r);
        }
        catch { }
        return new MonitorInfo(FallbackName, bounds, work, true);
    }

    static Rectangle ToRectangle(RECT r) => Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
}
