using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Kanso.Model;
using Kanso.Native;
using Kanso.Shell;

namespace Kanso.Core;

public enum CleanupAction { Report, MoveToPanel, MoveToFolder, Recycle }

public sealed class CleanupScript
{
    /// <summary>Folders to clean. %DESKTOP%, %PUBLICDESKTOP% and environment variables are expanded. Default: the user's desktop.</summary>
    public List<string> Folders { get; set; } = new();
    public bool DryRun { get; set; }
    public bool IncludeHidden { get; set; }
    public List<CleanupStep> Steps { get; set; } = new();
}

public sealed class CleanupStep
{
    public string Name { get; set; } = "";
    /// <summary>"all" (default) or "any".</summary>
    public string Match { get; set; } = "all";
    public List<RuleCondition> Conditions { get; set; } = new();
    public CleanupAction Action { get; set; } = CleanupAction.Report;
    /// <summary>Panel title for MoveToPanel, folder path for MoveToFolder.</summary>
    public string? Target { get; set; }
    /// <summary>Folders are skipped unless this is set (or a Kind condition asks for Folder).</summary>
    public bool IncludeFolders { get; set; }
}

/// <summary>
/// Runs cleanup scripts: each item in the listed folders is handled by the first step whose conditions
/// match it (Report steps only log and let later steps still handle the item).
/// Files are never deleted permanently: Recycle only sends to the Recycle Bin and refuses on drives
/// that have none.
/// </summary>
public static class CleanupRunner
{
    public sealed class Result
    {
        public bool DryRun;
        public int Matched, Done, Failed;
        public List<string> Lines = new();
        public string? LogPath;
        public string Summary => $"{(DryRun ? "[dry run] " : "")}{Matched} item(s) matched, {Done} action(s) {(DryRun ? "would be done" : "done")}, {Failed} failed";
    }

    public static CleanupScript Parse(string json)
    {
        var s = JsonSerializer.Deserialize<CleanupScript>(json, KansoPackage.Json) ?? throw new InvalidDataException("empty script");
        foreach (var st in s.Steps)
        {
            if (st.Match is not ("all" or "any")) throw new InvalidDataException($"step \"{st.Name}\": match must be \"all\" or \"any\"");
            if (st.Action is CleanupAction.MoveToPanel or CleanupAction.MoveToFolder && string.IsNullOrWhiteSpace(st.Target))
                throw new InvalidDataException($"step \"{st.Name}\": {st.Action} needs a \"target\"");
        }
        return s;
    }

    public static string ExpandFolder(string f)
    {
        f = f.Replace("%DESKTOP%", ShellEnumerator.UserDesktopPath, StringComparison.OrdinalIgnoreCase)
             .Replace("%PUBLICDESKTOP%", ShellEnumerator.PublicDesktopPath, StringComparison.OrdinalIgnoreCase);
        return Path.GetFullPath(Environment.ExpandEnvironmentVariables(f));
    }

