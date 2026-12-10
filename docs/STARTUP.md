# Startup time: sign-in to the Kanso desktop

Kanso starts at sign-in from a per-user Task Scheduler logon task (`Shell/Autostart.cs`); the Run key
is only a fallback. Everything below is about the time from the moment Windows creates `Kanso.exe` to
the moment the panels and icons are on screen.

## Where the time goes

A cold boot on 2026-12-02 (`startup.log`, before the changes below):

| Mark | Since process start | CPU used so far |
|---|---|---|
| `Main` (first managed code) | **+15.7 s** | 0.1 s |
| App object created | +20.0 s | 0.3 s |
| Settings and layout loaded | +20.6 s | 0.4 s |
| Message window created | +21.7 s | 0.6 s |
| Controller started (desktop painted) | **+24.6 s** | 1.4 s |

Warm starts take about 1 s in total. The pattern is the same every boot: wall time grows by 10-20 s,
CPU time does not. The process is *waiting*, not working.

Two separate waits:

- **Before the first managed instruction** (~16 s). Not the .NET host: the watchdog process, the same
  exe, reaches `Main` in ~80 ms a moment later, and the Task Scheduler did start the process. This is
  Windows-side (cold file reads and/or on-access antivirus scanning of the runtime while sign-in keeps
  the disk busy).
- **After `Main`** (~9 s cold, ~0.9 s warm). This is ours: loading WPF and WinForms, creating the message
  window, launching the watchdog process, enumerating the desktop through the shell, and registering
  autostart (Task Scheduler COM + the C# binder) all happened before the first frame.

## What the code does now

The entry point is `Program.Main` (`Program.cs`), which uses no WPF or WinForms type, so
`Kanso.exe --restore-icons`, `--watchdog` and every CLI command no longer load the UI stack. Only the
normal UI path calls `new App()`.

Anything that is not needed to paint the desktop now runs after the first frame:

| Work | Before | Now |
|---|---|---|
| Explorer's icons hidden | before building surfaces (empty desktop while the shell was enumerated) | at `DispatcherPriority.Loaded`, i.e. after the first frame; the guard timer still hides them 2 s later if that never happens |
| Watchdog process | started in `OnStartup` | after the controller owns the desktop |
| Message window (`--reload`, Explorer restarts) | before the desktop | `Loaded` priority, right after the first frame |
| Tray icon, `SystemEvents` | before the desktop | `ApplicationIdle` |
| Daily snapshot (`AutoBackup`), autostart task, Start Menu shortcut | `OnStartup` | 20 s after the desktop shows (`ScheduleUpkeep`); the autostart setting is read at that point, so a change made in Settings meanwhile is not overwritten |
| Monitor enumeration | `System.Windows.Forms.Screen` (loads WinForms and System.Drawing) | `Native/Monitors.cs` (`EnumDisplayMonitors` + `GetMonitorInfo`) |

`startup.log` records one line per start, plus one when the deferred work finishes:

```
pid=26540 shown +701 ms (launched by powershell.exe(3748), waited 0 ms for Explorer):
main +118 ms (cpu 63), app created +180 ms (cpu 125), on startup +184 ms (cpu 125),
store loaded +247 ms (cpu 188), desktop ready +248 ms (cpu 188), controller started +666 ms (cpu 625)
```

Every mark is milliseconds after *process creation* and the CPU time used so far. A mark that arrives
much later than the previous one, with little CPU time between them, was waiting. `launched by` names the
parent process, which says whether the logon task (`svchost.exe`), Explorer, or a terminal started it.
Warm starts after these changes: 0.70-0.83 s to `controller started`, against ~1.0-1.1 s before.

## What is still open: the wait before `Main`

Nothing in the app can shorten the time before its first instruction. To find out what it is:

1. **One boot with a Defender process exclusion.** As administrator:
   `Add-MpPreference -ExclusionProcess "<full path>\Kanso.exe"`, reboot, then
   `Remove-MpPreference -ExclusionProcess "<full path>\Kanso.exe"`. If `main` drops under 1 s, on-access
   scanning is the cause and the fix is a permanent exclusion or signing the exe - not a code change.
2. **A Process Monitor boot log.** Options ▸ Enable Boot Logging, reboot, then filter on `Kanso.exe` and
   look at the gap between the image/file reads and the first managed work. That separates "the loader was
   blocked" from "the process was not scheduled".
3. **Compare with the next boot's `launched by`**, now in the log, and with `schtasks /query /tn
   "Kanso (<user>)" /v` for the task's last run time. If the parent is not the Task Scheduler, something
   else is starting Kanso earlier and the task is starting a second copy that exits on the mutex.

## Publish shape

`dist` is a framework-dependent single file (about 1.1 MB) with `PublishReadyToRun`, and the .NET
runtime and WPF still come from `C:\Program Files\dotnet`. Which shape is fastest on a cold boot is not
known yet; the three candidates are one command apart, so measure instead of guessing:

```powershell
# A: framework-dependent, single file (current)
dotnet publish src\Kanso\Kanso.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist

# B: framework-dependent, one folder of DLLs (no bundle to map)
dotnet publish src\Kanso\Kanso.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=false -o dist

# C: self-contained, single file (no runtime files read from Program Files)
dotnet publish src\Kanso\Kanso.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist
```

Warm numbers are not a guide here; the cold boot is what matters, so change the shape, reboot, and read
`main` / `app created` / `shown` in `startup.log`.

## What still needs a manual check

These were changed but only verified by a warm start, a screenshot (`--shot`) and the log:

- Icons take over from Explorer without a gap: at sign-in Explorer's icons should stay until Kanso's
  own icons appear, never a blank desktop. On a slow start, Kanso's labels can be visible before the
  icon images arrive.
- The tray icon appears within a second of the desktop and works (it is created at idle now, not before
  the first frame).
- `--reload`, Settings and a second launch still reach the running instance (message window created at
  `Loaded` priority).
- Multi-monitor: layouts must still match their monitor keys (`\\.\DISPLAY1:1920x1080@0,0`); the key comes
  from `EnumDisplayMonitors` now instead of `Screen.AllScreens`, and must be byte-identical.
- The daily snapshot and autostart registration happen 20 s after the desktop, in `startup.log`'s `upkeep`
  line.
