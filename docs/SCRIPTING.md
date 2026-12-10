# Kanso command line and cleanup scripts

```
Kanso.exe <command> [options]
```

If Kanso is running for the current user, the command is sent to it. It is passed as `WM_COPYDATA` to
Kanso's hidden `Kanso.MessageWindow`, and the running desktop updates immediately. Otherwise the
command works directly on the files in the data folder (`%APPDATA%\Kanso`, or `data\` next to the exe in
portable mode) and exits. Add `--offline` to always work on the files.

Kanso is a Windows program, not a console program. It prints to the console it was started from, and
`cmd.exe` and PowerShell don't wait for it on their own. Use one of these:

```
start /wait Kanso.exe --sort-now                                      (cmd)
Kanso.exe --sort-now | Out-Host                                       (PowerShell: waits, shows output)
$p = Start-Process Kanso.exe '--sort-now' -Wait -PassThru; $p.ExitCode (PowerShell: exit code)
```

Exit codes: `0` success, `1` failure, `2` bad usage.

| Command | |
|---|---|
| `--import <file> [--config <name>]` | Import a `.kanso` package (zip or unpacked folder). `--config` picks a configuration by name. Otherwise the `ConfigName` policy, then the selection rules, then the default decide (see [ADMIN.md](ADMIN.md)). A `before-import` snapshot is saved first. |
| `--export <file>` | Export layout and settings as a single-layout package. |
| `--export <file> --config <name> [--append] [--description <text>]` | Export as a named configuration of a multi-configuration package. `--append` keeps the package's other configurations. |
| `--list-configs <file> [--user u] [--computer c] [--groups "g1;g2"]` | List configurations and selection rules, and show which configuration would be chosen (optionally for another user, computer or group set). |
| `--lock [layout\|contents\|all]` / `--unlock [...]` | Lock or unlock the layout and/or the contents of all panels. Values enforced by policy are left alone (exit code 1 if nothing could change). |
| `--sort-now` | Sort desktop icons into panels using the rules. |
| `--snapshot [label]` | Save a layout snapshot. |
| `--restore-snapshot <file>` | Restore a snapshot: a path, or just a file name from the `Snapshots` folder. |
| `--reload` | Make the running Kanso re-read its data folder (after you changed files yourself). |
| `--cleanup <script.json> [--dry-run]` | Run a cleanup script (below). |
| `--apply-central-config` | Apply the package named by the `ConfigPath` policy now. |
| `--policy` | Show the policy values in effect. |
| `--restore-icons` | Bring back Windows' own desktop icons. |
| `--help` | Usage. |

Every command is logged to `cli.log` in the data folder.

## Cleanup scripts

A cleanup script is a JSON file (comments and trailing commas allowed):

```jsonc
{
  "folders": [ "%DESKTOP%", "%PUBLICDESKTOP%" ],   // default: [ "%DESKTOP%" ]; env variables work too
  "dryRun": false,                                 // true: only log what would happen
  "includeHidden": false,
  "steps": [
    {
      "name": "Report everything older than 90 days",
      "conditions": [ { "field": "ModifiedOlderThanDays", "value": "90" } ],
      "action": "Report"
    },
    {
      "name": "Old screenshots to the archive",
      "match": "all",                              // "all" (default) or "any"
      "conditions": [
        { "field": "Name", "value": "Screenshot*;Capture*" },
        { "field": "ModifiedOlderThanDays", "value": "30" }
      ],
      "action": "MoveToFolder",
      "target": "%USERPROFILE%\\Pictures\\Old screenshots"
    },
    {
      "name": "Installers",
      "match": "any",
      "conditions": [
        { "field": "Extension", "value": ".msi;.exe" },
        { "field": "Name", "value": "*setup*;*install*" }
      ],
      "action": "Recycle"
    },
    {
      "name": "Documents into the Documents panel",
      "conditions": [ { "field": "Kind", "value": "Document" } ],
      "action": "MoveToPanel",
      "target": "Documents"
    },
    {
      "name": "Old project folders",
      "includeFolders": true,
      "conditions": [ { "field": "ModifiedOlderThanDays", "value": "180" } ],
      "action": "MoveToFolder",
      "target": "D:\\Archive\\Desktop"
    }
  ]
}
```

### Conditions

These are the same as the panel rules in Settings. Values are strings, and several values are separated
with `;`.

| field | value |
|---|---|
| `Name` | Name patterns with `*` / `?`. Without a wildcard it means "contains". |
| `Extension` | e.g. `.pdf;.docx` |
| `Kind` | `Folder`, `Shortcut`, `Application`, `Image`, `Video`, `Audio`, `Document`, `Archive`, `Code` |
| `ShortcutTarget` | text the shortcut's target path contains |
| `ModifiedWithinDays` | number of days |
| `ModifiedOlderThanDays` | number of days |

A step with no conditions matches nothing. Folders are left out unless the step sets
`"includeFolders": true` or has a `Kind` condition that includes `Folder`.

### Actions

| action | |
|---|---|
| `Report` | Only logs the matching items. Later steps can still handle them. |
| `MoveToPanel` | Puts the items into the panel (items tab) whose title is `target`. Works for items on the desktop. The files don't move. |
| `MoveToFolder` | Moves the files or folders to the folder `target`, creating it if needed. If a name is already taken there, the item is renamed `name (2).ext`, `name (3).ext`, and so on. |
| `Recycle` | Sends the items to the **Recycle Bin** using Windows `IFileOperation` without permanent deletion or blocking modal prompts. Items on network shares or removable drives (which have no Recycle Bin), or items that cannot be recycled when the Recycle Bin is unavailable (for example, files too large for the bin), fail safely without deleting anything and are reported as failures. |

Each item is handled by the **first** non-Report step that matches it. Steps run in order.

### Running and logs

```
Kanso.exe --cleanup C:\Scripts\desktop-cleanup.json --dry-run
Kanso.exe --cleanup C:\Scripts\desktop-cleanup.json
```

`--dry-run` overrides the script. Always try a script with it first. The full result is printed and written
to `Logs\cleanup-<date>-<time>[-dryrun].log` in the data folder. The exit code is 1 if any action failed.

Paths in the script should be absolute (or use environment variables). When the command is passed to a
running Kanso, relative paths are resolved from Kanso's working folder, not yours.

### Example: weekly cleanup with Task Scheduler

```
schtasks /Create /TN "Kanso desktop cleanup" /SC WEEKLY /D MON /ST 09:00 ^
  /TR "\"C:\Program Files\Kanso\Kanso.exe\" --cleanup \"C:\Scripts\desktop-cleanup.json\""
```

### Example: deployment script

```powershell
$exe = "C:\Program Files\Kanso\Kanso.exe"
& $exe --import "\\fileserver\it\kanso\company.kanso" | Out-Host   # selection rules pick the configuration
& $exe --lock layout | Out-Host
& $exe --snapshot "after-deployment" | Out-Host
```
