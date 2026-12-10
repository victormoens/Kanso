using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Kanso.Core;
using Kanso.Model;
using Kanso.Native;
using Kanso.Shell;
using Kanso.UI;
using Forms = System.Windows.Forms;

namespace Kanso;

public sealed class App : Application
{
    internal const string MutexName = @"Local\Kanso.Desktop.Instance";
    const string MessageWindowTitle = "Kanso.MessageWindow";
    static readonly int WM_TASKBARCREATED = Win32.RegisterWindowMessage("TaskbarCreated");
    static readonly int WM_KANSO_SHOW = Win32.RegisterWindowMessage("Kanso.ShowSettings");

    Mutex? _mutex;
    Store _store = null!;
    Policy _policy = Policy.Empty;
    DesktopController _c = null!;
    HwndSource? _msgWindow;
    Forms.NotifyIcon? _tray;
    SettingsWindow? _settings;
    DispatcherTimer? _displayDebounce;
    Win32.WinEventDelegate? _winEventProc;
    IntPtr _winEventHook;
    EventHandler? _displayHandler;
    SessionSwitchEventHandler? _sessionHandler;
    bool _stopped;
    DateTime _desktopWaitStart;
    TimeSpan _desktopWait;
    double _startupMs;

    public App()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        StartupLog.Mark("on startup");
        base.OnStartup(e);
        _mutex = new Mutex(true, MutexName, out bool created);
        if (!created)
        {
            IntPtr other = Win32.FindWindow(null, MessageWindowTitle);
            if (other != IntPtr.Zero) Win32.PostMessage(other, WM_KANSO_SHOW, IntPtr.Zero, IntPtr.Zero);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            ex.Handled = true;
            Store.AppendLogTo(System.IO.Path.Combine(_store?.Dir ?? ".", "errors.log"), ex.Exception.ToString());
        };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => DesktopHost.ShowExplorerIcons();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DesktopHost.ShowExplorerIcons();
        SessionEnding += (_, _) => StopAll();

        _store = new Store();
        _store.Load();
        StartupLog.Mark("store loaded");

        // Administrator policy is applied before any UI exists: the central configuration first (it may
        // replace settings and layout), then the values that override the user's settings.
        _policy = Policy.Load();
        if (_policy.Any) _store.AppendLog("deployment.log", "policy: " + string.Join(", ", _policy.Describe().Where(d => d.Source.Length > 0).Select(d => $"{d.Name}={d.Value} [{d.Source}]")));
        try { Deployment.ApplyAtStartup(_store, _policy); } catch { }
        if (_policy.ForceStartWithWindows is { } forced) _store.Settings.StartWithWindows = forced;

