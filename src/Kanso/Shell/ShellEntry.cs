using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Kanso.Native;

namespace Kanso.Shell;

/// <summary>A snapshot of one item in a shell folder (the desktop or a portal folder).</summary>
public sealed class ShellEntry
{
    public required string ParsingName { get; init; }
    public required string DisplayName { get; init; }
    public bool IsFolder { get; init; }
    public bool IsFileSystem { get; init; }
    public bool IsLink { get; init; }
    public bool CanRename { get; init; }
    public bool IsDropTarget { get; init; }
    public DateTime Modified { get; init; }
    public long Size { get; init; }

    public bool IsVirtual => ParsingName.StartsWith("::", StringComparison.Ordinal);
    public string Extension => IsFileSystem && !IsFolder ? Path.GetExtension(ParsingName).ToLowerInvariant() : "";
    public string FileName => IsFileSystem ? Path.GetFileName(ParsingName) : DisplayName;

    public override string ToString() => DisplayName;
}

public static class ShellEnumerator
{
    /// <summary>Enumerates the merged desktop (user + public desktop + enabled system icons).</summary>
    public static List<ShellEntry> EnumerateDesktop(bool includeHidden)
    {
        Shell32.SHGetDesktopFolder(out var desktop);
        try
        {
            var list = Enumerate(desktop, includeHidden, isRoot: true);
            // The desktop namespace also contains delegate folders (Documents, Downloads, OneDrive, phone
            // links...) that Explorer never draws on the desktop. Keep what the real desktop shows:
            // enabled system icons plus the contents of the user and public Desktop folders.
            string user = UserDesktopPath.TrimEnd('\\'), pub = PublicDesktopPath.TrimEnd('\\');
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
            list.RemoveAll(e =>
            {
                if (e.IsVirtual) return !SystemIconVisible(e.ParsingName);
                if (string.Equals(e.ParsingName.TrimEnd('\\'), profile, StringComparison.OrdinalIgnoreCase))
                    return !SystemIconVisible("::" + UsersFilesGuid);
                string? parent = Path.GetDirectoryName(e.ParsingName);
                return !(string.Equals(parent, user, StringComparison.OrdinalIgnoreCase) || string.Equals(parent, pub, StringComparison.OrdinalIgnoreCase));
            });
            return list;
        }
        finally { Marshal.ReleaseComObject(desktop); }
    }

    /// <summary>Enumerates any folder by parsing name (file system path, UNC path or shell path).</summary>
    public static List<ShellEntry> EnumerateFolder(string parsingName, bool includeHidden)
    {
        var folder = BindFolder(parsingName);
        if (folder == null) return new List<ShellEntry>();
        try { return Enumerate(folder, includeHidden, isRoot: false); }
        finally { Marshal.ReleaseComObject(folder); }
    }

    public static IShellFolder? BindFolder(string parsingName)
    {
        if (Shell32.SHParseDisplayName(parsingName, IntPtr.Zero, out var pidl, 0, out _) != 0) return null;
        try
        {
            Shell32.SHGetDesktopFolder(out var desktop);
            try
            {
                var iid = Shell32.IID_IShellFolder;
                if (desktop.BindToObject(pidl, IntPtr.Zero, ref iid, out var ppv) != 0) return null;
                return Shell32.ComFromPtr<IShellFolder>(ppv);
            }
            finally { Marshal.ReleaseComObject(desktop); }
        }
        finally { Shell32.ILFree(pidl); }
    }

    static List<ShellEntry> Enumerate(IShellFolder folder, bool includeHidden, bool isRoot)
    {
        var result = new List<ShellEntry>();
        uint flags = Shell32.SHCONTF_FOLDERS | Shell32.SHCONTF_NONFOLDERS;
        if (includeHidden) flags |= Shell32.SHCONTF_INCLUDEHIDDEN;
        if (folder.EnumObjects(IntPtr.Zero, flags, out var en) != 0 || en == null) return result;
        try
        {
            while (en.Next(1, out var child, out var fetched) == 0 && fetched == 1)
            {
                try
                {
                    var entry = MakeEntry(folder, child, isRoot);
                    if (entry != null) result.Add(entry);
                }
                catch { /* skip broken items */ }
                finally { Win32.CoTaskMemFree(child); }
            }
        }
        finally { Marshal.ReleaseComObject(en); }
        return result;
    }

