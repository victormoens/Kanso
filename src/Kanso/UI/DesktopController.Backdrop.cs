using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using Kanso.Model;
using Kanso.Shell;

namespace Kanso.UI;

/// <summary>Blurred-wallpaper backdrops for panels: one per monitor, rebuilt only when something changes.</summary>
public sealed partial class DesktopController
{
    int _backdropGen;
    FileSystemWatcher? _wallpaperWatcher;
    DispatcherTimer? _wallpaperDebounce;

    bool BackdropWanted =>
        Settings.PanelEffect != BackgroundEffect.None ||
        Layout.Panels.Any(f => f.Effect is BackgroundEffect.Blur or BackgroundEffect.Acrylic);

    /// <summary>
    /// Makes sure every surface has a backdrop matching the current wallpaper, monitor and blur settings.
    /// Queries and blurs on a background thread; a no-op (apart from a cheap COM query) when nothing changed.
    /// </summary>
    public void UpdateBackdrops(bool force = false)
    {
        if (_stopped) return;
        if (!BackdropWanted)
        {
            _backdropGen++;
            foreach (var s in Surfaces) s.SetBackdrop(null);
            return;
        }
        var jobs = Surfaces.Where(s => s.Hwnd != IntPtr.Zero)
            .Select(s => (Surface: s, Bounds: s.Screen.Bounds, s.Scale, Existing: s.Backdrop)).ToList();
        if (jobs.Count == 0) return;
        double radius = Math.Clamp(Settings.BlurRadius, 2, 120);
        int gen = ++_backdropGen;

        RunSta(() =>
        {
            var walls = Wallpaper.Query(jobs.Select(j => j.Bounds).ToList());
            var built = new WallpaperBackdrop?[jobs.Count];
            for (int i = 0; i < jobs.Count; i++)
            {
                if (_stopped || gen != _backdropGen) return built; // superseded
                var j = jobs[i];
                var key = WallpaperBackdrop.MakeKey(walls[i], radius, j.Scale);
                if (!force && j.Existing?.Key == key) { built[i] = j.Existing; continue; }
                try { built[i] = WallpaperBackdrop.Build(walls[i], radius, j.Scale); }
                catch { built[i] = null; }
            }
            return built;
        }).ContinueWith(t =>
        {
            if (_stopped || t.IsFaulted || gen != _backdropGen) return;
            for (int i = 0; i < jobs.Count; i++)
                if (Surfaces.Contains(jobs[i].Surface)) jobs[i].Surface.SetBackdrop(t.Result[i]);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>
    /// Windows rewrites its copy of the active wallpaper on every change (also slideshow and Spotlight
    /// rotations, which do not always broadcast WM_SETTINGCHANGE). Watch it as a cheap change signal.
    /// </summary>
    void WatchWallpaper()
    {
        try
        {
            var dir = Wallpaper.ThemesFolder;
            if (!Directory.Exists(dir)) return;
            var w = new FileSystemWatcher(dir) { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
            FileSystemEventHandler h = (_, _) => { if (!_stopped) _ui.BeginInvoke(WallpaperFilesChanged); };
            w.Changed += h; w.Created += h;
            w.Renamed += (_, _) => { if (!_stopped) _ui.BeginInvoke(WallpaperFilesChanged); };
            w.EnableRaisingEvents = true;
            _wallpaperWatcher = w;
        }
        catch { }
    }

    void WallpaperFilesChanged()
    {
        if (_stopped) return;
        _wallpaperDebounce ??= new DispatcherTimer(TimeSpan.FromMilliseconds(1500), DispatcherPriority.Background, (_, _) =>
        {
            _wallpaperDebounce!.Stop();
            if (_stopped) return;
            OnWallpaperChanged();
        }, _ui);
        _wallpaperDebounce.Stop();
        _wallpaperDebounce.Start();
    }

    void StopWallpaperWatch()
    {
        _wallpaperDebounce?.Stop();
        _wallpaperWatcher?.Dispose();
        _wallpaperWatcher = null;
    }
}
