using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Kanso.Native;
using ComIDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Kanso.Shell;

/// <summary>One of our own entries in a native popup menu.</summary>
public sealed class MenuSpec
{
    public string Text = "";
    public Action? OnClick;
    public bool Checked, Disabled, Separator;
    public List<MenuSpec>? Children;

    public static MenuSpec Sep => new() { Separator = true };
    public static MenuSpec Item(string text, Action onClick, bool isChecked = false, bool disabled = false)
        => new() { Text = text, OnClick = onClick, Checked = isChecked, Disabled = disabled };
    public static MenuSpec Sub(string text, params MenuSpec[] children) => new() { Text = text, Children = children.ToList() };
}

/// <summary>Items that share one parent folder, bound for COM calls.</summary>
sealed class BoundItems : IDisposable
{
    public IShellFolder Parent = null!;
    public IntPtr[] Children = Array.Empty<IntPtr>();
    readonly List<IntPtr> _absolute = new();

    public static BoundItems? Bind(IEnumerable<string> parsingNames)
    {
        var names = parsingNames as IReadOnlyList<string> ?? parsingNames.ToList();
        if (names.Count == 0) return null;
        if (!HasSingleParentKey(names) && IsAllDesktopItems(names))
            return BindDesktop(names);

        var b = new BoundItems();
        string? parentKey = null;
        var children = new List<IntPtr>();
        foreach (var name in names)
        {
            if (Shell32.SHParseDisplayName(name, IntPtr.Zero, out var abs, 0, out _) != 0) continue;
            var iid = Shell32.IID_IShellFolder;
            if (Shell32.SHBindToParent(abs, ref iid, out var ppv, out var last) != 0) { Shell32.ILFree(abs); continue; }
            var folder = Shell32.ComFromPtr<IShellFolder>(ppv)!;
            string key = ParentKey(name);
            if (parentKey == null)
            {
                parentKey = key;
                b.Parent = folder;
            }
            else
            {
                Marshal.ReleaseComObject(folder);
                // Context menus need a common parent: items from another folder are left out.
                if (!string.Equals(key, parentKey, StringComparison.OrdinalIgnoreCase)) { Shell32.ILFree(abs); continue; }
            }
            b._absolute.Add(abs);
            children.Add(last);
        }
        if (parentKey == null) return null;
        b.Children = children.ToArray();
        return b;
    }

