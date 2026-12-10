using System;
using System.Linq;
using System.Threading;
using Kanso.Shell;

namespace Kanso;

/// <summary>
/// The process entry point. It deliberately uses no WPF or WinForms type: the shell-only paths
/// (<c>--watchdog</c>, <c>--restore-icons</c>, CLI) never load the UI stack, and "main" is marked
/// before the WPF assemblies a WPF entry point would have to pull in first.
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!Environment.Is64BitProcess) return 1;
        StartupLog.Mark("main");

        if (args.Length == 2 && args[0] == "--watchdog" && int.TryParse(args[1], out int pid))
            return Watchdog(pid);
        if (args.Contains("--restore-icons"))
        {
            DesktopHost.ShowExplorerIcons();
            return 0;
        }
        if (Cli.IsCliInvocation(args)) return Cli.Run(args);

        var app = new App();
        StartupLog.Mark("app created");
        return app.Run();
    }

    /// <summary>
    /// Runs as a tiny separate process. If Kanso dies for any reason (crash, killed), Explorer's
    /// own desktop icons are brought back so the user is never left with an empty desktop.
    /// </summary>
    static int Watchdog(int pid)
    {
        StartupLog.AppendLog($"watchdog pid={Environment.ProcessId}: {StartupLog.FormatMarks()}");
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            p.WaitForExit();
        }
        catch { }
        Thread.Sleep(1500);
        // A new instance may have started in the meantime; it owns the desktop then.
        bool another = Mutex.TryOpenExisting(App.MutexName, out var m);
        m?.Dispose();
        if (!another) DesktopHost.ShowExplorerIcons();
        return 0;
    }
}