    /// <param name="moveToPanel">Puts items into the panel with the given title; returns an error or null.</param>
    public static Result Run(CleanupScript script, bool forceDryRun, string logDir, Func<IReadOnlyList<string>, string, string?> moveToPanel)
    {
        var res = new Result { DryRun = script.DryRun || forceDryRun };
        void Log(string line) => res.Lines.Add(line);
        Log($"Kanso cleanup {(res.DryRun ? "(dry run) " : "")}started {DateTime.Now:s}");

        var folders = (script.Folders.Count == 0 ? new List<string> { "%DESKTOP%" } : script.Folders).Select(ExpandFolder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<ShellEntry>();
        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder)) { Log($"! folder not found: {folder}"); res.Failed++; continue; }
            entries.AddRange(ShellEnumerator.EnumerateFolder(folder, script.IncludeHidden).Where(e => e.IsFileSystem && !e.IsVirtual));
        }

        foreach (var step in script.Steps)
        {
            string label = string.IsNullOrWhiteSpace(step.Name) ? step.Action.ToString() : step.Name;
            bool wantsFolders = step.IncludeFolders || step.Conditions.Any(c => c.Field == RuleField.Kind && c.Value.Contains("Folder", StringComparison.OrdinalIgnoreCase));
            var hits = entries.Where(e => !handled.Contains(e.ParsingName) && (wantsFolders || !e.IsFolder) &&
                                          RuleEngine.Matches(step.Conditions, step.Match != "any", e)).ToList();
            Log($"Step \"{label}\" ({step.Action}{(step.Target != null ? " -> " + step.Target : "")}): {hits.Count} match(es)");
            res.Matched += hits.Count;
            if (step.Action == CleanupAction.Report)
            {
                foreach (var e in hits) Log($"  report  {e.ParsingName}  ({(e.IsFolder ? "folder" : e.Size + " bytes")}, modified {e.Modified:s})");
                continue;
            }
            foreach (var e in hits) handled.Add(e.ParsingName);

            switch (step.Action)
            {
                case CleanupAction.MoveToPanel:
                    foreach (var e in hits) Log($"  panel   {e.ParsingName} -> \"{step.Target}\"");
                    if (hits.Count == 0) break;
                    if (res.DryRun) { res.Done += hits.Count; break; }
                    var err = moveToPanel(hits.Select(e => e.ParsingName).ToList(), step.Target!);
                    if (err != null) { Log($"  ! {err}"); res.Failed += hits.Count; }
                    else res.Done += hits.Count;
                    break;

                case CleanupAction.MoveToFolder:
                    string dest = ExpandFolder(step.Target!);
                    foreach (var e in hits)
                    {
                        try
                        {
                            if (string.Equals(Path.GetDirectoryName(e.ParsingName.TrimEnd('\\'))?.TrimEnd('\\'), dest.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                            {
                                Log($"  skip    {e.ParsingName} (already in target folder)");
                                continue;
                            }
                            string to = UniqueTarget(dest, Path.GetFileName(e.ParsingName.TrimEnd('\\')));
                            if (IsSameOrInside(dest, e.ParsingName)) throw new IOException("target folder is inside the item");
                            if (!res.DryRun)
                            {
                                Directory.CreateDirectory(dest);
                                MoveItem(e.ParsingName, to, e.IsFolder);
                            }
                            Log($"  move    {e.ParsingName} -> {to}");
                            res.Done++;
                        }
                        catch (Exception ex) { Log($"  ! move failed for {e.ParsingName}: {ex.Message}"); res.Failed++; }
                    }
                    break;

                case CleanupAction.Recycle:
                    foreach (var e in hits)
                    {
                        try
                        {
                            if (!HasRecycleBin(e.ParsingName)) throw new IOException("the drive has no Recycle Bin; skipped (Kanso never deletes permanently)");
                            if (!res.DryRun) Recycle(e.ParsingName);
                            Log($"  recycle {e.ParsingName}");
                            res.Done++;
                        }
                        catch (Exception ex) { Log($"  ! recycle failed for {e.ParsingName}: {ex.Message}"); res.Failed++; }
                    }
                    break;
            }
        }
        Log(res.Summary);

        try
        {
            Directory.CreateDirectory(logDir);
            res.LogPath = Path.Combine(logDir, $"cleanup-{DateTime.Now:yyyyMMdd-HHmmss}{(res.DryRun ? "-dryrun" : "")}.log");
            File.WriteAllLines(res.LogPath, res.Lines);
        }
        catch { }
        return res;
    }

    static bool IsSameOrInside(string folder, string item)
    {
        string f = Path.GetFullPath(folder).TrimEnd('\\') + "\\", i = Path.GetFullPath(item).TrimEnd('\\') + "\\";
        return f.StartsWith(i, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"name.ext" or, if taken, "name (2).ext", "name (3).ext"...</summary>
    public static string UniqueTarget(string folder, string fileName)
    {
        string path = Path.Combine(folder, fileName);
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        string stem = Path.GetFileNameWithoutExtension(fileName), ext = Path.GetExtension(fileName);
        for (int i = 2; ; i++)
        {
            path = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
    }

    static void MoveItem(string from, string to, bool isFolder)
    {
        if (!isFolder) { File.Move(from, to); return; }
        try { Directory.Move(from, to); }
        catch (IOException) when (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase))
        {
            // Folders cannot be renamed across volumes: let the shell copy + remove them.
            RunSta(() =>
            {
                IFileOperation? op = null;
                IShellItem? srcItem = null;
                IShellItem? destDirItem = null;
                try
                {
                    string destDir = Path.GetDirectoryName(to.TrimEnd('\\')) ?? throw new IOException($"invalid destination path: {to}");
                    Directory.CreateDirectory(destDir);
                    srcItem = CreateShellItem(from);
                    destDirItem = CreateShellItem(destDir);
                    op = (IFileOperation)new FileOperationClass();
                    CheckHr(op.SetOperationFlags(
                        Shell32.FOF_SILENT | Shell32.FOF_NOCONFIRMATION | Shell32.FOF_NOERRORUI | Shell32.FOF_NOCONFIRMMKDIR),
                        "SetOperationFlags");
                    CheckHr(op.MoveItem(srcItem, destDirItem, Path.GetFileName(to.TrimEnd('\\')), IntPtr.Zero), "MoveItem");
                    PerformAndCheck(op);
                }
                finally
                {
                    if (destDirItem != null) Marshal.ReleaseComObject(destDirItem);
                    if (srcItem != null) Marshal.ReleaseComObject(srcItem);
                    if (op != null) Marshal.ReleaseComObject(op);
                }
            });
        }
    }

    static bool HasRecycleBin(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        try { return new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Fixed; }
        catch { return false; }
    }

    static void Recycle(string path) => RunSta(() =>
    {
        IFileOperation? op = null;
        IShellItem? item = null;
        try
        {
            item = CreateShellItem(path);
            op = (IFileOperation)new FileOperationClass();
            // FOF_ALLOWUNDO + FOFX_RECYCLEONDELETE sends to the Recycle Bin and fails rather than
            // permanently deleting if the item cannot be recycled.
            CheckHr(op.SetOperationFlags(
                Shell32.FOF_SILENT | Shell32.FOF_NOCONFIRMATION | Shell32.FOF_NOERRORUI |
                Shell32.FOF_ALLOWUNDO | Shell32.FOFX_RECYCLEONDELETE | Shell32.FOFX_EARLYFAILURE | Shell32.FOFX_ADDUNDORECORD),
                "SetOperationFlags");
            CheckHr(op.DeleteItem(item, IntPtr.Zero), "DeleteItem");
            PerformAndCheck(op);
        }
        finally
        {
            if (item != null) Marshal.ReleaseComObject(item);
            if (op != null) Marshal.ReleaseComObject(op);
        }
    });

    // ---- IFileOperation helpers --------------------------------------------------------------

    static void RunSta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            action();
            return;
        }
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured != null) ExceptionDispatchInfo.Capture(captured).Throw();
    }

    static IShellItem CreateShellItem(string path)
    {
        var iid = Shell32.IID_IShellItem;
        int hr = Shell32.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var ppv);
        if (hr != 0) throw new IOException($"SHCreateItemFromParsingName failed for \"{path}\" (0x{hr:X8})");
        return Shell32.ComFromPtr<IShellItem>(ppv) ?? throw new IOException($"Could not bind shell item for \"{path}\"");
    }

    static void CheckHr(int hr, string action)
    {
        if (hr != 0) throw new IOException($"shell file operation ({action}) failed (0x{hr:X8})");
    }

    static void PerformAndCheck(IFileOperation op)
    {
        CheckHr(op.PerformOperations(), "PerformOperations");
        CheckHr(op.GetAnyOperationsAborted(out bool aborted), "GetAnyOperationsAborted");
        if (aborted) throw new IOException("operation was cancelled");
    }
}
