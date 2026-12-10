using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Kanso.Core;
using Xunit;

namespace Kanso.Tests;

public sealed class PackagesTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), $"Kanso.PackagesTests.{Guid.NewGuid():N}");

    public PackagesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void V1LegacyZip_LoadsAsDefaultConfig()
    {
        string zipPath = Path.Combine(_dir, "legacy.kanso");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using var w = new StreamWriter(zip.CreateEntry("layout.json").Open(), Encoding.UTF8);
            w.Write("{ \"SchemaVersion\": 1 }");
        }

        var pkg = KansoPackage.Load(zipPath);

        Assert.True(pkg.IsLegacy);
        Assert.Equal(KansoPackage.DefaultConfigName, pkg.Manifest.Default);
        var chosen = pkg.Choose(null, new SelectionContext(), out var reason);
        Assert.Equal(KansoPackage.DefaultConfigName, chosen);
        Assert.Equal("package default", reason);
    }

    [Fact]
    public void V2SaveAndLoad_RoundtripsAndHandlesReservedDeviceNames()
    {
        string zipPath = Path.Combine(_dir, "company.kanso");
        var pkg = new KansoPackage();
        pkg.SetConfig("Developers", "{ \"SchemaVersion\": 1 }", "{ \"IconSize\": 48 }", "Dev profile");
        pkg.SetConfig("CON", "{ \"SchemaVersion\": 1 }", null);
        pkg.SetConfig("nul.txt", "{ \"SchemaVersion\": 1 }", null);
        pkg.Manifest.Default = "Developers";
        pkg.Manifest.Selection.Add(new SelectionRule { Config = "CON", Users = { "alice" } });

        pkg.Save(zipPath);
        var loaded = KansoPackage.Load(zipPath);

        Assert.False(loaded.IsLegacy);
        Assert.Equal(3, loaded.Manifest.Configs.Count);
        Assert.StartsWith("configs/_CON", loaded.Manifest.Configs.First(c => c.Name == "CON").Folder);
        Assert.StartsWith("configs/_nul.txt", loaded.Manifest.Configs.First(c => c.Name == "nul.txt").Folder);

        Assert.True(loaded.RemoveConfig("CON"));
        Assert.False(loaded.RemoveConfig("Missing"));
        Assert.DoesNotContain("CON", loaded.ConfigNames);
    }

    [Fact]
    public void Choose_EvaluatesExplicitThenRulesThenDefaultThenFirst()
    {
        var pkg = new KansoPackage();
        pkg.SetConfig("Sales", "{ \"SchemaVersion\": 1 }", null);
        pkg.SetConfig("Engineering", "{ \"SchemaVersion\": 1 }", null);
        pkg.Manifest.Default = "Sales";
        pkg.Manifest.Selection.Add(new SelectionRule
        {
            Config = "Engineering",
            Users = { @"CONTOSO\bob" },
            Computers = { "WS-*" },
            Groups = { "Dev-*" },
        });

        var matchingCtx = new SelectionContext
        {
            Domain = "CONTOSO",
            User = "bob",
            Computer = "WS-104",
            Groups = { @"CONTOSO\Dev-Core" },
        };

        Assert.Equal("Engineering", pkg.Choose(null, matchingCtx, out var r1));
        Assert.Contains("selection rule #1", r1);

        var partialMismatch = new SelectionContext { Domain = "CONTOSO", User = "bob", Computer = "LAPTOP-1", Groups = { "Dev-Core" } };
        Assert.Equal("Sales", pkg.Choose(null, partialMismatch, out var r2));
        Assert.Equal("package default", r2);

        Assert.Equal("Engineering", pkg.Choose("Engineering", partialMismatch, out var r3));
        Assert.Equal("requested by name", r3);

        Assert.Null(pkg.Choose("NonExistent", matchingCtx, out _));

        pkg.Manifest.Default = null;
        Assert.Equal("Sales", pkg.Choose(null, partialMismatch, out var r4));
        Assert.Equal("first configuration", r4);
    }

    [Fact]
    public void Load_DeduplicatesConfigsAndRejectsOversizedOrTooManyEntries()
    {
        string dupDir = Path.Combine(_dir, "unpacked");
        Directory.CreateDirectory(Path.Combine(dupDir, "configs", "A"));
        File.WriteAllText(Path.Combine(dupDir, "configs", "A", "layout.json"), "{}");
        File.WriteAllText(Path.Combine(dupDir, "manifest.json"), JsonSerializer.Serialize(new PackageManifest
        {
            Configs =
            {
                new PackageConfig { Name = "Same", Folder = "configs/A" },
                new PackageConfig { Name = "same", Folder = "configs/A" },
            },
        }));

        var dupPkg = KansoPackage.Load(dupDir);
        Assert.Single(dupPkg.Manifest.Configs);

        // Zip exceeding 64 MiB decompressed payload
        string bombZip = Path.Combine(_dir, "bomb.kanso");
        using (var zip = ZipFile.Open(bombZip, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("layout.json", CompressionLevel.Fastest);
            using var s = e.Open();
            var chunk = new byte[1024 * 1024];
            Array.Fill(chunk, (byte)' ');
            for (int i = 0; i < 65; i++) s.Write(chunk, 0, chunk.Length);
        }
        Assert.Throws<InvalidDataException>(() => KansoPackage.Load(bombZip));

        // Zip exceeding 512 JSON entries
        string manyZip = Path.Combine(_dir, "many.kanso");
        using (var zip = ZipFile.Open(manyZip, ZipArchiveMode.Create))
        {
            for (int i = 0; i < 513; i++)
            {
                using var w = new StreamWriter(zip.CreateEntry($"configs/c{i}.json", CompressionLevel.NoCompression).Open());
                w.Write("{}");
            }
        }
        Assert.Throws<InvalidDataException>(() => KansoPackage.Load(manyZip));
    }

    [Fact]
    public void DeploymentResolve_FindsFileUnpackedNamedDefaultAndNewest()
    {
        string folder = Path.Combine(_dir, "share");
        Directory.CreateDirectory(folder);

        string older = Path.Combine(folder, "older.kanso");
        string newer = Path.Combine(folder, "newer.kanso");
        File.WriteAllText(older, "x");
        File.WriteAllText(newer, "x");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow);
        Assert.Equal(newer, Deployment.Resolve(folder, "Missing"));

        string def = Path.Combine(folder, "Kanso.kanso");
        File.WriteAllText(def, "x");
        Assert.Equal(def, Deployment.Resolve(folder, "Missing"));

        string named = Path.Combine(folder, "Sales.kanso");
        File.WriteAllText(named, "x");
        Assert.Equal(named, Deployment.Resolve(folder, "Sales"));
        Assert.Equal(older, Deployment.Resolve(older, null));

        File.WriteAllText(Path.Combine(folder, "layout.json"), "{}");
        Assert.Equal(folder, Deployment.Resolve(folder, "Sales"));

        Assert.Null(Deployment.Resolve(Path.Combine(_dir, "does-not-exist"), null));
    }
}