        WhenDesktopReady(() => StartDesktop(e.Args));
    }

    /// <summary>
    /// The logon task can start Kanso before Explorer has created the desktop. Waits (up to a minute)
    /// for the desktop icon list view, so it is there to hide and attach to.
    /// </summary>
    void WhenDesktopReady(Action start)
    {
        if (DesktopHost.FindIconListView() != IntPtr.Zero) { start(); return; }
        var deadline = DateTime.Now.AddSeconds(60);
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        t.Tick += (_, _) =>
        {
            if (DesktopHost.FindIconListView() == IntPtr.Zero && DateTime.Now < deadline) return;
            t.Stop();
            _desktopWait = DateTime.Now - _desktopWaitStart;
            start();
        };
        _desktopWaitStart = DateTime.Now;
        t.Start();
    }

    void StartDesktop(string[] args)
    {
        StartupLog.Mark("desktop ready");
        _c = new DesktopController(_store) { Policy = _policy };
        _c.SettingsRequested += ShowSettings;
        _c.ExitRequested += () => { if (_policy.DisableExit) return; StopAll(); Shutdown(); };
        _c.Start();
        StartupLog.Mark("controller started");

        // The watchdog only matters once our windows own the desktop; starting a second process earlier
        // only competes for the disk, and reading the same runtime again, at the worst moment.
        StartWatchdog();

        // The message window, the tray and the system-event subscriptions are not
        // needed to paint the desktop: their WPF/WinForms/COM startup cost goes after the first frame
        // instead of before it.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_stopped) return;
            CreateMessageWindow();
            StartupLog.Mark("message window");
        });
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (_stopped) return;
            CreateTray();
            _displayHandler = (_, _) => Dispatcher.BeginInvoke(DebounceDisplayChange);
            _sessionHandler = (_, ev) => { if (ev.Reason == SessionSwitchReason.SessionUnlock) Dispatcher.BeginInvoke(_c.OnExplorerRestarted); };
            SystemEvents.DisplaySettingsChanged += _displayHandler;
            SystemEvents.SessionSwitch += _sessionHandler;
            StartupLog.Mark("tray");
        });

        // Win+D / "Show desktop": make sure our surfaces come back above the desktop window.
        _winEventProc = OnForegroundChanged;
        _winEventHook = Win32.SetWinEventHook(Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc, 0, 0, Win32.WINEVENT_OUTOFCONTEXT);

        ScheduleUpkeep();
        _startupMs = StartupLog.ElapsedMs;
        WriteDiagnostics();
        StartupLog.AppendLog($"pid={Environment.ProcessId} shown +{_startupMs:0} ms (launched by {StartupLog.LaunchedBy}, waited {_desktopWait.TotalMilliseconds:0} ms for Explorer): {StartupLog.FormatMarks()}");
        int shot = Array.IndexOf(args, "--shot");
        if (shot >= 0 && shot + 1 < args.Length) RenderShotsLater(args[shot + 1]);
    }

    /// <summary>
    /// Work that the desktop does not need: the daily snapshot, and registering autostart and the Start
    /// Menu shortcut (which loads COM, the C# binder and the Task Scheduler). Runs a while after the
    /// first frame, so it never competes with the cold start, and not at all if the app exits first.
    /// </summary>
    void ScheduleUpkeep()
    {
        DispatcherTimer? t = null;
        t = new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.Background, (_, _) =>
        {
            t!.Stop();
            try { _store.AutoBackup(); } catch { }
            // Read it now, not at startup: the user may have changed it in Settings meanwhile.
            bool startWithWindows = _store.Settings.StartWithWindows;
            Task.Run(() =>
            {
                try { ApplyStartup(startWithWindows); EnsureStartMenuShortcut(); } catch { }
                StartupLog.Mark("upkeep");
                StartupLog.AppendLog($"pid={Environment.ProcessId} upkeep +{StartupLog.ElapsedMs:0} ms: {StartupLog.FormatMarks()}");
            });
        }, Dispatcher);
        t.Start();
    }

    void WriteDiagnostics()
    {
        try
        {
            var lines = new System.Collections.Generic.List<string>
            {
                $"{DateTime.Now:s} start: desktop shown {_startupMs:0} ms after process start (waited {_desktopWait.TotalMilliseconds:0} ms for Explorer's desktop)",
                $"Progman={DesktopHost.Progman} DefView={DesktopHost.FindDefView()} ListView={DesktopHost.FindIconListView()} ExplorerIconsVisible={DesktopHost.ExplorerIconsVisible}",
            };
            lines.Add("phases: " + StartupLog.FormatMarks());
            foreach (var s in _c.Surfaces)
                lines.Add($"Surface {s.MonitorId} hwnd={s.Hwnd} owner={Win32.GetWindowLongPtr(s.Hwnd, Win32.GWLP_HWNDPARENT)} scale={s.Scale} size={s.Root.ActualWidth}x{s.Root.ActualHeight} cols={s.Cols} rows={s.Rows} icons={s.AllIconViews.Count()} panels={s.PanelViews.Count()}");
            System.IO.File.WriteAllLines(System.IO.Path.Combine(_store.Dir, "diag.log"), lines);
        }
        catch { }
    }

    /// <summary>Debug aid: renders every surface to a PNG (used to verify drawing without touching the screen).</summary>
    void RenderShotsLater(string dir)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            WriteDiagnostics();
            foreach (var s in _c.Surfaces)
            {
                try
                {
                    var root = s.Root;
                    int w = (int)Math.Max(1, root.ActualWidth), h = (int)Math.Max(1, root.ActualHeight);
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    var bg = new System.Windows.Media.DrawingVisual();
                    using (var dc = bg.RenderOpen()) dc.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(40, 70, 100)), null, new Rect(0, 0, w, h));
                    rtb.Render(bg);
                    rtb.Render(root);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    using var fs = System.IO.File.Create(System.IO.Path.Combine(dir, $"surface-{s.MonitorId.Trim('\\', '.')}.png"));
                    enc.Save(fs);
                }
                catch (Exception ex) { System.IO.File.AppendAllText(System.IO.Path.Combine(_store.Dir, "diag.log"), ex + "\n"); }
            }
        };
        t.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StopAll();
        base.OnExit(e);
    }

    void StopAll()
    {
        if (_stopped) return;
        _stopped = true;
        if (_c == null)
        {
            try { _mutex?.Dispose(); _mutex = null; } catch { }
            return;
        }
        if (_displayHandler != null)
        {
            try { SystemEvents.DisplaySettingsChanged -= _displayHandler; } catch { }
            _displayHandler = null;
        }
        if (_sessionHandler != null)
        {
            try { SystemEvents.SessionSwitch -= _sessionHandler; } catch { }
            _sessionHandler = null;
        }
        _displayDebounce?.Stop();
        try { if (_winEventHook != IntPtr.Zero) Win32.UnhookWinEvent(_winEventHook); } catch { }
        try { _c.Stop(); } catch { }
        try { _store.SaveSettings(); } catch { }
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Icon?.Dispose();
            _tray.Dispose();
            _tray = null;
        }
        try { _msgWindow?.Dispose(); _msgWindow = null; } catch { }
        DesktopHost.ShowExplorerIcons();
        try { _mutex?.Dispose(); _mutex = null; } catch { }
    }

    static void StartWatchdog()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, $"--watchdog {Environment.ProcessId}") { UseShellExecute = false, CreateNoWindow = true });
        }
        catch { }
    }

    void OnForegroundChanged(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_c == null || hwnd == IntPtr.Zero) return;
        string cls = Win32.ClassName(hwnd);
        if (cls is "WorkerW" or "Progman")
        {
            foreach (var s in _c.Surfaces)
            {
                if (!s.IsVisible) s.Show();
                Win32.ShowWindow(s.Hwnd, Win32.SW_SHOWNA);
            }
        }
    }

    void DebounceDisplayChange()
    {
        if (_stopped) return;
        _displayDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(1200), DispatcherPriority.Background, (_, _) =>
        {
            _displayDebounce!.Stop();
            if (!_stopped) _c.OnDisplayChanged();
        }, Dispatcher);
        _displayDebounce.Stop();
        _displayDebounce.Start();
    }

    // ---- Hidden message window: Explorer restarts, wallpaper changes, CLI, settings ----------

    void CreateMessageWindow()
    {
        var p = new HwndSourceParameters(MessageWindowTitle) { Width = 0, Height = 0, PositionX = -10000, PositionY = -10000, WindowStyle = unchecked((int)0x80000000) /* WS_POPUP */ };
        _msgWindow = new HwndSource(p);
        _msgWindow.AddHook(MessageHook);
    }

    IntPtr MessageHook(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (_c == null) return IntPtr.Zero; // still waiting for Explorer's desktop
        if (msg == WM_TASKBARCREATED) _c.OnExplorerRestarted();
        else if (msg == WM_KANSO_SHOW) ShowSettings();
        else if (msg == 0x004A /* WM_COPYDATA: command line from another Kanso process */)
        {
            if (_c is not { } c) return IntPtr.Zero; // still starting up
            var r = Cli.HandleCopyData(l, new LiveHost(c));
            if (r != null) { handled = true; return r.Value; }
        }
        else if (msg == Win32.WM_SETTINGCHANGE && w.ToInt32() == 0x0014 /* SPI_SETDESKWALLPAPER */) _c.OnWallpaperChanged();
        return IntPtr.Zero;
    }

    // ---- Tray ----------------------------------------------------------------------------

    void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Hide / show desktop icons", null, (_, _) => _c.ToggleQuickHide());
        menu.Items.Add("Sort desktop icons into panels now", null, (_, _) =>
        {
            int n = _c.ApplyRulesNow();
            _tray?.ShowBalloonTip(2500, "Kanso", n == 0 ? "No icons matched your rules." : $"Moved {n} icon(s) into panels.", Forms.ToolTipIcon.Info);
        });
        menu.Items.Add("Take layout snapshot", null, (_, _) => { _store.TakeSnapshot("manual"); _tray?.ShowBalloonTip(2000, "Kanso", "Snapshot saved.", Forms.ToolTipIcon.Info); });
        var lockItem = new Forms.ToolStripMenuItem("Lock layout") { Enabled = !_c.LayoutLockEnforced };
        lockItem.Click += (_, _) => _c.SetLayoutLock(!_c.Settings.LockLayout);
        menu.Opening += (_, _) => lockItem.Checked = _c.LayoutLocked;
        menu.Items.Add(lockItem);
        if (!_policy.DisableSettings || !_policy.DisableExit) menu.Items.Add(new Forms.ToolStripSeparator());
        if (!_policy.DisableSettings) menu.Items.Add("Settings…", null, (_, _) => ShowSettings());
        if (!_policy.DisableExit) menu.Items.Add("Exit", null, (_, _) => { StopAll(); Shutdown(); });

        _tray = new Forms.NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "Kanso — desktop organizer",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowSettings(); };
    }

    /// <summary>Loads the embedded application icon for the system tray (falling back to a drawn tile icon).</summary>
    static Icon MakeIcon()
    {
        try
        {
            using var s = typeof(App).Assembly.GetManifestResourceStream("Kanso.kanso.ico");
            if (s != null) return new Icon(s, Forms.SystemInformation.SmallIconSize);
        }
        catch { }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = new GraphicsPath();
            var r = new RectangleF(2, 4, 28, 24);
            float d = 8;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            using (var fill = new SolidBrush(System.Drawing.Color.FromArgb(230, 40, 110, 200))) g.FillPath(fill, path);
            using (var pen = new Pen(System.Drawing.Color.White, 1.5f)) g.DrawPath(pen, path);
            using var tile = new SolidBrush(System.Drawing.Color.White);
            g.FillRectangle(tile, 7, 9, 7, 7); g.FillRectangle(tile, 18, 9, 7, 7);
            g.FillRectangle(tile, 7, 19, 7, 5); g.FillRectangle(tile, 18, 19, 7, 5);
        }
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally { Win32.DestroyIcon(hIcon); }
    }

    // ---- Settings ------------------------------------------------------------------------

    void ShowSettings()
    {
        if (_policy.DisableSettings) return;
        if (_settings != null) { _settings.Activate(); return; }
        _settings = new SettingsWindow(_c);
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    public static void ApplyStartup(bool enabled) => Autostart.Apply(enabled);

    /// <summary>
    /// Puts a Kanso shortcut in the user's Start Menu so Windows search finds it. An existing shortcut
    /// is only replaced when its target is gone, so running a debug build doesn't steal it from the installed exe.
    /// </summary>
    static void EnsureStartMenuShortcut()
    {
        try
        {
            if (Environment.ProcessPath is not { } exe) return;
            string lnk = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Kanso.lnk");
            if (System.IO.File.Exists(lnk) && ShellEnumerator.GetShortcutTarget(lnk) is { Length: > 0 } t && System.IO.File.Exists(t)) return;
            ShellEnumerator.CreateShortcut(lnk, exe, "Desktop organizer with panels, folder portals, tabs and rules");
        }
        catch { }
    }
}
