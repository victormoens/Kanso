using System;
using System.Diagnostics;
using Kanso.Core;
using Kanso.Model;
using Kanso.Shell;
using Xunit;

namespace Kanso.Tests;

public class RuleEngineTests
{
    static ShellEntry Entry(
        string name,
        string? parsingName = null,
        bool isFolder = false,
        bool isFileSystem = true,
        bool isLink = false,
        long size = 100,
        DateTime? modified = null) => new()
    {
        DisplayName = name,
        ParsingName = parsingName ?? $@"C:\Users\Test\Desktop\{name}",
        IsFolder = isFolder,
        IsFileSystem = isFileSystem,
        IsLink = isLink,
        Size = size,
        Modified = modified ?? new DateTime(2026, 6, 1, 12, 0, 0),
    };

    [Fact]
    public void Matches_NameGlobAndPlainSubstring()
    {
        var cond = new[] { new RuleCondition { Field = RuleField.Name, Value = "Screenshot*;invoice" } };

        Assert.True(RuleEngine.Matches(cond, true, Entry("Screenshot 2026-01.png")));
        Assert.True(RuleEngine.Matches(cond, true, Entry("Monthly Invoice Final.pdf")));
        Assert.False(RuleEngine.Matches(cond, true, Entry("Notes.txt")));
    }

    [Fact]
    public void Matches_ExtensionWithAndWithoutDot_CaseInsensitive()
    {
        var cond = new[] { new RuleCondition { Field = RuleField.Extension, Value = "PDF; .docx" } };

        Assert.True(RuleEngine.Matches(cond, true, Entry("Report.pdf")));
        Assert.True(RuleEngine.Matches(cond, true, Entry("Brief.DOCX")));
        Assert.False(RuleEngine.Matches(cond, true, Entry("Photo.png")));
        Assert.False(RuleEngine.Matches(cond, true, Entry("Folder.pdf", isFolder: true)));
    }

    [Fact]
    public void Matches_Kinds_ImageFolderShortcutDocumentApplication()
    {
        Assert.True(RuleEngine.IsKind(Entry("pic.webp"), "Image"));
        Assert.True(RuleEngine.IsKind(Entry("Docs", isFolder: true), "Folder"));
        Assert.False(RuleEngine.IsKind(Entry("note.txt"), "Folder"));
        Assert.True(RuleEngine.IsKind(Entry("Site.url"), "Shortcut"));
        Assert.True(RuleEngine.IsKind(Entry("AppLink", isFileSystem: false, isLink: true), "Shortcut"));
        Assert.True(RuleEngine.IsKind(Entry("spec.md"), "Document"));
        Assert.True(RuleEngine.IsKind(Entry("setup.exe"), "Application"));
    }

    [Fact]
    public void Matches_ModifiedDates_AndIgnoresMinValue()
    {
        var recent = Entry("new.txt", modified: DateTime.Now.AddDays(-2));
        var old = Entry("old.txt", modified: DateTime.Now.AddDays(-30));
        var unset = Entry("unset.txt", modified: DateTime.MinValue);

        var within5 = new[] { new RuleCondition { Field = RuleField.ModifiedWithinDays, Value = "5" } };
        var older10 = new[] { new RuleCondition { Field = RuleField.ModifiedOlderThanDays, Value = "10" } };

        Assert.True(RuleEngine.Matches(within5, true, recent));
        Assert.False(RuleEngine.Matches(within5, true, old));
        Assert.False(RuleEngine.Matches(within5, true, unset));

        Assert.True(RuleEngine.Matches(older10, true, old));
        Assert.False(RuleEngine.Matches(older10, true, recent));
        Assert.False(RuleEngine.Matches(older10, true, unset));
    }

    [Fact]
    public void Matches_MatchAllVsMatchAny_AndEmptyNeverMatches()
    {
        var conds = new[]
        {
            new RuleCondition { Field = RuleField.Extension, Value = ".png" },
            new RuleCondition { Field = RuleField.Name, Value = "Work*" },
        };

        Assert.False(RuleEngine.Matches(Array.Empty<RuleCondition>(), true, Entry("Work.png")));
        Assert.False(RuleEngine.Matches(conds, matchAll: true, Entry("Personal.png")));
        Assert.True(RuleEngine.Matches(conds, matchAll: false, Entry("Personal.png")));
        Assert.True(RuleEngine.Matches(conds, matchAll: true, Entry("Work1.png")));
    }

    [Fact]
    public void Match_SkipsDisabledRulesAndPortalTabs()
    {
        var portalTab = new PanelTab { Id = "portal-1", Kind = TabKind.Portal, PortalPath = @"C:\Temp" };
        var itemsTab = new PanelTab { Id = "items-1", Kind = TabKind.Items };
        var layout = new DesktopLayout
        {
            Panels = { new PanelModel { Tabs = { portalTab, itemsTab } } },
        };

        var rules = new[]
        {
            new Rule { Enabled = false, TargetTabId = itemsTab.Id, Conditions = { new() { Field = RuleField.Extension, Value = ".txt" } } },
            new Rule { Enabled = true, TargetTabId = portalTab.Id, Conditions = { new() { Field = RuleField.Extension, Value = ".txt" } } },
            new Rule { Enabled = true, TargetTabId = itemsTab.Id, Conditions = { new() { Field = RuleField.Extension, Value = ".txt" } } },
        };

        Assert.Equal(itemsTab.Id, RuleEngine.Match(rules, Entry("todo.txt"), layout));
    }

    [Fact]
    public void Sort_NaturalOrder_KeepsVirtualItemsFirstEvenWhenDescending()
    {
        var items = new[]
        {
            Entry("file10.txt", size: 10),
            Entry("Recycle Bin", parsingName: "::{645FF040-5081-101B-9F08-00AA002F954E}", isFolder: true, isFileSystem: false),
            Entry("file2.txt", size: 200),
            Entry("Alpha", isFolder: true),
        };

        var asc = RuleEngine.Sort(items, SortBy.Name, desc: false).Select(e => e.DisplayName).ToList();
        Assert.Equal(new[] { "Recycle Bin", "Alpha", "file2.txt", "file10.txt" }, asc);

        var desc = RuleEngine.Sort(items, SortBy.Name, desc: true).Select(e => e.DisplayName).ToList();
        Assert.Equal(new[] { "Recycle Bin", "file10.txt", "file2.txt", "Alpha" }, desc);

        var bySize = RuleEngine.Sort(items, SortBy.Size, desc: false).Select(e => e.DisplayName).ToList();
        Assert.Equal(new[] { "Recycle Bin", "Alpha", "file10.txt", "file2.txt" }, bySize);
    }

    [Fact]
    public void Matches_PathologicalGlob_CompletesPromptlyWithoutThrowing()
    {
        var cond = new[] { new RuleCondition { Field = RuleField.Name, Value = string.Concat(Enumerable.Repeat("*a", 16)) + "*b" } };
        var entry = Entry(new string('a', 26) + "!");

        var sw = Stopwatch.StartNew();
        bool matched = RuleEngine.Matches(cond, true, entry);
        sw.Stop();

        Assert.False(matched);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Glob evaluation took {sw.Elapsed}");
    }
}
