using System;
using System.Collections.Generic;
using System.IO;
using Kanso.Core;
using Kanso.Model;
using Xunit;

namespace Kanso.Tests;

public sealed class CleanupTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), $"Kanso.CleanupTests.{Guid.NewGuid():N}");

    public CleanupTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Parse_ValidatesMatchAndTarget()
    {
        Assert.Throws<InvalidDataException>(() => CleanupRunner.Parse("""{ "steps": [ { "name": "Bad", "match": "xor" } ] }"""));
        Assert.Throws<InvalidDataException>(() => CleanupRunner.Parse("""{ "steps": [ { "name": "NoTarget", "action": "MoveToFolder" } ] }"""));
        Assert.Throws<InvalidDataException>(() => CleanupRunner.Parse("""{ "steps": [ { "name": "NoPanel", "action": "MoveToPanel" } ] }"""));

        var valid = CleanupRunner.Parse("""{ "dryRun": true, "steps": [ { "name": "Log", "action": "Report" } ] }""");
        Assert.True(valid.DryRun);
        Assert.Single(valid.Steps);
    }

    [Fact]
    public void Run_DryRunLeavesFilesUntouched()
    {
        string src = Path.Combine(_dir, "src");
        string dest = Path.Combine(_dir, "dest");
        string logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(src);
        string file = Path.Combine(src, "old.txt");
        File.WriteAllText(file, "hello");

        var script = new CleanupScript
        {
            Folders = { src },
            Steps =
            {
                new CleanupStep
                {
                    Name = "Archive text",
                    Conditions = { new RuleCondition { Field = RuleField.Extension, Value = ".txt" } },
                    Action = CleanupAction.MoveToFolder,
                    Target = dest,
                },
            },
        };

        var res = CleanupRunner.Run(script, forceDryRun: true, logs, (_, _) => null);

        Assert.True(res.DryRun);
        Assert.Equal(1, res.Matched);
        Assert.Equal(1, res.Done);
        Assert.Equal(0, res.Failed);
        Assert.True(File.Exists(file));
        Assert.False(Directory.Exists(dest));
        Assert.NotNull(res.LogPath);
        Assert.True(File.Exists(res.LogPath));
    }

    [Fact]
    public void Run_MoveToFolderResolvesCollisions_AndSkipsItemsAlreadyInTarget()
    {
        string src = Path.Combine(_dir, "src");
        string dest = Path.Combine(_dir, "dest");
        string logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(src);
        Directory.CreateDirectory(dest);

        string sourceFile = Path.Combine(src, "note.txt");
        string existingDest = Path.Combine(dest, "note.txt");
        File.WriteAllText(sourceFile, "from-src");
        File.WriteAllText(existingDest, "existing-in-dest");

        var script = new CleanupScript
        {
            Folders = { src, dest },
            Steps =
            {
                new CleanupStep
                {
                    Name = "Move notes",
                    Conditions = { new RuleCondition { Field = RuleField.Extension, Value = ".txt" } },
                    Action = CleanupAction.MoveToFolder,
                    Target = dest,
                },
            },
        };

        var res = CleanupRunner.Run(script, forceDryRun: false, logs, (_, _) => null);

        Assert.Equal(0, res.Failed);
        Assert.Equal(1, res.Done);
        Assert.False(File.Exists(sourceFile));
        Assert.Equal("existing-in-dest", File.ReadAllText(existingDest));
        Assert.Equal("from-src", File.ReadAllText(Path.Combine(dest, "note (2).txt")));
        Assert.False(File.Exists(Path.Combine(dest, "note (3).txt")));
        Assert.Contains(res.Lines, l => l.Contains("skip") && l.Contains("already in target folder"));
    }

    [Fact]
    public void Run_ReportDoesNotSwallowLaterSteps_AndFoldersRequireOptIn()
    {
        string src = Path.Combine(_dir, "src");
        string logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(src);
        string file = Path.Combine(src, "doc.pdf");
        string sub = Path.Combine(src, "SubFolder");
        File.WriteAllText(file, "pdf");
        Directory.CreateDirectory(sub);

        var movedToPanel = new List<(IReadOnlyList<string> Paths, string Title)>();
        var script = new CleanupScript
        {
            Folders = { src },
            Steps =
            {
                new CleanupStep
                {
                    Name = "Report all",
                    IncludeFolders = true,
                    Conditions = { new RuleCondition { Field = RuleField.Name, Value = "*" } },
                    Action = CleanupAction.Report,
                },
                new CleanupStep
                {
                    Name = "Panel non-folders",
                    Conditions = { new RuleCondition { Field = RuleField.Name, Value = "*" } },
                    Action = CleanupAction.MoveToPanel,
                    Target = "Documents",
                },
            },
        };

        var res = CleanupRunner.Run(script, forceDryRun: false, logs, (paths, panel) =>
        {
            movedToPanel.Add((paths, panel));
            return null;
        });

        Assert.Equal(0, res.Failed);
        Assert.Equal(1, res.Done);
        var call = Assert.Single(movedToPanel);
        Assert.Equal("Documents", call.Title);
        Assert.Equal(new[] { file }, call.Paths);
    }

    [Fact]
    public void Run_MoveToPanelError_AndUncRecycle_ReportFailuresSafely()
    {
        string src = Path.Combine(_dir, "src");
        Directory.CreateDirectory(src);
        string file = Path.Combine(src, "item.txt");
        File.WriteAllText(file, "x");

        var panelScript = new CleanupScript
        {
            Folders = { src },
            Steps =
            {
                new CleanupStep
                {
                    Name = "To missing panel",
                    Conditions = { new RuleCondition { Field = RuleField.Extension, Value = ".txt" } },
                    Action = CleanupAction.MoveToPanel,
                    Target = "Missing",
                },
            },
        };

        var panelRes = CleanupRunner.Run(panelScript, false, Path.Combine(_dir, "logs1"), (_, title) => $"no panel titled \"{title}\"");
        Assert.Equal(1, panelRes.Failed);
        Assert.Equal(0, panelRes.Done);

        var recycleScript = new CleanupScript
        {
            Folders = { @"\\nonexistent-server\share\missing" },
            Steps =
            {
                new CleanupStep
                {
                    Name = "Recycle",
                    Conditions = { new RuleCondition { Field = RuleField.Name, Value = "*" } },
                    Action = CleanupAction.Recycle,
                },
            },
        };

        var recycleRes = CleanupRunner.Run(recycleScript, false, Path.Combine(_dir, "logs2"), (_, _) => null);
        Assert.Equal(1, recycleRes.Failed);
    }
}
