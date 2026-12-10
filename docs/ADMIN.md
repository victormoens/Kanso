# Kanso for administrators

This page covers locking, policy settings, central configurations and multi-configuration packages.
For the command line and cleanup scripts, see [SCRIPTING.md](SCRIPTING.md).

## Locks

| Lock | What it prevents | Where to set it |
|---|---|---|
| **Lock layout** (global) | Moving, resizing, creating, removing, merging and splitting panels. Renaming panel titles, adding or closing tabs. Repositioning loose desktop icons (dragging, *Sort by*, *Auto arrange*). | Desktop menu **Kanso ▸ Lock layout**, tray menu, Settings ▸ Administration, `Kanso.exe --lock layout`, policy `LockLayout` |
| **Lock position and size** (one panel) | Moving, resizing, merging and splitting that panel. | Panel menu |
| **Lock contents** (global or one panel) | Dragging items into or out of the panel (including drops onto folders inside it), renaming, deleting, cutting (Del, F2, Ctrl+X) and pasting (Ctrl+V) into it, *Move out of panel*, *Change folder…* on portals, quick sort rules. Double-click to open, Copy, Properties and the rest of the context menu still work. | Panel menu **Lock contents**, desktop menu **Kanso ▸ Lock contents of all panels**, Settings ▸ Administration, `Kanso.exe --lock contents`, policy `LockContents` |

Locked panels steadily display a small padlock in their title bar, with a hover tooltip showing which lock applies.

