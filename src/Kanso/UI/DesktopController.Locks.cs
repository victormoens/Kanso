using System;
using System.Collections.Generic;
using System.Linq;
using Kanso.Core;
using Kanso.Model;

namespace Kanso.UI;

/// <summary>
/// Locking. "Layout" locks the arrangement (panels can't be moved, resized, created, removed, merged or
/// split; loose icons can't be repositioned). "Contents" locks what a panel holds (nothing dragged in or
/// out, no rename / delete / cut / paste from inside it; opening items still works).
/// An administrator policy value, when present, overrides the user's own setting.
/// </summary>
public sealed partial class DesktopController
{
    /// <summary>Administrator policy in effect (set by the app before <see cref="Start"/>).</summary>
    public Policy Policy { get; set; } = Policy.Empty;

    public bool LayoutLocked => Policy.LockLayout ?? Settings.LockLayout;
    public bool AllContentsLocked => Policy.LockContents ?? Settings.LockContents;
    public bool LayoutLockEnforced => Policy.LockLayout.HasValue;
    public bool ContentsLockEnforced => Policy.LockContents.HasValue;

    /// <summary>The panel can't be moved or resized (its own lock or the global layout lock).</summary>
    public bool IsPanelFixed(PanelModel m) => LayoutLocked || m.Locked;

    public bool IsContentsLocked(PanelModel? m) => m != null && (AllContentsLocked || m.LockContents);

    /// <summary>True when the item shown by this view sits in a panel whose contents are locked.</summary>
    public bool IsViewLocked(IconView v) => v.Tab != null && IsContentsLocked(Layout.PanelOfTab(v.Tab.Id));

    /// <summary>True when any of these items is shown inside a contents-locked panel.</summary>
    bool AnyItemLocked(IEnumerable<string> names)
    {
        var set = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Surfaces.SelectMany(s => s.AllIconViews).Any(v => set.Contains(v.Entry.ParsingName) && IsViewLocked(v));
    }

    bool TabLocked(PanelTab? tab) => tab != null && IsContentsLocked(Layout.PanelOfTab(tab.Id));

    public void SetLayoutLock(bool on)
    {
        if (LayoutLockEnforced) return;
        Settings.LockLayout = on;
        Store.SaveSettings();
        RenderAll();
    }

    public void SetContentsLock(bool on)
    {
        if (ContentsLockEnforced) return;
        Settings.LockContents = on;
        Store.SaveSettings();
        RenderAll();
    }

    /// <summary>Moves items into the items tab titled <paramref name="panelTitle"/> (used by scripts). Returns an error or null.</summary>
    public string? MoveItemsToPanel(IReadOnlyList<string> names, string panelTitle)
    {
        var tab = Layout.Panels.SelectMany(f => f.Tabs).FirstOrDefault(t => t.Kind == TabKind.Items && string.Equals(t.Title, panelTitle, StringComparison.OrdinalIgnoreCase));
        if (tab == null) return $"no panel titled \"{panelTitle}\"";
        int moved = 0;
        foreach (var n in names)
        {
            if (!_desktop.ContainsKey(n)) continue;
            Layout.RemoveEverywhere(n);
            tab.Items.Add(n);
            moved++;
        }
        if (moved > 0)
        {
            RenderAll();
            SaveSoon();
        }
        return null;
    }
}
