# Undo / redo on the Kanso desktop

Ctrl+Z, Ctrl+Y and Ctrl+Shift+Z on the desktop undo and redo two kinds of changes, in the order they happened:

1. **File operations** like rename, delete to the Recycle Bin, move, copy, paste, New ▸ and drops onto folders. These are undone exactly the way Ctrl+Z on Explorer's own desktop undoes them, through Explorer's undo stack.
2. **Kanso layout changes**, which Explorer knows nothing about. This covers moving icons, moving items between panels and the desktop, moving and resizing panels, creating and removing panels, adding, closing, moving, detaching and combining tabs, roll-up, sort, icon size, color, transparency, lock, portal folder and "Sort icons into panels". The last 50 are kept in memory.

The desktop right-click menu starts with "Undo …" / "Redo …" entries that name what will happen, for example "Undo Move panel" or "Undo Rename". Explorer's own labels are shown as they are, in the Windows language.

Code: `Shell/ExplorerUndo.cs` (Explorer's stack), `UI/LayoutHistory.cs` (timeline, snapshots, the undo/redo decision) and `UI/DesktopController.Undo.cs` (recording, restoring, wiring).

## Research (Windows 11 Pro 26H2, build 26300)

Experiments verified behavior against temporary test files in `%TEMP%` exercising `ExplorerUndo` and `LayoutHistory`, and unit tests cover `LayoutHistory`. Explorer's Undo/Redo was only invoked after checking that its label was exactly what the test operation had just produced.

### Explorer's undo stack is global, not per process

- An operation done by one harness process showed up as "Undo Rename", "Undo Delete" and so on in the desktop view of explorer.exe. It also showed up in a fresh, separate harness process.
- Undoing through the desktop view (in explorer.exe) undid operations that other processes had performed.
- So Explorer windows, the real desktop and Kanso all share one stack. Ctrl+Z on Kanso's desktop can therefore also undo something done in an Explorer window, just as Explorer's own desktop would.

### Kanso's existing file paths are already recorded

No change to how Kanso performs file operations was needed. Each of these put an entry on the shared stack, and the entry undid correctly:

| Path in Kanso | Explorer label | Undo verified |
|---|---|---|
| `IShellFolder::SetNameOf` (F2 rename) | Undo Rename | yes, plus redo and undo again |
| Context-menu `delete` verb (Del) | Undo Delete | yes, restores both files of a two-file delete from the Recycle Bin |
| Background `NewFolder` verb | Undo New | yes |
| Forwarded drop on a folder's `IDropTarget`, copy | Undo Copy | yes, the copy is removed |
| Forwarded drop on a folder's `IDropTarget`, move | Undo Move | yes |
| `IFileOperation` with `FOF_ALLOWUNDO` (with or without `FOFX_ADDUNDORECORD`) | Undo Rename / Delete / Move | yes |

Switching rename and delete to `IFileOperation` was therefore unnecessary. Keeping `SetNameOf` and the shell's own `delete` verb keeps the display-name/extension handling and the Shift+Del permanent-delete confirmation exactly as they were. Shift+Del is not undoable, the same as in Explorer.

### Where to find Undo / Redo

| Tried | Result |
|---|---|
| Background menu from `IShellFolder::CreateViewObject(IID_IContextMenu)` on the desktop folder (what Kanso's right-click menu uses) | **No Undo/Redo entries at all.** Undo, Redo and Paste are added by the shell *view* (DefView), not by the folder. |
| Background menu of the **desktop's own view**: `IShellWindows::FindWindowSW(CSIDL_DESKTOP, SWC_DESKTOP)` → `IServiceProvider::QueryService(SID_STopLevelBrowser, IShellBrowser)` → `QueryActiveShellView` → `IShellView::GetItemObject(SVGIO_BACKGROUND, IContextMenu)` | **Works across processes.** It contains "&Undo Rename\tCtrl+Z", "&Redo Delete\tCtrl+Y" and so on, and `InvokeCommand` on that item undoes or redoes. `GetCommandString` gives no verb across the process boundary, so the entries are recognised by the accelerator text after the tab, which ends in "+Z" / "+Y" (this also covers localized "Strg+Z"). |
| The same through an in-process `ExplorerBrowser` view | Also works and shows the same global labels. It also works with the view's item window hidden (`ShowWindow(SW_HIDE)`, which is the situation Kanso creates for the desktop list view). |
| `WM_COMMAND` to the desktop `SHELLDLL_DefView` | Not needed and not tried. The menu route also tells us *what* will be undone, and it doesn't depend on internal command IDs. |

Cost: getting the desktop view takes about 17–20 ms the first time, and Kanso caches it. `QueryContextMenu` with `CMF_NORMAL` takes about 80 ms because every shell extension adds its verbs. With `CMF_NOVERBS` it takes about 4 ms, and Undo/Redo are still present. Kanso uses `CMF_NOVERBS`. The cached view is dropped when its window dies, on Explorer restart (TaskbarCreated), or when a call fails, and one retry is made.

### Windows quirks seen (Explorer's own desktop behaves the same)

- After **Redo New**, the label still said "Undo Move", but Undo removed the redone folder and the Move entry disappeared.
- After **Redo Delete**, the redone delete could not be undone again (the stack was empty).
- Redo of Rename and Move behaved normally.

### Not verified

- The real desktop's list view hidden *while* undoing through the desktop view. Hiding the user's live desktop icons was off limits. The equivalent test with a hidden item window in an `ExplorerBrowser` view passed, and DefView's undo doesn't use its item window.
- Confirmation dialogs Explorer might show for some undos (e.g. undoing a copy of many files). These belong to explorer.exe. We pass our window as the owner.
- A forwarded drop without a mouse-button key state hung inside `Drop` in the console harness. With `MK_LBUTTON` in DragEnter/DragOver it worked. Kanso passes the real key states from WPF.

## How Ctrl+Z decides (one timeline)

`LayoutHistory` keeps two bounded stacks (50 entries each) of entries:

- **Layout entry**: a JSON snapshot of the layout (plus the rules, so "Remove panel" brings its rules back) taken *before* the change. It also stores Explorer's "Undo …" label at that moment.
- **File marker**: added when Kanso itself had Explorer perform an undoable operation. That means Del (when something actually disappeared), F2 rename, Ctrl+V / Paste with files on the clipboard, New ▸ Folder, a drop onto the desktop, a panel, a folder or the Recycle Bin, and Delete / Paste / Create shortcut from an item menu.

Ctrl+Z (`PlanUndo`):

1. The top entry is a file marker: Explorer undoes. If Explorer has nothing left (say its stack was cleared), the stale marker is dropped and the next entry is tried.
2. The top entry is a layout entry and Explorer's current "Undo …" label differs from the label stored with that entry: a file operation happened after the layout change. That can be one Kanso didn't start, e.g. in an Explorer window, or an asynchronous paste that finished later. Explorer undoes first, and the layout entry stays.
3. Otherwise the layout entry is undone.
4. With no entries, Explorer undoes if it has something, like Ctrl+Z on Explorer's desktop.

Ctrl+Y mirrors this. After a new layout change, Explorer's pending redo isn't offered until our redo list has something again. A new change clears our redo list.

Known limitation: case 2 can't tell two file operations with the same label apart. If you move a panel and then delete a file in an Explorer window right after an earlier delete, the label is "Undo Delete" both times, so Ctrl+Z undoes the panel move first. Operations Kanso started itself don't have this problem, because they carry markers.

## Keeping the layout sensible

- **Restoring a snapshot** keeps the files on disk as they are now. Items deleted since the snapshot are left out, and items created since keep their current panel or position (or get a free cell). New panel model objects are created, so the surfaces rebuild those panels.
- **Renames** (ours, Explorer's, undo/redo of a rename) are applied to the stored snapshots too, through the desktop `FileSystemWatcher`'s Renamed event.
- **Items coming back**: when a desktop item disappears, Kanso remembers its panel tab and position (or its free grid cell) for 30 minutes. If an item with the same path reappears (undo of a delete, or of a move to a folder), it goes back there, ahead of the rules. An explicit target from a paste or drop still wins.
- History is cleared when the monitor configuration switches to a different layout and when a layout snapshot is restored or imported (the layout object is replaced).
- Ctrl+Z inside a rename box or a panel title box stays the text box's own undo.
