using System;
using System.Runtime.InteropServices;
using System.Text;
using Kanso.Native;

namespace Kanso.Shell;

/// <summary>
/// Explorer's file undo/redo stack: the one behind Ctrl+Z on the real desktop and in Explorer windows.
/// It is shared by every process, and our own shell operations (context-menu verbs, SetNameOf, forwarded
/// drops) are recorded on it. We read the "Undo …" / "Redo …" entries from the background menu of the
/// desktop's own shell view (it lives in explorer.exe; its list view being hidden doesn't matter) and
/// invoke them from there. See docs/UNDO.md.
/// </summary>
public static class ExplorerUndo
{
    const uint First = 1, Last = 0x6FFF;

    public readonly record struct Labels(string? Undo, string? Redo);

    static IShellView? _view;
    static IntPtr _viewHwnd;

    /// <summary>The labels of what Explorer would undo and redo now, e.g. "Undo Rename" (null when nothing).</summary>
    public static Labels Query()
    {
        string? undo = null, redo = null;
        WithMenu((cm, menu) =>
        {
            undo = Find(menu, redo: false, out uint _);
            redo = Find(menu, redo: true, out uint _);
            return true;
        });
        return new Labels(undo, redo);
    }

    /// <summary>Runs Explorer's Undo (or Redo). Returns false if there was nothing to run.</summary>
    public static bool Invoke(bool redo, IntPtr hwnd)
    {
        return WithMenu((cm, menu) =>
        {
            if (Find(menu, redo, out uint id) == null) return false;
            Win32.GetCursorPos(out var pt);
            var info = new CMINVOKECOMMANDINFOEX
            {
                cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                fMask = Shell32.CMIC_MASK_UNICODE,
                hwnd = hwnd,
                nShow = Win32.SW_SHOWNORMAL,
                lpVerb = (IntPtr)(id - First),
                lpVerbW = (IntPtr)(id - First),
                ptInvoke = pt,
            };
            return cm.InvokeCommand(ref info) == 0;
        });
    }

    /// <summary>Forgets the cached view (e.g. after Explorer restarted).</summary>
    public static void Reset()
    {
        if (_view != null) try { Marshal.ReleaseComObject(_view); } catch { }
        _view = null;
        _viewHwnd = IntPtr.Zero;
    }

    static bool WithMenu(Func<IContextMenu, IntPtr, bool> f)
    {
        // A cached view goes stale when Explorer restarts: retry once with a fresh one.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            IContextMenu? cm = null;
            IntPtr menu = IntPtr.Zero;
            try
            {
                var view = View();
                if (view == null) return false;
                var iid = Shell32.IID_IContextMenu;
                if (view.GetItemObject(Shell32.SVGIO_BACKGROUND, ref iid, out var ppv) != 0) { Reset(); continue; }
                cm = Shell32.ComFromPtr<IContextMenu>(ppv);
                if (cm == null) return false;
                menu = Win32.CreatePopupMenu();
                // CMF_NOVERBS skips the shell extensions' verbs: ~4 ms instead of ~80 ms, and Undo/Redo stay in.
                if (cm.QueryContextMenu(menu, 0, First, Last, Shell32.CMF_NOVERBS) < 0) { Reset(); continue; }
                return f(cm, menu);
            }
            catch (COMException) { Reset(); }
            catch (InvalidCastException) { Reset(); }
            finally
            {
                if (menu != IntPtr.Zero) Win32.DestroyMenu(menu);
                if (cm != null) try { Marshal.ReleaseComObject(cm); } catch { }
            }
        }
        return false;
    }

    static IShellView? View()
    {
        if (_view != null && Win32.IsWindow(_viewHwnd)) return _view;
        Reset();
        IShellWindows? windows = null;
        object? disp = null;
        try
        {
            windows = (IShellWindows)new ShellWindowsClass();
            object loc = 0; // CSIDL_DESKTOP
            object? root = null;
            disp = windows.FindWindowSW(ref loc, ref root, Shell32.SWC_DESKTOP, out _, Shell32.SWFO_NEEDDISPATCH);
            if (disp is not IComServiceProvider sp) return null;
            var sid = Shell32.SID_STopLevelBrowser;
            var iid = Shell32.IID_IShellBrowser;
            if (sp.QueryService(ref sid, ref iid, out var pb) != 0) return null;
            var browser = Shell32.ComFromPtr<IShellBrowser>(pb);
            if (browser == null) return null;
            try
            {
                if (browser.QueryActiveShellView(out var view) != 0 || view == null) return null;
                view.GetWindow(out _viewHwnd);
                _view = view;
                return view;
            }
            finally { Marshal.ReleaseComObject(browser); }
        }
        catch { return null; }
        finally
        {
            if (disp != null && Marshal.IsComObject(disp)) Marshal.ReleaseComObject(disp);
            if (windows != null) Marshal.ReleaseComObject(windows);
        }
    }

    /// <summary>
    /// Finds the Undo or Redo entry. The shell labels them like "&amp;Undo Rename\tCtrl+Z" / "&amp;Redo Delete\tCtrl+Y";
    /// the text is localized but the accelerator still ends in +Z / +Y, so that is what we match.
    /// </summary>
    static string? Find(IntPtr menu, bool redo, out uint id)
    {
        id = 0;
        int n = Win32.GetMenuItemCount(menu);
        var sb = new StringBuilder(256);
        for (int i = 0; i < n; i++)
        {
            uint itemId = Win32.GetMenuItemID(menu, i);
            if (itemId < First || itemId > Last) continue; // separators and submenus
            sb.Clear();
            if (Win32.GetMenuString(menu, (uint)i, sb, sb.Capacity, Win32.MF_BYPOSITION) <= 0) continue;
            string text = sb.ToString();
            int tab = text.IndexOf('\t');
            if (tab < 0) continue;
            string accel = CleanAccel(text[(tab + 1)..]);
            if (!accel.EndsWith(redo ? "+Y" : "+Z", StringComparison.OrdinalIgnoreCase)) continue;
            id = itemId;
            return text[..tab].Replace("&&", "\0").Replace("&", "").Replace("\0", "&").Trim();
        }
        return null;
    }

    static bool IsBidiControl(char c) =>
        c is '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    static string CleanAccel(string s)
    {
        bool hasBidi = false;
        foreach (char c in s)
        {
            if (IsBidiControl(c)) { hasBidi = true; break; }
        }
        if (!hasBidi) return s.Trim();
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (!IsBidiControl(c)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }
}
