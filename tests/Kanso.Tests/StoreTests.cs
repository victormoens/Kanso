using System;
using System.IO;
using Kanso.Core;
using Kanso.Model;
using Xunit;

namespace Kanso.Tests;

public sealed class StoreTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), $"Kanso.StoreTests.{Guid.NewGuid():N}");

    public StoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void SaveAndLoad_RoundtripsSettingsAndCaseInsensitiveDictionaries()
    {
        var store = new Store(_dir);
        store.Settings.IconSize = 96;
        store.Layouts.LastKey = "mon1";
        var layout = new DesktopLayout
        {
            FreeIcons = { [@"C:\Desktop\File.TXT"] = new IconPos { Monitor = "DISPLAY1", Col = 2, Row = 1 } },
            Pages = { ["display1"] = new PageState { Count = 3, Current = 1 } },
        };
        store.Layouts.Layouts["mon1"] = layout;
        store.SaveSettings();
        store.SaveLayout();

        var reloaded = new Store(_dir);
        reloaded.Load();

        Assert.Equal(96, reloaded.Settings.IconSize);
        Assert.True(reloaded.Layouts.Layouts["mon1"].FreeIcons.ContainsKey(@"c:\desktop\file.txt"));
        Assert.Equal(3, reloaded.Layouts.Layouts["mon1"].Pages["DISPLAY1"].Count);
    }

    [Fact]
    public void Load_CorruptJsonCreatesBackupAndResets_AndSanitizesMalformedLayout()
    {
        File.WriteAllText(Path.Combine(_dir, "settings.json"), "{ invalid json");
        File.WriteAllText(Path.Combine(_dir, "layout.json"), """
        {
          "SchemaVersion": 1,
          "Layouts": {
            "k1": {
              "Panels": [
                { "Id": "f1", "Width": 10, "Height": 10, "ActiveTab": 9, "Tabs": [] }
              ]
            }
          }
        }
        """);

        var store = new Store(_dir);
        store.Load();

        Assert.True(File.Exists(Path.Combine(_dir, "settings.json.corrupt")));
        Assert.Equal(48, store.Settings.IconSize);

        var panel = Assert.Single(store.Layouts.Layouts["k1"].Panels);
        Assert.Equal(120, panel.Width);
        Assert.Equal(70, panel.Height);
        Assert.Single(panel.Tabs);
        Assert.Equal(0, panel.ActiveTab);
        Assert.NotNull(panel.Active);
    }

    [Fact]
    public void Snapshots_TakeListAndRestore_CreatesBeforeRestoreSnapshot()
    {
        var store = new Store(_dir);
        store.Layouts.Layouts["k1"] = new DesktopLayout
        {
            Panels = { new PanelModel { Tabs = new() { new PanelTab { Title = "Original" } } } },
        };
        var snap = store.TakeSnapshot("baseline");

        store.Layouts.Layouts["k1"].Panels[0].Tabs[0].Title = "Modified";
        store.SaveLayout();

        Assert.True(store.RestoreSnapshot(snap.Path));
        Assert.Equal("Original", store.Layouts.Layouts["k1"].Panels[0].Tabs[0].Title);
        Assert.Contains(store.ListSnapshots(), s => s.Label == "before-restore");

        string badSnap = Path.Combine(_dir, "Snapshots", "bad.json");
        File.WriteAllText(badSnap, "{ broken");
        Assert.False(store.RestoreSnapshot(badSnap));
    }

    [Fact]
    public void ImportPackage_WritesSettingsAtomically_AndRejectsInvalidPackages()
    {
        string pkgPath = Path.Combine(_dir, "export.kanso");
        var pkg = new KansoPackage();
        pkg.SetConfig("Office", """{ "SchemaVersion": 1, "Layouts": { "m": { "Panels": [] } } }""", """{ "IconSize": 32 }""");
        pkg.Save(pkgPath);

        var store = new Store(_dir);
        var ok = store.ImportPackage(pkgPath, "Office", null, snapshot: false);

        Assert.True(ok.Ok);
        Assert.Equal(32, store.Settings.IconSize);
        Assert.False(File.Exists(Path.Combine(_dir, "settings.json.tmp")));

        string badZip = Path.Combine(_dir, "bad.kanso");
        File.WriteAllText(badZip, "not a zip");
        var bad = store.ImportPackage(badZip, null, null, snapshot: false);
        Assert.False(bad.Ok);
    }

    [Fact]
    public void AppendLogTo_RotatesToOldWhenSizeExceedsMaxBytes()
    {
        string logPath = Path.Combine(_dir, "test.log");
        Store.AppendLogTo(logPath, new string('A', 200), maxBytes: 150);
        Store.AppendLogTo(logPath, "second-line", maxBytes: 150);

        Assert.True(File.Exists(logPath));
        Assert.True(File.Exists(logPath + ".old"));
        Assert.Contains("second-line", File.ReadAllText(logPath));
        Assert.Contains(new string('A', 200), File.ReadAllText(logPath + ".old"));
    }
}