    static ShellEntry? MakeEntry(IShellFolder folder, IntPtr child, bool isRoot)
    {
        string? parsing = GetName(folder, child, Shell32.SHGDN_FORPARSING);
        if (string.IsNullOrEmpty(parsing)) return null;
        string display = GetName(folder, child, isRoot ? Shell32.SHGDN_NORMAL : Shell32.SHGDN_INFOLDER) ?? parsing;

        uint attrs = Shell32.SFGAO_FOLDER | Shell32.SFGAO_FILESYSTEM | Shell32.SFGAO_LINK | Shell32.SFGAO_CANRENAME |
                     Shell32.SFGAO_STREAM | Shell32.SFGAO_DROPTARGET;
        folder.GetAttributesOf(1, new[] { child }, ref attrs);

        bool fs = (attrs & Shell32.SFGAO_FILESYSTEM) != 0 && !parsing.StartsWith("::");
        // zip files report FOLDER|STREAM; treat them as files.
        bool isFolder = (attrs & Shell32.SFGAO_FOLDER) != 0 && (attrs & Shell32.SFGAO_STREAM) == 0;
        DateTime modified = DateTime.MinValue;
        long size = 0;
        if (fs)
        {
            try
            {
                if (isFolder) modified = Directory.GetLastWriteTime(parsing);
                else
                {
                    var fi = new FileInfo(parsing);
                    if (fi.Exists) { modified = fi.LastWriteTime; size = fi.Length; }
                }
            }
            catch { }
        }

        return new ShellEntry
        {
            ParsingName = parsing,
            DisplayName = display,
            IsFolder = isFolder,
            IsFileSystem = fs,
            IsLink = (attrs & Shell32.SFGAO_LINK) != 0,
            CanRename = (attrs & Shell32.SFGAO_CANRENAME) != 0,
            IsDropTarget = (attrs & Shell32.SFGAO_DROPTARGET) != 0,
            Modified = modified,
            Size = size,
        };
    }

    public static string? GetName(IShellFolder folder, IntPtr pidl, uint flags)
    {
        if (folder.GetDisplayNameOf(pidl, flags, out var sr) != 0) return null;
        var sb = new StringBuilder(1024);
        return Shell32.StrRetToBuf(ref sr, pidl, sb, (uint)sb.Capacity) == 0 ? sb.ToString() : null;
    }

    const string UsersFilesGuid = "{59031a47-3f72-44a7-89c5-5595fe6b30ee}";

    static readonly Dictionary<string, bool> DefaultSystemIcons = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{645FF040-5081-101B-9F08-00AA002F954E}"] = true,   // Recycle Bin
        ["{20D04FE0-3AEA-1069-A2D8-08002B30309D}"] = false,  // This PC
        ["{59031a47-3f72-44a7-89c5-5595fe6b30ee}"] = false,  // User files
        ["{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}"] = false,  // Network
        ["{5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0}"] = false,  // Control Panel
    };

    /// <summary>Respects "Desktop icon settings" (HideDesktopIcons) for system items like This PC.</summary>
    static bool SystemIconVisible(string parsingName)
    {
        string guid = parsingName.TrimStart(':');
        int slash = guid.IndexOf('\\');
        if (slash >= 0) guid = guid[..slash];
        bool def = DefaultSystemIcons.TryGetValue(guid, out var d) && d;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel");
            if (key?.GetValue(guid) is int v) return v == 0;
        }
        catch { }
        return def;
    }

    public static string UserDesktopPath => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public static string PublicDesktopPath => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

    public static string? GetShortcutTarget(string lnkPath)
    {
        try
        {
            var link = (IShellLinkW)new ShellLinkClass();
            try
            {
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(lnkPath, 0);
                var sb = new StringBuilder(1024);
                link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                return sb.ToString();
            }
            finally { Marshal.ReleaseComObject(link); }
        }
        catch { return null; }
    }

    public static void CreateShortcut(string lnkPath, string target, string description)
    {
        var link = (IShellLinkW)new ShellLinkClass();
        try
        {
            link.SetPath(target);
            link.SetWorkingDirectory(System.IO.Path.GetDirectoryName(target) ?? "");
            link.SetDescription(description);
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(lnkPath, true);
        }
        finally { Marshal.ReleaseComObject(link); }
    }
}
