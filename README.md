# Kanso

An open-source desktop organizer for Windows 10/11.
It's written in C# / .NET 9 / WPF and uses the native Windows shell for menus, drag and drop, and file operations.

## Build, test, and run

```powershell
# build and run unit tests
dotnet build Kanso.sln
dotnet test Kanso.sln

# run (debug)
dotnet run --project src\Kanso

# or publish a single exe into .\dist
dotnet publish src\Kanso\Kanso.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist
.\dist\Kanso.exe
```

You need the .NET 9 Desktop Runtime. On first start Kanso adds itself to the Start Menu, so after that you can launch it from Windows search. Exit from the tray icon or from the desktop right-click menu (**Kanso ▸ Exit Kanso**).
If you ever need Windows' own desktop icons back by hand, run `Kanso.exe --restore-icons`. `Kanso.exe --help` lists the other command-line options.

## Features

| | |
|---|---|
| **Panels** | Right-click and drag on the desktop to draw a panel. Icons inside the rectangle move into it. Move a panel by its title, resize it from any edge, and it snaps to screen edges and other panels (hold Alt to turn snapping off). The contents scroll when they don't fit. |
| **Desktop** | Replaces Explorer's icon layer. Supports selection, marquee select, Ctrl/Shift click, F2 rename, Del / Shift+Del, Ctrl+C/X/V, Ctrl+A, Enter, Alt+Enter and F5. Ctrl+Z / Ctrl+Y (or Ctrl+Shift+Z) undo and redo, in order, both file operations (through Explorer's own undo, so they also cover what you did in Explorer windows) and layout changes such as moving icons and panels, resizing, combining tabs, roll-up and colors. The right-click menu shows what will be undone. You get the real Explorer context menus, including "New ▸", and View/Sort by. |
| **Drag & drop** | Drag between panels, the desktop and Explorer windows. You can drop onto folders, programs, the Recycle Bin and zip files. External drops go through Explorer, so you get its copy/move rules and conflict dialogs. |
| **Roll-up** | Double-click a title to collapse the panel to its title bar. Hovering opens it, or clicking if you choose that in Settings. |
| **Quick-hide** | Double-click empty desktop to hide icons and panels. Individual panels can stay visible. |
| **Folder portals** | A panel that mirrors any folder, including network and cloud folders. Double-click a folder to browse into it, use ‹ to go back, and Ctrl+double-click to open it in Explorer. |
| **Tabs** | Drop a panel's title onto another panel's title to combine them into tabs. Drag a tab out to split it off. Each tab can be an items tab or a portal. |
| **Rules** | Sort new desktop items into panels by name, extension, kind, shortcut target or age. Quick per-panel rules are in the panel menu. "Sort desktop now" applies them to the icons already there. |
| **Style** | Blur or acrylic behind panels (a frosted view of the wallpaper, matched to each monitor's wallpaper and fit mode), with the panel color as a tint. Blur strength and acrylic grain are adjustable. Per-panel color, transparency, background effect and icon size. Global defaults for title, corners and label shadow. |
| **Icon tint / Auto-fade icons** | Tint all icons with a fixed color or one taken from the wallpaper. Auto-fade dims icons until you point at them. |
| **Desktop pages** | Each monitor can have several pages of panels and icons (desktop right-click ▸ **Pages**). Switch by resting the cursor against the left/right screen edge, which also works while dragging icons or a panel so you can carry them to another page. You can also use Ctrl+PageUp / Ctrl+PageDown or the dots at the bottom of the screen. Removing a page moves its contents to the previous page. Pages and edge switching can be turned off in Settings. |
| **Layouts** | A separate layout is kept for each monitor setup, so docking and undocking restore the right one. Automatic daily snapshots, manual snapshots, and import/export of `.kanso` files. |
| **Locking** | Lock the whole layout so panels and loose icons can't be moved, resized, created, removed, merged or split. Lock the contents of one panel or of all panels: nothing is dragged in or out, renamed, deleted or cut, and opening items still works. Locked panels show a small padlock. |
| **Administration** | Read-only policy under `HKLM`/`HKCU\SOFTWARE\Policies\Kanso`: central configuration from a share at logon (`ConfigPath`, `ConfigName`, `ReapplyConfigAtLogon`), enforced locks, hiding Settings/Exit, forced autostart. Settings ▸ Administration shows the policy in effect. See [docs/ADMIN.md](docs/ADMIN.md). |
| **Templated deployments** | One `.kanso` package can hold several named configurations ("Developers", "Sales"…), chosen by name or by rules on user name, computer name or AD group. Single-layout packages still work. |
| **Command line & scripting** | `--import`, `--export`, `--lock`/`--unlock`, `--sort-now`, `--snapshot`, `--restore-snapshot`, `--reload` and `--cleanup <script.json>` for automated desktop cleanup (move to a panel or folder, send to the Recycle Bin, report, with dry run). Commands go to the running Kanso or work on the data files. See [docs/SCRIPTING.md](docs/SCRIPTING.md). |
| **Safety** | Files are never moved or hidden. Explorer's icon view is only hidden while Kanso runs, and a watchdog process brings it back if Kanso crashes or is killed. |

Data lives in `%APPDATA%\Kanso`. For portable mode, create a `data` folder next to the exe.

## Documentation

- [Administrator guide](docs/ADMIN.md) — locking, policy settings, central configurations, and multi-configuration packages
- [Command line & scripting](docs/SCRIPTING.md) — CLI options and desktop cleanup scripts
- [Startup performance](docs/STARTUP.md) — startup phases and publish shapes
- [Undo / redo](docs/UNDO.md) — unified undo/redo timeline with Explorer undo and layout history

## Contributing

Contributions are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md) for guidelines, clean-room policy, and build/test notes.

## Support

Kanso is free and open source. If you find it useful, you can optionally support development on [Ko-fi](https://ko-fi.com/N3V429Y80A):

[![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/N3V429Y80A)

## License

Licensed under the **GNU General Public License v3.0 (GPL-3.0-or-later)** — see [LICENSE](LICENSE).