On items in a contents-locked panel, the Explorer context menu is still shown, but with the
*Delete*, *Cut*, *Rename*, *Paste* and *Move to* commands removed (and Kanso's own *Move out of panel*).
Shell extensions that move or delete files under their own command names can't be detected. If you need
a hard guarantee, use NTFS permissions on the Desktop folder as well.

Rules set up in Settings still sort new desktop items into locked panels. Rules are part of the
configuration, not something the user does by hand. Cleanup scripts also bypass the locks.

## Policy

Kanso reads policy values (read-only) from

```
HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Kanso
HKEY_CURRENT_USER\SOFTWARE\Policies\Kanso
```

Each value is resolved on its own. A value under **HKLM always wins** over the same value under HKCU,
and a value that is absent from both leaves the user's own setting in charge. Policy is read once at startup,
before any panel is shown. Restart Kanso (or sign out and in) after changing it. Settings ▸ Administration
and `Kanso.exe --policy` show the values in effect and where each one came from.

| Value | Type | Meaning |
|---|---|---|
| `ConfigPath` | REG_SZ / REG_EXPAND_SZ | A `.kanso` file or a folder (local or UNC, environment variables allowed) with the central configuration to load at startup. For a folder, Kanso uses it as an *unpacked* package if it holds `manifest.json` or `layout.json`. Otherwise it looks for `<ConfigName>.kanso`, then `Kanso.kanso`, then the most recently changed `*.kanso` in it. |
| `ConfigName` | REG_SZ | Which configuration of a multi-configuration package to use. When it is not set, the package's selection rules decide (see below). Also used by `--import` when no `--config` is given. |
| `ReapplyConfigAtLogon` | DWORD | `1`: apply the central configuration at every start, discarding local changes. `0` or absent: apply it on first run, when the source path or `ConfigName` changes, or when the central file is newer than the copy applied last time. |
| `LockLayout` | DWORD | `1` enforces the layout lock; `0` enforces *unlocked*. Either way the user can't change it. |
| `LockContents` | DWORD | `1` locks the contents of all panels; `0` enforces *unlocked* for the global switch. Per-panel locks still work. |
| `DisableSettings` | DWORD | `1` hides every way to open Settings: tray, desktop and panel menus, the "Edit rules…" item, and starting Kanso a second time. |
| `DisableExit` | DWORD | `1` removes *Exit* from the tray and desktop menus. Kanso still closes normally when the user signs out. |
| `ForceStartWithWindows` | DWORD | `1` always registers Kanso to start at sign-in; `0` always removes it. The Settings checkbox is disabled. |

DWORD values may also be given as REG_SZ `"1"`/`"0"`/`"true"`/`"false"`.

The status of the central configuration (applied, up to date, unreachable, or an error) is logged
to `deployment.log` in the data folder. The last applied source, time and configuration are kept in
`deployment.json`. If the share can't be reached, Kanso keeps the local layout. Before each
import a snapshot named `before-import` is saved, except when `ReapplyConfigAtLogon` is 1.

### Sample .reg file

```reg
Windows Registry Editor Version 5.00

[HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Kanso]
"ConfigPath"="\\\\fileserver\\it\\kanso\\company.kanso"
; "ConfigName"="Sales"
"ReapplyConfigAtLogon"=dword:00000000
"LockLayout"=dword:00000001
"LockContents"=dword:00000000
"DisableSettings"=dword:00000000
"DisableExit"=dword:00000001
"ForceStartWithWindows"=dword:00000001
```

You can deploy these with Group Policy Preferences (Registry items), Intune (custom OMA-URI / remediation
script) or any software distribution tool.

## Multi-configuration packages

A `.kanso` file is a zip. Version 1 (written by *Export layout…* and by `--export <file>`) holds
`layout.json` and `settings.json`. Version 2 holds several named configurations:

```
manifest.json
configs/Developers/layout.json
configs/Developers/settings.json
configs/Sales/layout.json
configs/Sales/settings.json
layout.json, settings.json      copy of the default configuration (older Kanso builds import this)
```

Kanso reads both versions everywhere. A version 1 file counts as one configuration named `Default`.

`manifest.json`:

```json
{
  "FormatVersion": 2,
  "Default": "Developers",
  "Configs": [
    { "Name": "Developers", "Description": "IDE and tools", "Folder": "configs/Developers" },
    { "Name": "Sales", "Folder": "configs/Sales" }
  ],
  "Selection": [
    { "Config": "Sales", "Computers": [ "SALES-*" ] },
    { "Config": "Developers", "Groups": [ "CONTOSO\\Developers", "CONTOSO\\Dev-*" ] },
    { "Config": "Sales", "Users": [ "carol", "CONTOSO\\dave" ] }
  ]
}
```

### Which configuration is used

1. A name given explicitly: `--import <file> --config <name>`, or the `ConfigName` policy.
2. Otherwise the first **selection rule** that matches, from top to bottom. In a rule, every list that is
   present must match (AND), and inside a list any pattern may match (OR). Patterns accept `*` and `?` and
   are case-insensitive:
   - `Users`: matched against `user` and `DOMAIN\user` of the signed-in account.
   - `Computers`: matched against the computer name.
   - `Groups`: matched against every group in the user's Windows token (including nested AD groups) as
     `DOMAIN\Group`, `Group` and as SID (`S-1-5-…`).
   - A rule with no lists matches everyone.
3. Otherwise the package's `Default`, then its first configuration.

Check the result before deploying:

```
Kanso.exe --list-configs \\fileserver\it\kanso\company.kanso
Kanso.exe --list-configs company.kanso --user carol --computer PC-12 --groups "CONTOSO\Sales;CONTOSO\Domain Users"
```

### Building a package

- **Settings ▸ Administration ▸ Configuration packages**: pick a package file (new or existing), arrange
  the desktop, then use *Add current layout as `<name>`*. Repeat for each configuration. You can also remove
  configurations, choose the default and edit the selection rules (JSON) there, and import a configuration
  by name or automatically.
- **Command line** (on a reference machine or in a portable copy):

  ```
  Kanso.exe --export company.kanso --config Developers --description "IDE and tools"
  Kanso.exe --import sales-reference.kanso
  Kanso.exe --export company.kanso --config Sales --append
  ```

Each configuration has the full settings, including rules and lock switches. A configuration can therefore
ship with *Lock layout* turned on even without a policy, but the user can turn it off again. Use the policy
to enforce it.

Panels are positioned per monitor. A layout made on a different monitor setup is used as the starting point
for the user's monitors, and panels on monitors that don't exist move to the primary monitor.