    static bool HasSingleParentKey(IReadOnlyList<string> names)
    {
        string first = ParentKey(names[0]);
        for (int i = 1; i < names.Count; i++)
            if (!string.Equals(ParentKey(names[i]), first, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    static bool IsAllDesktopItems(IReadOnlyList<string> names)
    {
        string user = ShellEnumerator.UserDesktopPath.TrimEnd('\\');
        string pub = ShellEnumerator.PublicDesktopPath.TrimEnd('\\');
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (name.StartsWith("::", StringComparison.Ordinal)) continue;
            string trimmed = name.TrimEnd('\\');
            if (!string.IsNullOrEmpty(profile) && string.Equals(trimmed, profile, StringComparison.OrdinalIgnoreCase)) continue;
            string? dir = Path.GetDirectoryName(trimmed);
            if (dir != null &&
                ((!string.IsNullOrEmpty(user) && string.Equals(dir, user, StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrEmpty(pub) && string.Equals(dir, pub, StringComparison.OrdinalIgnoreCase))))
                continue;
            return false;
        }
        return true;
    }

    static BoundItems? BindDesktop(IReadOnlyList<string> names)
    {
        if (Shell32.SHGetDesktopFolder(out var desktop) != 0 || desktop == null) return null;
        bool keepDesktop = false;
        var byIndex = new IntPtr[names.Count];
        try
        {
            uint flags = Shell32.SHCONTF_FOLDERS | Shell32.SHCONTF_NONFOLDERS | Shell32.SHCONTF_INCLUDEHIDDEN;
            if (desktop.EnumObjects(IntPtr.Zero, flags, out var en) != 0 || en == null) return null;
            var wanted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < names.Count; i++)
                wanted.TryAdd(names[i].TrimEnd('\\'), i);
            int remaining = wanted.Count;
            try
            {
                while (remaining > 0 && en.Next(1, out var child, out var fetched) == 0 && fetched == 1)
                {
                    bool kept = false;
                    try
                    {
                        string? parsing = ShellEnumerator.GetName(desktop, child, Shell32.SHGDN_FORPARSING);
                        if (parsing != null && wanted.TryGetValue(parsing.TrimEnd('\\'), out int idx) && byIndex[idx] == IntPtr.Zero)
                        {
                            byIndex[idx] = child;
                            kept = true;
                            remaining--;
                        }
                    }
                    catch { }
                    finally
                    {
                        if (!kept) Win32.CoTaskMemFree(child);
                    }
                }
            }
            finally { Marshal.ReleaseComObject(en); }

            var b = new BoundItems();
            var children = new List<IntPtr>();
            for (int i = 0; i < byIndex.Length; i++)
            {
                if (byIndex[i] != IntPtr.Zero)
                {
                    b._absolute.Add(byIndex[i]);
                    children.Add(byIndex[i]);
                    byIndex[i] = IntPtr.Zero;
                }
            }
            if (children.Count == 0) return null;
            b.Parent = desktop;
            b.Children = children.ToArray();
            keepDesktop = true;
            return b;
        }
        finally
        {
            if (!keepDesktop)
            {
                foreach (var p in byIndex)
                    if (p != IntPtr.Zero) Win32.CoTaskMemFree(p);
                Marshal.ReleaseComObject(desktop);
            }
        }
    }

    static string ParentKey(string parsingName)
    {
        if (parsingName.StartsWith("::")) return "::desktop";
        int i = parsingName.TrimEnd('\\').LastIndexOf('\\');
        return i > 0 ? parsingName[..i] : parsingName;
    }

    public void Dispose()
    {
        foreach (var p in _absolute) Shell32.ILFree(p);
        _absolute.Clear();
        if (Parent != null) Marshal.ReleaseComObject(Parent);
    }
}

public static class ShellActions
{
    const uint ShellFirst = 1, ShellLast = 0x6FFF, OwnFirst = 0x7000;

    /// <summary>The context menu currently being tracked; the owner window forwards menu messages to it.</summary>
    public static object? ActiveMenu;

    public static bool HandleMenuMessage(int msg, IntPtr w, IntPtr l, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (ActiveMenu == null) return false;
        if (msg != Win32.WM_INITMENUPOPUP && msg != Win32.WM_DRAWITEM && msg != Win32.WM_MEASUREITEM && msg != Win32.WM_MENUCHAR)
            return false;
        try
        {
            if (ActiveMenu is IContextMenu3 cm3) { cm3.HandleMenuMsg2(msg, w, l, out result); return true; }
            if (ActiveMenu is IContextMenu2 cm2) { cm2.HandleMenuMsg(msg, w, l); return true; }
        }
        catch { }
        return false;
    }

    /// <summary>Shows the Explorer context menu for items. Returns the verb invoked (or our own handled verb).</summary>
    /// <summary>Shell verbs that change what a folder holds; removed from menus of contents-locked panels.</summary>
    public static readonly IReadOnlySet<string> ContentChangingVerbs =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "delete", "cut", "rename", "paste", "pastelink", "moveto" };

    /// <returns>The canonical verb of the shell command that was invoked ("" when unknown), or null if none was.</returns>
    public static string? ShowItemMenu(IntPtr hwnd, IReadOnlyList<string> items, POINT screen, IEnumerable<MenuSpec>? extras,
                                       Action? onRename, bool extended, IReadOnlySet<string>? hiddenVerbs = null)
    {
        using var bound = BoundItems.Bind(items);
        if (bound == null) return null;
        var iid = Shell32.IID_IContextMenu;
        if (bound.Parent.GetUIObjectOf(hwnd, (uint)bound.Children.Length, bound.Children, ref iid, IntPtr.Zero, out var ppv) != 0) return null;
        var cm = Shell32.ComFromPtr<IContextMenu>(ppv)!;
        uint flags = Shell32.CMF_NORMAL | Shell32.CMF_EXPLORE | (onRename != null ? Shell32.CMF_CANRENAME : 0) |
                     (extended ? Shell32.CMF_EXTENDEDVERBS : 0);
        string? invoked = null;
        Track(hwnd, cm, screen, flags, extras, prependExtras: false, (id) =>
        {
            string? verb = GetVerb(cm, id);
            if (verb != null && hiddenVerbs != null && hiddenVerbs.Contains(verb)) return;
            invoked = verb ?? "";
            if (verb == "rename" && onRename != null) { onRename(); return; }
            Invoke(cm, hwnd, id, null, screen);
        }, hiddenVerbs: hiddenVerbs);
        return invoked;
    }

    /// <summary>Shows the background menu of a folder (desktop when folder == null), with our own items on top.</summary>
    /// <returns>The canonical verb of the shell command that was invoked ("" when unknown), or null if none was.</returns>
    public static string? ShowBackgroundMenu(IntPtr hwnd, string? folder, POINT screen, IEnumerable<MenuSpec> top, IEnumerable<MenuSpec>? bottom)
    {
        IShellFolder? sf = null;
        string? invoked = null;
        try
        {
            if (folder == null) Shell32.SHGetDesktopFolder(out sf);
            else sf = ShellEnumerator.BindFolder(folder);
            IContextMenu? cm = null;
            if (sf != null)
            {
                var iid = Shell32.IID_IContextMenu;
                if (sf.CreateViewObject(hwnd, ref iid, out var ppv) == 0) cm = Shell32.ComFromPtr<IContextMenu>(ppv);
            }
            var topList = top.ToList();
            var all = new List<MenuSpec>(topList);
            if (bottom != null) { var b = bottom.ToList(); if (b.Count > 0) { all.Add(MenuSpec.Sep); all.AddRange(b); } }
            Track(hwnd, cm, screen, Shell32.CMF_NORMAL, all, prependExtras: true, id =>
                  {
                      invoked = GetVerb(cm!, id) ?? "";
                      Invoke(cm!, hwnd, id, null, screen);
                  },
                  bottomSplit: topList.Count);
            return invoked;
        }
        finally { if (sf != null) Marshal.ReleaseComObject(sf); }
    }

    /// <summary>Shows a menu made only of our own items.</summary>
    public static void ShowOwnMenu(IntPtr hwnd, POINT screen, IEnumerable<MenuSpec> items)
        => Track(hwnd, null, screen, 0, items, true, _ => { });

    static void Track(IntPtr hwnd, IContextMenu? cm, POINT screen, uint flags, IEnumerable<MenuSpec>? extras, bool prependExtras,
                      Action<uint> invokeShell, int bottomSplit = -1, IReadOnlySet<string>? hiddenVerbs = null)
    {
        IntPtr menu = IntPtr.Zero;
        try
        {
            menu = Win32.CreatePopupMenu();
            var actions = new Dictionary<uint, Action>();
            uint nextId = OwnFirst;
            var list = extras?.ToList() ?? new List<MenuSpec>();
            List<MenuSpec> head = list, tail = new();
            if (bottomSplit >= 0 && bottomSplit < list.Count) { head = list.Take(bottomSplit).ToList(); tail = list.Skip(bottomSplit).ToList(); }

            if (prependExtras) Append(menu, head, actions, ref nextId);
            if (cm != null)
            {
                uint index = (uint)Win32.GetMenuItemCount(menu);
                if (prependExtras && head.Count > 0) { Win32.InsertMenu(menu, index, Win32.MF_BYPOSITION | Win32.MF_SEPARATOR, UIntPtr.Zero, null); index++; }
                cm.QueryContextMenu(menu, index, ShellFirst, ShellLast, flags);
                if (hiddenVerbs != null) RemoveVerbs(menu, cm, hiddenVerbs);
            }
            if (!prependExtras && head.Count > 0)
            {
                Win32.InsertMenu(menu, 0xFFFFFFFF, Win32.MF_BYPOSITION | Win32.MF_SEPARATOR, UIntPtr.Zero, null);
                Append(menu, head, actions, ref nextId);
            }
            if (tail.Any(x => !x.Separator))
            {
                if (Win32.GetMenuItemCount(menu) > 0)
                    Win32.InsertMenu(menu, 0xFFFFFFFF, Win32.MF_BYPOSITION | Win32.MF_SEPARATOR, UIntPtr.Zero, null);
                Append(menu, tail, actions, ref nextId);
            }

            ActiveMenu = cm;
            Win32.SetForegroundWindow(hwnd);
            int cmd = Win32.TrackPopupMenuEx(menu, Win32.TPM_RETURNCMD | Win32.TPM_RIGHTBUTTON, screen.X, screen.Y, hwnd, IntPtr.Zero);
            ActiveMenu = null;
            if (cmd == 0) return;
            if (cmd >= OwnFirst) { if (actions.TryGetValue((uint)cmd, out var a)) a(); }
            else if (cm != null) invokeShell((uint)cmd - ShellFirst);
        }
        finally
        {
            ActiveMenu = null;
            if (menu != IntPtr.Zero) Win32.DestroyMenu(menu);
            if (cm != null) Marshal.ReleaseComObject(cm);
        }
    }

    /// <summary>Deletes top-level shell items with the given canonical verbs (and separators left doubled).</summary>
    static void RemoveVerbs(IntPtr menu, IContextMenu cm, IReadOnlySet<string> verbs)
    {
        for (int i = Win32.GetMenuItemCount(menu) - 1; i >= 0; i--)
        {
            uint id = Win32.GetMenuItemID(menu, i);
            if (id == 0xFFFFFFFF || id < ShellFirst || id > ShellLast) continue;
            var verb = GetVerb(cm, id - ShellFirst);
            if (verb != null && verbs.Contains(verb)) Win32.DeleteMenu(menu, (uint)i, Win32.MF_BYPOSITION);
        }
        // Tidy separators: no leading, trailing or doubled ones.
        bool prevSep = true;
        for (int i = 0; i < Win32.GetMenuItemCount(menu); i++)
        {
            bool sep = Win32.GetMenuItemID(menu, i) == 0 && Win32.GetSubMenu(menu, i) == IntPtr.Zero;
            if (sep && prevSep) { Win32.DeleteMenu(menu, (uint)i, Win32.MF_BYPOSITION); i--; continue; }
            prevSep = sep;
        }
        int last = Win32.GetMenuItemCount(menu) - 1;
        if (last >= 0 && Win32.GetMenuItemID(menu, last) == 0 && Win32.GetSubMenu(menu, last) == IntPtr.Zero) Win32.DeleteMenu(menu, (uint)last, Win32.MF_BYPOSITION);
    }

    static void Append(IntPtr menu, List<MenuSpec> items, Dictionary<uint, Action> actions, ref uint nextId)
    {
        // Trim leading/trailing/double separators.
        bool hasAny = false;
        bool pendingSep = false;
        foreach (var it in items)
        {
            if (it.Separator)
            {
                if (hasAny) pendingSep = true;
                continue;
            }
            if (pendingSep)
            {
                Win32.InsertMenu(menu, 0xFFFFFFFF, Win32.MF_BYPOSITION | Win32.MF_SEPARATOR, UIntPtr.Zero, null);
                pendingSep = false;
            }
            if (it.Children != null)
            {
                IntPtr sub = Win32.CreatePopupMenu();
                Append(sub, it.Children, actions, ref nextId);
                Win32.InsertMenu(menu, 0xFFFFFFFF, Win32.MF_BYPOSITION | Win32.MF_POPUP | (it.Disabled ? Win32.MF_GRAYED : 0), (UIntPtr)(ulong)sub, it.Text);
            }
            else
            {
                uint id = nextId++;
                if (it.OnClick != null) actions[id] = it.OnClick;
                uint f = Win32.MF_STRING | (it.Checked ? Win32.MF_CHECKED : 0) | (it.Disabled ? Win32.MF_GRAYED : 0);
                Win32.InsertMenu(menu, 0xFFFFFFFF, Win32.MF_BYPOSITION | f, (UIntPtr)id, it.Text);
            }
            hasAny = true;
        }
    }

    static string? GetVerb(IContextMenu cm, uint offset)
    {
        IntPtr buf = Marshal.AllocHGlobal(512 * 2);
        try
        {
            if (cm.GetCommandString((UIntPtr)offset, Shell32.GCS_VERBW, IntPtr.Zero, buf, 512) != 0) return null;
            return Marshal.PtrToStringUni(buf);
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    static bool Invoke(IContextMenu cm, IntPtr hwnd, uint offset, string? verb, POINT pt, bool shift = false)
    {
        var info = new CMINVOKECOMMANDINFOEX
        {
            cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
            fMask = Shell32.CMIC_MASK_UNICODE | Shell32.CMIC_MASK_PTINVOKE | (shift ? Shell32.CMIC_MASK_SHIFT_DOWN : 0),
            hwnd = hwnd,
            nShow = Win32.SW_SHOWNORMAL,
            ptInvoke = pt,
        };
        IntPtr a = IntPtr.Zero, w = IntPtr.Zero;
        try
        {
            if (verb != null)
            {
                a = Marshal.StringToHGlobalAnsi(verb);
                w = Marshal.StringToHGlobalUni(verb);
                info.lpVerb = a; info.lpVerbW = w;
            }
            else
            {
                info.lpVerb = (IntPtr)offset; info.lpVerbW = (IntPtr)offset;
            }
            return cm.InvokeCommand(ref info) >= 0;
        }
        finally
        {
            if (a != IntPtr.Zero) Marshal.FreeHGlobal(a);
            if (w != IntPtr.Zero) Marshal.FreeHGlobal(w);
        }
    }

    /// <summary>Invokes a canonical verb (copy, cut, delete, properties, open...) on items.</summary>
    public static bool InvokeVerb(IntPtr hwnd, IReadOnlyList<string> items, string verb, bool shift = false)
    {
        if (items.Count == 0) return false;
        using var bound = BoundItems.Bind(items);
        if (bound == null) return false;
        var iid = Shell32.IID_IContextMenu;
        if (bound.Parent.GetUIObjectOf(hwnd, (uint)bound.Children.Length, bound.Children, ref iid, IntPtr.Zero, out var ppv) != 0) return false;
        var cm = Shell32.ComFromPtr<IContextMenu>(ppv)!;
        IntPtr menu = Win32.CreatePopupMenu();
        try
        {
            cm.QueryContextMenu(menu, 0, ShellFirst, ShellLast, Shell32.CMF_NORMAL | (shift ? Shell32.CMF_EXTENDEDVERBS : 0));
            Win32.GetCursorPos(out var pt);
            return Invoke(cm, hwnd, 0, verb, pt, shift);
        }
        catch { return false; }
        finally { Win32.DestroyMenu(menu); Marshal.ReleaseComObject(cm); }
    }

    /// <summary>Invokes a verb on a folder background (e.g. "paste", "NewFolder").</summary>
    public static bool InvokeBackgroundVerb(IntPtr hwnd, string? folder, string verb)
    {
        IShellFolder? sf = null;
        try
        {
            if (folder == null) Shell32.SHGetDesktopFolder(out sf);
            else sf = ShellEnumerator.BindFolder(folder);
            if (sf == null) return false;
            var iid = Shell32.IID_IContextMenu;
            if (sf.CreateViewObject(hwnd, ref iid, out var ppv) != 0) return false;
            var cm = Shell32.ComFromPtr<IContextMenu>(ppv)!;
            IntPtr menu = Win32.CreatePopupMenu();
            try
            {
                cm.QueryContextMenu(menu, 0, ShellFirst, ShellLast, Shell32.CMF_NORMAL);
                Win32.GetCursorPos(out var pt);
                return Invoke(cm, hwnd, 0, verb, pt);
            }
            finally { Win32.DestroyMenu(menu); Marshal.ReleaseComObject(cm); }
        }
        catch { return false; }
        finally { if (sf != null) Marshal.ReleaseComObject(sf); }
    }

    public static void Open(IntPtr hwnd, string parsingName)
    {
        if (Shell32.SHParseDisplayName(parsingName, IntPtr.Zero, out var pidl, 0, out _) != 0) return;
        try
        {
            var sei = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = Shell32.SEE_MASK_INVOKEIDLIST,
                hwnd = hwnd,
                lpIDList = pidl,
                nShow = Win32.SW_SHOWNORMAL,
            };
            Shell32.ShellExecuteEx(ref sei);
        }
        finally { Shell32.ILFree(pidl); }
    }

    public static void OpenPath(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    public static string? GetEditName(string parsingName)
    {
        using var bound = BoundItems.Bind(new[] { parsingName });
        if (bound == null || bound.Children.Length == 0) return null;
        return ShellEnumerator.GetName(bound.Parent, bound.Children[0], Shell32.SHGDN_INFOLDER | Shell32.SHGDN_FOREDITING);
    }

    /// <summary>Renames an item the way Explorer's in-place editor does. Returns the new parsing name.</summary>
    public static string? Rename(IntPtr hwnd, string parsingName, string newName)
    {
        using var bound = BoundItems.Bind(new[] { parsingName });
        if (bound == null || bound.Children.Length == 0) return null;
        int hr = bound.Parent.SetNameOf(hwnd, bound.Children[0], newName, Shell32.SHGDN_INFOLDER | Shell32.SHGDN_FOREDITING, out var newPidl);
        if (hr != 0 || newPidl == IntPtr.Zero) return null;
        try { return ShellEnumerator.GetName(bound.Parent, newPidl, Shell32.SHGDN_FORPARSING); }
        finally { Win32.CoTaskMemFree(newPidl); }
    }

    public static ComIDataObject? GetDataObject(IntPtr hwnd, IReadOnlyList<string> items)
    {
        using var bound = BoundItems.Bind(items);
        if (bound == null) return null;
        var iid = Shell32.IID_IDataObject;
        if (bound.Parent.GetUIObjectOf(hwnd, (uint)bound.Children.Length, bound.Children, ref iid, IntPtr.Zero, out var ppv) != 0) return null;
        return Shell32.ComFromPtr<ComIDataObject>(ppv);
    }

    /// <summary>Starts a shell drag (with drag image) for items. Blocks until the drop completes.</summary>
    public static uint DoDragDrop(IntPtr hwnd, IReadOnlyList<string> items)
    {
        var data = GetDataObject(hwnd, items);
        if (data == null) return 0;
        try
        {
            // DROPEFFECT_COPY | MOVE | LINK
            Shell32.SHDoDragDrop(hwnd, data, IntPtr.Zero, 1 | 2 | 4, out var effect);
            return effect;
        }
        finally { Marshal.ReleaseComObject(data); }
    }

    /// <summary>Gets the drop target of a folder background (null = user desktop folder).</summary>
    public static IOleDropTarget? GetFolderDropTarget(IntPtr hwnd, string folderPath)
    {
        var sf = ShellEnumerator.BindFolder(folderPath);
        if (sf == null) return null;
        try
        {
            var iid = Shell32.IID_IDropTarget;
            if (sf.CreateViewObject(hwnd, ref iid, out var ppv) != 0) return null;
            return Shell32.ComFromPtr<IOleDropTarget>(ppv);
        }
        finally { Marshal.ReleaseComObject(sf); }
    }

    /// <summary>Gets the drop target of an item (folder, recycle bin, program, zip...).</summary>
    public static IOleDropTarget? GetItemDropTarget(IntPtr hwnd, string parsingName)
    {
        using var bound = BoundItems.Bind(new[] { parsingName });
        if (bound == null || bound.Children.Length == 0) return null;
        var iid = Shell32.IID_IDropTarget;
        if (bound.Parent.GetUIObjectOf(hwnd, 1, bound.Children, ref iid, IntPtr.Zero, out var ppv) != 0) return null;
        return Shell32.ComFromPtr<IOleDropTarget>(ppv);
    }
}
