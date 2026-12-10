using System;
using System.Collections.Generic;
using Kanso.Model;
using Kanso.UI;
using Xunit;

namespace Kanso.Tests;

public class LayoutHistoryTests
{
    static string SnapshotWithTitle(string title, string item = @"C:\Users\Test\Desktop\doc.txt")
    {
        var layout = new DesktopLayout
        {
            Panels = { new PanelModel { Tabs = new() { new PanelTab { Title = title, Items = { item } } } } },
            FreeIcons = { [@"C:\Users\Test\Desktop\loose.txt"] = new IconPos { Monitor = @"\\.\DISPLAY1", Col = 1, Row = 2 } },
        };
        return LayoutHistory.Capture(layout, new List<Rule>());
    }

    [Fact]
    public void CaptureAndRead_PreservesCaseInsensitiveFreeIconsAndRules()
    {
        var layout = new DesktopLayout
        {
            FreeIcons = { [@"C:\Users\Test\Desktop\Note.TXT"] = new IconPos { Col = 3, Row = 4, Page = 1 } },
        };
        var rules = new List<Rule> { new() { Name = "PDFs", TargetTabId = "tab1" } };

        var state = LayoutHistory.Read(LayoutHistory.Capture(layout, rules));

        Assert.True(state.Layout.FreeIcons.ContainsKey(@"c:\users\test\desktop\note.txt"));
        Assert.Single(state.Rules);
        Assert.Equal("PDFs", state.Rules[0].Name);
    }

    [Fact]
    public void Record_CoalescesMatchingKeysWithinWindowAndClearsRedo()
    {
        var h = new LayoutHistory();
        var t0 = new DateTime(2026, 6, 1, 10, 0, 0);

        h.PushRedo(new LayoutHistory.Entry { Description = "Stale redo", Snapshot = "{}" });
        h.Record(new LayoutHistory.Entry { Description = "Move panel", Snapshot = "snap-initial", Key = "move:1", Time = t0 });
        Assert.Null(h.NextRedo);

        h.Record(new LayoutHistory.Entry { Description = "Move panel again", Snapshot = "snap-second", Key = "move:1", Time = t0.AddMilliseconds(500) });

        Assert.Equal("snap-initial", h.NextUndo!.Snapshot);
        Assert.Equal("Move panel again", h.NextUndo.Description);

        h.DropUndo();
        Assert.Null(h.NextUndo);
    }

    [Fact]
    public void Record_DoesNotCoalesceOutsideWindowOrDifferentKeys()
    {
        var h = new LayoutHistory();
        var t0 = new DateTime(2026, 6, 1, 10, 0, 0);

        h.Record(new LayoutHistory.Entry { Description = "First", Snapshot = "s1", Key = "move:1", Time = t0 });
        h.Record(new LayoutHistory.Entry { Description = "Second", Snapshot = "s2", Key = "move:1", Time = t0.AddSeconds(5) });
        h.Record(new LayoutHistory.Entry { Description = "Third", Snapshot = "s3", Key = "resize:1", Time = t0.AddSeconds(5.1) });

        Assert.Equal("Third", h.NextUndo!.Description);
        h.DropUndo();
        Assert.Equal("Second", h.NextUndo!.Description);
        h.DropUndo();
        Assert.Equal("First", h.NextUndo!.Description);
    }

    [Fact]
    public void PushUndo_EnforcesCapacityLimit()
    {
        var h = new LayoutHistory();
        for (int i = 0; i < LayoutHistory.Capacity + 10; i++)
            h.PushUndo(new LayoutHistory.Entry { Description = $"Step {i}", Snapshot = $"s{i}" });

        int count = 0;
        while (h.NextUndo != null)
        {
            count++;
            h.DropUndo();
        }
        Assert.Equal(LayoutHistory.Capacity, count);
    }

    [Fact]
    public void PlanUndoAndPlanRedo_InterleavesShellAndLayoutOperations()
    {
        var h = new LayoutHistory();
        h.Record(new LayoutHistory.Entry { Description = "Resize panel", Snapshot = "s1", ShellUndo = "Undo Delete" });

        // External file op happened in Explorer (label changed).
        var (step1, label1) = h.PlanUndo("Undo Rename");
        Assert.Equal(LayoutHistory.Step.File, step1);
        Assert.Equal("Undo Rename", label1);

        // Once Explorer returns to old label, layout entry is next.
        var (step2, label2) = h.PlanUndo("Undo Delete");
        Assert.Equal(LayoutHistory.Step.Layout, step2);
        Assert.Equal("Undo Resize panel", label2);

        // Stale file op marker is dropped automatically when Explorer stack is empty.
        h.Record(new LayoutHistory.Entry { Description = "Delete" });
        var (step3, label3) = h.PlanUndo(null);
        Assert.Equal(LayoutHistory.Step.Layout, step3);
        Assert.Equal("Undo Resize panel", label3);

        // BlockedShellRedo prevents offering stale Explorer redo when our redo list is empty.
        h.BlockedShellRedo = "Redo Rename";
        Assert.Equal((LayoutHistory.Step.None, ""), h.PlanRedo("Redo Rename"));
        Assert.Equal((LayoutHistory.Step.File, "Redo Delete"), h.PlanRedo("Redo Delete"));
    }

    [Fact]
    public void Rename_UpdatesBothUndoAndRedoSnapshots()
    {
        var h = new LayoutHistory();
        const string oldPath = @"C:\Users\Test\Desktop\old.txt";
        const string newPath = @"C:\Users\Test\Desktop\renamed.txt";

        h.PushUndo(new LayoutHistory.Entry { Description = "Move", Snapshot = SnapshotWithTitle("Docs", oldPath) });
        h.PushRedo(new LayoutHistory.Entry { Description = "RedoMove", Snapshot = SnapshotWithTitle("Later", oldPath) });

        h.Rename(@"c:\users\test\desktop\OLD.txt", newPath);

        var undoState = LayoutHistory.Read(h.NextUndo!.Snapshot!);
        var redoState = LayoutHistory.Read(h.NextRedo!.Snapshot!);

        Assert.Contains(newPath, undoState.Layout.Panels[0].Tabs[0].Items);
        Assert.DoesNotContain(oldPath, undoState.Layout.Panels[0].Tabs[0].Items);
        Assert.Contains(newPath, redoState.Layout.Panels[0].Tabs[0].Items);
    }
}
