using System;
using System.Collections.Generic;
using System.Linq;

namespace Kanso.Model;

public enum SortBy { Manual, Name, Type, Size, Date }
public enum TabKind { Items, Portal }
public enum RollupMode { Hover, Click }
public enum TintMode { Off, Fixed, Adaptive }
public enum BackgroundEffect { None, Blur, Acrylic }

public sealed class AppSettings
{
    public int IconSize { get; set; } = 48;
    public bool AutoArrange { get; set; }
    public SortBy DesktopSort { get; set; } = SortBy.Name;
    public bool StartWithWindows { get; set; } = true;
    public bool QuickHideEnabled { get; set; } = true;
    public bool HidePanelsToo { get; set; } = true;
    public RollupMode RollupMode { get; set; } = RollupMode.Hover;
    public bool SnapEnabled { get; set; } = true;
    public bool ShowHiddenFiles { get; set; }
    public bool AutoApplyRules { get; set; } = true;
    public bool PagesEnabled { get; set; } = true;
    public bool PageEdgeSwitch { get; set; } = true;

    // Locking (an administrator policy can enforce these)
    /// <summary>No panel can be moved, resized, created, removed, merged or split; loose icons stay put.</summary>
    public bool LockLayout { get; set; }
    /// <summary>Nothing can be dragged into or out of any panel, renamed, deleted or cut from one.</summary>
    public bool LockContents { get; set; }

    // Default panel look
    public string PanelColor { get; set; } = "#000000";
    public double PanelOpacity { get; set; } = 0.38;
    public string TitleColor { get; set; } = "#FFFFFF";
    public double TitleBarOpacity { get; set; } = 0.25;
    public int TitleFontSize { get; set; } = 13;
    public string TitleAlign { get; set; } = "Center";
    public double CornerRadius { get; set; } = 6;
    public bool LabelShadow { get; set; } = true;
    /// <summary>What shows through a panel under its color: plain transparency, blurred wallpaper, or acrylic.</summary>
    public BackgroundEffect PanelEffect { get; set; } = BackgroundEffect.Blur;
    /// <summary>Blur radius in DIPs.</summary>
    public double BlurRadius { get; set; } = 30;
    /// <summary>Grain texture on acrylic panels.</summary>
    public bool AcrylicNoise { get; set; } = true;

    // Auto-fade & icon tint
    public bool AutoFadeEnabled { get; set; }
    public double AutoFadeOpacity { get; set; } = 0.35;
    public TintMode TintMode { get; set; } = TintMode.Off;
    public string TintColor { get; set; } = "#9FC6FF";
    public double TintStrength { get; set; } = 0.8;

    public List<Rule> Rules { get; set; } = new();
}

public sealed class PanelTab
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "New Panel";
    public TabKind Kind { get; set; } = TabKind.Items;
    public List<string> Items { get; set; } = new();
    public SortBy Sort { get; set; } = SortBy.Manual;
    public bool SortDescending { get; set; }
    public string? PortalPath { get; set; }
    public string? PortalCurrent { get; set; }
}

public sealed class PanelModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Monitor { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 340;
    public double Height { get; set; } = 220;
    public bool RolledUp { get; set; }
    public bool Locked { get; set; }
    /// <summary>This panel's contents are locked (see <see cref="AppSettings.LockContents"/>).</summary>
    public bool LockContents { get; set; }
    public bool ExcludeFromQuickHide { get; set; }
    public string? Color { get; set; }
    public double? Opacity { get; set; }
    public BackgroundEffect? Effect { get; set; }
    public int? IconSize { get; set; }
    public int ActiveTab { get; set; }
    /// <summary>Desktop page (of its monitor) the panel lives on; 0 for layouts saved before pages existed.</summary>
    public int Page { get; set; }
    public List<PanelTab> Tabs { get; set; } = new() { new PanelTab() };

    public PanelTab Active
    {
        get
        {
            Tabs ??= new();
            if (Tabs.Count == 0) Tabs.Add(new PanelTab());
            return Tabs[Math.Clamp(ActiveTab, 0, Tabs.Count - 1)];
        }
    }
}

public sealed class IconPos
{
    public string Monitor { get; set; } = "";
    public int Col { get; set; }
    public int Row { get; set; }
    public int Page { get; set; }
}

/// <summary>The desktop pages of one monitor: how many there are and which one is showing.</summary>
public sealed class PageState
{
    public int Count { get; set; } = 1;
    public int Current { get; set; }
}

public sealed class DesktopLayout
{
    public List<PanelModel> Panels { get; set; } = new();
    public Dictionary<string, IconPos> FreeIcons { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Desktop pages per monitor (keyed like PanelModel.Monitor). A missing entry means one page.</summary>
    public Dictionary<string, PageState> Pages { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public PanelTab? FindTab(string tabId) => Panels.SelectMany(f => f.Tabs).FirstOrDefault(t => t.Id == tabId);
    public PanelModel? PanelOfTab(string tabId) => Panels.FirstOrDefault(f => f.Tabs.Any(t => t.Id == tabId));

    /// <summary>The items tab that holds a desktop item, if any.</summary>
    public PanelTab? TabOf(string parsingName) =>
        Panels.SelectMany(f => f.Tabs).FirstOrDefault(t => t.Kind == TabKind.Items &&
            t.Items.Contains(parsingName, StringComparer.OrdinalIgnoreCase));

    public void RemoveEverywhere(string parsingName)
    {
        foreach (var t in Panels.SelectMany(f => f.Tabs)) t.Items.RemoveAll(i => string.Equals(i, parsingName, StringComparison.OrdinalIgnoreCase));
        FreeIcons.Remove(parsingName);
    }

    public void RenameEverywhere(string oldName, string newName)
    {
        foreach (var t in Panels.SelectMany(f => f.Tabs))
            for (int i = 0; i < t.Items.Count; i++)
                if (string.Equals(t.Items[i], oldName, StringComparison.OrdinalIgnoreCase)) t.Items[i] = newName;
        if (FreeIcons.Remove(oldName, out var pos)) FreeIcons[newName] = pos;
    }
}

public sealed class LayoutFile
{
    public int SchemaVersion { get; set; } = 1;
    /// <summary>One layout per monitor configuration (docked / undocked / resolution).</summary>
    public Dictionary<string, DesktopLayout> Layouts { get; set; } = new();
    public string? LastKey { get; set; }
}

public enum RuleField { Name, Extension, Kind, ShortcutTarget, ModifiedWithinDays, ModifiedOlderThanDays }

public sealed class RuleCondition
{
    public RuleField Field { get; set; }
    public string Value { get; set; } = "";
}

public sealed class Rule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New rule";
    public bool Enabled { get; set; } = true;
    public string TargetTabId { get; set; } = "";
    public bool MatchAll { get; set; } = true;
    public List<RuleCondition> Conditions { get; set; } = new();
}
