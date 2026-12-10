using System;
using System.Collections.Generic;
using System.Linq;
using Kanso.Model;
using Kanso.Native;

namespace Kanso;

/// <summary>
/// Startup timings. Every mark is relative to the moment Windows created the process and carries the CPU
/// time used so far, so a mark that arrives far later than the one before it - with little CPU time in
/// between - means the process was waiting (disk, antivirus, the shell), not working.
/// </summary>
public static class StartupLog
{
    readonly record struct Milestone(string Name, DateTime AtUtc, TimeSpan Cpu);

    static readonly object Gate = new();
    static readonly List<Milestone> Marks = new();
    static readonly DateTime CreatedUtc = CreationTimeUtc();

    public static void Mark(string name)
    {
        var mark = new Milestone(name, DateTime.UtcNow, CpuTime());
        lock (Gate) Marks.Add(mark);
    }

    /// <summary>Milliseconds from process creation to now.</summary>
    public static double ElapsedMs => (DateTime.UtcNow - CreatedUtc).TotalMilliseconds;

    static string? _launcher;

    /// <summary>
    /// The process that created this one, e.g. "svchost.exe(1234)" for a Task Scheduler logon task or
    /// "explorer.exe(5678)" for something Windows restored. Read once, when the log line is written.
    /// </summary>
    public static string LaunchedBy => _launcher ??= Win32.Launcher((uint)Environment.ProcessId);

    public static string FormatMarks()
    {
        Milestone[] marks;
        lock (Gate) marks = Marks.ToArray();
        return string.Join(", ", marks.Select(m =>
            $"{m.Name} +{(m.AtUtc - CreatedUtc).TotalMilliseconds:0} ms (cpu {m.Cpu.TotalMilliseconds:0})"));
    }

    /// <summary>
    /// startup.log accumulates one line per start, so cold boots can be compared. Written at the end of
    /// startup (and once more when the deferred work is done), never while the desktop is still coming up.
    /// </summary>
    public static void AppendLog(string line)
    {
        Store.AppendLogTo(System.IO.Path.Combine(Store.DefaultDir, "startup.log"), line);
    }

    static DateTime CreationTimeUtc()
    {
        try
        {
            if (Win32.GetProcessTimes(Win32.GetCurrentProcess(), out long creation, out _, out _, out _))
                return DateTime.FromFileTimeUtc(creation);
        }
        catch { }
        return DateTime.UtcNow;
    }

    static TimeSpan CpuTime()
    {
        try
        {
            if (Win32.GetProcessTimes(Win32.GetCurrentProcess(), out _, out _, out long kernel, out long user))
                return TimeSpan.FromTicks(kernel + user);
        }
        catch { }
        return TimeSpan.Zero;
    }
}
