using System.IO.Compression;
using Servitor.Core;
using Xunit;

namespace Servitor.Tests;

public sealed class ArchiveTests
{
    // Copy-coded 7z archives containing the same four bytes (9D 0A D9 6D).
    // The first records CRC 00000000. The second omits the substream CRC.
    [Theory]
    [InlineData("N3q8ryccAASUGrPmBAAAAAAAAABaAAAAAAAAAL/JIxydCtltAQQGAAEJBAAHCwEAAQEADAQACAoBAAAAAAAABQERLwBCAGUAcABJAG4ARQB4AC8AcABsAHUAZwBpAG4AcwAvAHMAYQBtAHAAbABlAAAAGQAVBgEAIAAAAAAA")]
    [InlineData("N3q8ryccAAQmwNe3BAAAAAAAAABUAAAAAAAAAP9FapidCtltAQQGAAEJBAAHCwEAAQEADAQACAAABQERLwBCAGUAcABJAG4ARQB4AC8AcABsAHUAZwBpAG4AcwAvAHMAYQBtAHAAbABlAAAAGQAVBgEAIAAAAAAA")]
    public void ImportRejectsZeroOrMissingSevenZipCrc(string encoded)
    {
        using var w = new Workspace();
        var source = Path.Combine(w.Downloads, "zero.7z");
        File.WriteAllBytes(source, Convert.FromBase64String(encoded));
        var error = Assert.Throws<InvalidDataException>(() => w.Review(source));
        Assert.Equal("Archive file requires a nonzero CRC-32: BepInEx/plugins/sample", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("9D0AD96D")]
    public void ImportRejectsZeroZipCrc(string hex)
    {
        using var w = new Workspace();
        var source = w.Zip(new Dictionary<string, byte[]> { ["sample"] = Convert.FromHexString(hex) });

        var error = Assert.Throws<InvalidDataException>(() => w.Review(source));
        Assert.Equal("Archive file requires a nonzero CRC-32: sample", error.Message);
    }
    [Theory]
    [InlineData("../escape")]
    [InlineData("BepInEx/plugins/../../escape")]
    [InlineData("BepInEx/plugins/NUL.json")]
    [InlineData("BepInEx/plugins/file:data")]
    [InlineData("C:/escape.txt")]
    [InlineData("/outside.txt")]
    [InlineData("//server/share/outside.txt")]
    [InlineData("Servitor")]
    [InlineData("SERVITOR/Staging")]
    [InlineData("Servitor/staging/previous/backups/local.txt")]
    [InlineData("SERVITOR/Archives")]
    [InlineData("Servitor/archives/previous.zip")]
    public void InvalidLayoutsPreserveSource(string badPath)
    {
        using var w = new Workspace();
        var files = w.Payload();
        files[badPath] = [1];
        var source = w.Zip(files);
        Assert.ThrowsAny<Exception>(() => w.Review(source));
        Assert.True(File.Exists(source));
        Assert.False(Directory.Exists(Path.Combine(w.Game, "Servitor")));
    }

    [Fact]
    public void AuditIgnoresGeneratedFilesInKnownFoldersButReportsLooseFilesAndUnmanagedFolders()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        library.Import(w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client] = [1], [Workspace.Server] = [2], [Workspace.Config] = [3],
            ["BepInEx/plugins/spt/packaged.dll"] = [4], ["BepInEx/plugins/Fixture/LICENSE"] = [5]
        }));
        library.Import(w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client.ToUpperInvariant()] = [6], ["BepInEx/plugins/Fixture/second.dll"] = [7]
        }));
        library.Import(w.Zip(new Dictionary<string, byte[]> {
            ["BepInEx/plugins/Other/mod.dll"] = [8], ["BepInEx/plugins/Fixture/absent.dll"] = [9]
        }));
        w.Write("BepInEx/plugins/Fixture/second.dll", "locally modified");
        w.Write(Workspace.Config, "local config");
        var generated = w.Write("BepInEx/plugins/Fixture/old/nested.txt", "extra");
        w.Write("SPT_Runtime/user/mods/Fixture", "file occupying the mod folder");
        w.Write("BepInEx/plugins/Fixture/COPYING.md", "license");
        w.Write("BepInEx/plugins/Fixture/UNLICENSE", "license");
        w.Write("BepInEx/plugins/spt/local.dll", "stock");
        w.Write("BepInEx/plugins/Other/other.dll", "unrelated");
        w.Write("BepInEx/config/loose.cfg", "unrelated");

        var report = library.Audit();
        Assert.Equal(3, report.ArchivesChecked);
        Assert.Empty(report.UnreadableArchives);
        Assert.Equal([Workspace.Client, "BepInEx/plugins/spt/packaged.dll", Workspace.Server],
            report.MissingFiles, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["BepInEx/plugins/Other/", "SPT_Runtime/user/mods/Fixture"], report.UnmanagedPaths);
        Assert.Equal(["BepInEx/config/loose.cfg"], report.OrphanedConfigs);
        Assert.Equal("extra", File.ReadAllText(generated));
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
    }

    [Fact]
    public void GeneratedClientAndServerFilesOnlyAppearInOptionalCleanup()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var archive = library.Import(w.Zip(w.Payload()));
        archive.Preview().Apply();
        string[] generated = ["BepInEx/plugins/Fixture/settings.cfg", "SPT_Runtime/user/mods/Fixture/config.json", Workspace.Preset];
        foreach (var path in generated) w.Write(path, "generated");

        var report = library.Audit();
        Assert.Equal(ArchiveStatus.Installed, Assert.Single(report.Archives).Status);
        Assert.Empty(report.MissingFiles);
        Assert.Empty(report.ModifiedFiles);
        Assert.Empty(report.UnmanagedPaths);
        Assert.Empty(report.OrphanedConfigs);
        Assert.Empty(report.Issues);

        foreach (var mode in new[] { DeploymentMode.Install, DeploymentMode.Uninstall })
        {
            var preview = archive.Preview(mode);
            foreach (var path in generated)
                Assert.Contains(preview.Changes, change => change.Path == path && change.OptionalExtra);
        }
    }

    [Fact]
    public void AuditScansAllModRootsWithoutStoredArchives()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        w.Write("BepInEx/plugins/Loose.dll", "manual");
        File.WriteAllBytes(w.Write("BepInEx/plugins/Manual/bin/Test.dll", ""), Workspace.PluginDll("BepInEx.Core", "manual.plugin"));
        w.Write("BepInEx/plugins/Manual/data.txt", "data");
        w.Write("BepInEx/patchers/Custom.dll", "patch");
        w.Write("BepInEx/scripts/script.cs", "script");
        w.Write("BepInEx/config/Manual.Plugin.cfg", "in use");
        w.Write("BepInEx/config/removed.CFG", "no owner");
        w.Write("BepInEx/config/Profiles/other.cfg", "nested");
        w.Write("BepInEx/config/unknown.json", "settings");
        w.Write(Workspace.Server, "manual");
        w.Write(Workspace.Preset, "data");
        w.Write("SPT_Runtime/user/mods/Loose.dll", "manual");
        w.Write("BepInEx/plugins-backup/other.dll", "outside");
        w.Write("SPT_Runtime/user/mods/LicenseOnly/LICENSE.txt", "license");
        w.Write("BepInEx/config/BepInEx.cfg", "stock");
        w.Write("BepInEx/config/com.bepis.bepinex.configurationmanager.cfg", "stock");
        foreach (var stock in new[] { "spt", "SPTushonka" })
        {
            w.Write($"BepInEx/plugins/{stock}/core.dll", "stock");
            w.Write($"BepInEx/patchers/{stock}-prepatch.dll", "stock");
        }

        var report = library.Audit();
        Assert.Empty(report.Archives);
        Assert.Empty(report.Issues);
        Assert.Equal(["BepInEx/config/Profiles/", "BepInEx/config/unknown.json", "BepInEx/patchers/Custom.dll",
            "BepInEx/plugins/Loose.dll", "BepInEx/plugins/Manual/", "BepInEx/scripts/script.cs",
            "SPT_Runtime/user/mods/Fixture/", "SPT_Runtime/user/mods/Loose.dll"], report.UnmanagedPaths);
        Assert.Equal(["BepInEx/config/removed.CFG"], report.OrphanedConfigs);
    }

    [Theory]
    [InlineData(@"spt_runtime\USER\mods\Fixture\data.json", true, false)]
    [InlineData("BEPINEX/Plugins/Fixture.dll", false, true)]
    [InlineData("BepInEx/patchers/Fixture.dll", false, true)]
    [InlineData("BepInEx/scripts/fixture.cs", false, true)]
    [InlineData(Workspace.Config, false, true)]
    [InlineData("BepInEx/plugins-backup/Fixture.dll", false, false)]
    [InlineData("SPT_Runtime/user/mods-old/Fixture.dll", false, false)]
    [InlineData("SPT_Runtime/user/mods", false, false)]
    public void ArchiveBadgesUseInstallableFilesUnderModRoots(string path, bool server, bool client)
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        library.Import(w.Zip(new Dictionary<string, byte[]> {
            [path] = [1], ["BepInEx/plugins/Empty/"] = [], ["BepInEx/patchers/Fixture/LICENSE"] = [2]
        }));
        var row = Assert.Single(library.ListArchiveStatuses());
        Assert.Equal(server, row.HasServer);
        Assert.Equal(client, row.HasClient);
    }

    [Fact]
    public void ArchiveStatusTracksMissingModifiedAndVersionSpecificFiles()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var first = library.Import(w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = [1], [Workspace.Server] = [2] }));
        var other = library.Import(w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = [3] }));
        var firstName = Path.GetFileName(first.Path);
        var otherName = Path.GetFileName(other.Path);
        Assert.All(library.ListArchiveStatuses(), row => Assert.Equal(ArchiveStatus.Uninstalled, row.Status));
        first.Preview().Apply([Workspace.Client], []);
        var partial = library.Audit().Archives;
        Assert.All(partial, row => Assert.Equal(ArchiveStatus.PartiallyInstalled, row.Status));
        Assert.Contains(partial, row => row.Name == firstName && row.HasServer && row.HasClient);
        first.Preview().Apply();
        w.Write("BepInEx/plugins/Fixture/local.txt", "extra");
        var report = library.Audit();
        Assert.Contains(new StoredArchive(firstName, ArchiveStatus.Installed) { HasServer = true, HasClient = true }, report.Archives);
        Assert.Contains(new StoredArchive(otherName, ArchiveStatus.PartiallyInstalled) { HasClient = true }, report.Archives);
        Assert.Equal([(Workspace.Client, otherName)], report.ModifiedFiles);
        Assert.Empty(report.UnmanagedPaths);

        using (File.Open(Path.Combine(w.Game, Workspace.Server), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var locked = Assert.Single(library.ListArchiveStatuses(), row => row.Name == firstName);
            Assert.Equal(ArchiveStatus.StatusUnavailable, locked.Status);
            Assert.Equal("⚠", locked.StatusLabel);
            Assert.Contains(Workspace.Server, locked.WarningToolTip);
        }
        first.Preview(DeploymentMode.Uninstall).Apply();
        Assert.All(library.Audit().Archives, row => Assert.Equal(ArchiveStatus.Uninstalled, row.Status));
    }

    [Fact]
    public void ExportPreservesSelectedZipAndSevenZipFilesUnderTheirStoredNames()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var source = w.Zip(w.Payload());
        var other = Path.Combine(w.Downloads, "Another mod.7z");
        Workspace.Run(SevenZip.FindExecutable(), "a", other, w.Write("asset.txt", "example"));
        var first = library.Import(source).Path;
        var second = library.Import(other).Path;
        library.Import(w.Zip(w.Payload(update: true)));
        var revision = library.ArchiveRevision;
        var destination = Path.Combine(w.Downloads, "Mods.zip");
        File.WriteAllText(destination, "previous export");

        library.ExportArchives([Path.GetFileName(first), Path.GetFileName(second)], destination);

        using var zip = ZipFile.OpenRead(destination);
        Assert.Equal(2, zip.Entries.Count);
        foreach (var path in new[] { first, second })
        {
            var entry = Assert.Single(zip.Entries, e => e.FullName == Path.GetFileName(path));
            using var contents = new MemoryStream();
            using var stream = entry.Open();
            stream.CopyTo(contents);
            Assert.Equal(File.ReadAllBytes(path), contents.ToArray());
        }
        Assert.Equal(revision, library.ArchiveRevision);
        Assert.Equal(3, library.ListArchives().Count);
    }

    [Fact]
    public void FailedExportPreservesTheLibraryAndPreviousExportAndRemovesTemporaryFiles()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var source = w.Zip(w.Payload());
        var stored = library.Import(source).Path;
        var name = Path.GetFileName(stored);
        var destination = Path.Combine(w.Downloads, "Mods.zip");
        File.WriteAllText(destination, "previous export");

        Assert.Throws<FileNotFoundException>(() => library.ExportArchives([name, "Missing.zip"], destination));
        Assert.Throws<ArgumentException>(() => library.ExportArchives(["../outside.zip"], destination));
        Assert.Throws<ArgumentException>(() => library.ExportArchives([], destination));
        Assert.Throws<IOException>(() => library.ExportArchives([name], stored));
        Assert.Equal("previous export", File.ReadAllText(destination));
        Assert.Equal(2, Directory.GetFiles(w.Downloads).Length);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(stored));
    }

    [Fact]
    public void DeletingAStoredCopyUpdatesAuditAndArchiveMatching()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var source = w.Zip(w.Payload());
        var name = Path.GetFileName(source);
        library.Preview(source).Apply();
        Assert.Equal(new StoredArchive(name, ArchiveStatus.Installed) { HasServer = true, HasClient = true }, Assert.Single(library.Audit().Archives));
        Assert.Throws<ArgumentException>(() => library.DeleteStoredArchive("../" + name));
        Assert.Throws<ArgumentException>(() => library.DeleteStoredArchive(source));
        library.DeleteStoredArchive(name);
        var report = library.Audit();
        Assert.Empty(report.Archives);
        Assert.Equal(["BepInEx/config/packaged.json", "BepInEx/plugins/Fixture/", "SPT_Runtime/user/mods/Fixture/"],
            report.UnmanagedPaths);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(Path.Combine(w.Game, Workspace.Client)));
        Assert.Empty(library.Preview(w.Zip(w.Payload())).ArchiveMatches);
    }

    [Fact]
    public void ArchiveListAndAuditReflectTheCurrentStoredCopies()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        Assert.Empty(library.ListArchives());
        Assert.Equal(0, library.Audit().ArchivesChecked);
        var archived = w.Write("Servitor/archives/A.zip", "damaged");
        var second = Path.Combine(w.Game, "Servitor/archives/b.zip");
        File.Move(w.Zip(w.Payload()), second);
        Assert.Equal(["A.zip", "b.zip"], library.ListArchives());
        var report = library.Audit();
        Assert.Equal(["A.zip"], report.UnreadableArchives);
        var damaged = Assert.Single(report.Archives, row => row.Name == "A.zip");
        Assert.False(damaged.HasServer);
        Assert.False(damaged.HasClient);
        Assert.Equal("⚠", damaged.StatusLabel);
        Assert.False(string.IsNullOrWhiteSpace(damaged.WarningDetail));
        Assert.Empty(report.MissingFiles);

        File.Delete(second);
        File.Copy(w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = [1] }), archived, true);
        Assert.Equal(["A.zip"], library.ListArchives());
        report = library.Audit();
        Assert.Empty(report.UnreadableArchives);
        Assert.Empty(report.MissingFiles);
        Assert.DoesNotContain(library.Preview(w.Zip(w.Payload())).ArchiveMatches, match => match.Name == "b.zip");
    }

    [Fact]
    public void AuditSkipsLinkedSubtreeAndKeepsOtherFindingsAndStatuses()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        library.Preview(w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = [1] })).Apply();
        library.Preview(w.Zip(new Dictionary<string, byte[]> { [Workspace.Server] = [2] })).Apply();
        w.Write("SPT_Runtime/user/mods/Other/Server.dll", "manual");
        w.Write(Workspace.Config, "owner might be in the linked subtree");
        const string relative = "BepInEx/plugins/Fixture/linked";
        var junction = Path.GetFullPath(relative, w.Game);
        Workspace.Run("cmd", "/d", "/c", "mklink", "/J", junction, w.Downloads);
        try
        {
            var report = library.Audit();
            Assert.Equal(2, report.Archives.Count);
            Assert.All(report.Archives, row => Assert.Equal(ArchiveStatus.Installed, row.Status));
            Assert.Contains(relative, Assert.Single(report.Issues));
            Assert.Empty(report.OrphanedConfigs);
            Assert.Equal(["SPT_Runtime/user/mods/Other/"], report.UnmanagedPaths);
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public void StartupMatchesStoredManifestsWithoutReopeningArchives()
    {
        using var w = new Workspace();
        var folder = Directory.CreateDirectory(Path.Combine(w.Game, "Servitor/archives")).FullName;
        var previous = Path.Combine(folder, "previous.zip");
        File.Move(w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = [1], ["old"] = [2] }), previous);
        File.WriteAllText(Path.Combine(folder, "damaged.zip"), "not an archive");
        var library = new ArchiveLibrary(w.Game);
        Assert.Equal(["damaged.zip"], library.UnreadableArchives);

        using var locked = File.Open(previous, FileMode.Open, FileAccess.Read, FileShare.None);
        var update = w.Zip(new Dictionary<string, byte[]> { [Workspace.Client.ToUpperInvariant()] = [3], ["new"] = [2] });
        Assert.Equal(new ArchiveMatch("previous.zip", 0, 1, false), Assert.Single(library.Preview(update).ArchiveMatches));
        var renamed = Path.Combine(w.Downloads, Path.GetFileNameWithoutExtension(update) + "-1.zip");
        File.Copy(update, renamed);
        var matches = library.Preview(renamed).ArchiveMatches;
        Assert.Equal([new ArchiveMatch(Path.GetFileName(update), 2, 0, true), new ArchiveMatch("previous.zip", 0, 1, false)], matches);

        var storedCopy = Path.Combine(folder, Path.GetFileName(renamed));
        Assert.DoesNotContain(library.Preview(storedCopy).ArchiveMatches, m => m.Name == Path.GetFileName(storedCopy));
        var unrelated = w.Zip(new Dictionary<string, byte[]> { ["different/file"] = [3] });
        Assert.Empty(library.Preview(unrelated).ArchiveMatches);
        var subset = w.Zip(new Dictionary<string, byte[]> { ["./new"] = [2] });
        Assert.Collection(library.Preview(subset).ArchiveMatches,
            m => Assert.Equal(new ArchiveMatch(Path.GetFileName(storedCopy), 1, 0, false), m),
            m => Assert.Equal(new ArchiveMatch(Path.GetFileName(update), 1, 0, false), m));
    }

    [Fact]
    public void SharedChecksumWithDifferentSizeCountsAsChanged()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var first = w.Zip(new Dictionary<string, byte[]> { ["mod.ini"] = [1] });
        // This four-byte prefix has CRC zero, so appending 01 produces the CRC of 01 alone.
        var second = w.Zip(new Dictionary<string, byte[]> { ["mod.ini"] = Convert.FromHexString("9D0AD96D01") });
        library.Import(first);
        Assert.Equal(new ArchiveMatch(Path.GetFileName(first), 0, 1, false),
            Assert.Single(library.Preview(second).ArchiveMatches));
    }

    [Fact]
    public void ExplicitEmptyDirectoriesAreInstalledAndRechecked()
    {
        using var w = new Workspace();
        var source = w.Zip(w.Payload());
        using (var zip = System.IO.Compression.ZipFile.Open(source, System.IO.Compression.ZipArchiveMode.Update))
            zip.CreateEntry("Mods/Empty/");
        var review = w.Review(source);
        Directory.CreateDirectory(Path.Combine(w.Game, "Mods"));
        review.Apply();
        Assert.True(Directory.Exists(Path.Combine(w.Game, "Mods/Empty")));
        Assert.Equal(InstallState.Matching, w.Review(source).State);
    }

    [Fact]
    public void AuditRequiresExplicitFoldersAndKeepsFileAndFolderChecksSeparate()
    {
        using var w = new Workspace();
        const string folder = "BepInEx/plugins/Fixture/templates";
        var library = new ArchiveLibrary(w.Game);
        var first = library.Import(w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client] = [1], [folder + "/"] = []
        }));
        Assert.Equal(ArchiveStatus.Uninstalled, Assert.Single(library.ListArchiveStatuses()).Status);
        Assert.Empty(library.Audit().MissingFiles);

        first.Preview().Apply([Workspace.Client], []);
        var partial = library.Audit();
        Assert.Equal(ArchiveStatus.PartiallyInstalled, Assert.Single(partial.Archives).Status);
        Assert.Equal([folder + "/"], partial.MissingFiles);
        Assert.Equal(InstallState.Partial, first.Preview().State);
        first.Preview().Apply();
        w.Write(folder + "/player.json", "local");
        var other = library.Import(w.Zip(new Dictionary<string, byte[]> { [folder] = [2] }));
        var report = library.Audit();
        Assert.Contains(new StoredArchive(Path.GetFileName(first.Path), ArchiveStatus.Installed) { HasClient = true }, report.Archives);
        Assert.Contains(new StoredArchive(Path.GetFileName(other.Path), ArchiveStatus.Uninstalled) { HasClient = true }, report.Archives);
        Assert.Empty(report.MissingFiles);
        Assert.Empty(report.UnmanagedPaths);
    }

    [Fact]
    public void InvalidEntriesAreRejectedBeforeStorage()
    {
        using var w = new Workspace();
        foreach (var entries in new Dictionary<string, byte[]>[] {
            new() { ["Tools"] = [1], ["tools/file"] = [2] },
            new() { ["OnlyFolder/"] = [] },
            new() { [new string('x', 256)] = [1] }
        })
            Assert.Throws<InvalidDataException>(() => w.Review(w.Zip(entries)));
        Assert.False(Directory.Exists(Path.Combine(w.Game, "Servitor")));
    }

    [Fact]
    public void DamagedPayloadWithIntactManifestFailsBeforeCleanup()
    {
        using var w = new Workspace();
        byte[] payload = "fixture for interrupted download"u8.ToArray();
        var source = Path.Combine(w.Downloads, "damaged.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(source, System.IO.Compression.ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry(Workspace.Client, System.IO.Compression.CompressionLevel.NoCompression).Open())
            entry.Write(payload);
        var extra = w.Write("BepInEx/plugins/Fixture/preset.ini", "local");
        var imported = new ArchiveLibrary(w.Game).Import(source);
        var review = imported.Preview();
        var bytes = File.ReadAllBytes(imported.Path);
        int offset = bytes.AsSpan().IndexOf(payload);
        Assert.True(offset >= 0);
        bytes[offset] ^= 1;
        File.WriteAllBytes(imported.Path, bytes);

        Assert.Throws<InvalidDataException>(() => review.Apply(cleanup: true));
        Assert.Equal("local", File.ReadAllText(extra));
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(w.Game, "Servitor/staging")));
    }

    [Fact]
    public void ImportKeepsTheOriginalNameAndNumbersCollisions()
    {
        using var w = new Workspace();
        var source = Path.Combine(w.Downloads, "example.mod.zip");
        File.Move(w.Zip(w.Payload()), source);
        var folder = Path.Combine(w.Game, "Servitor", "archives");
        var original = Path.Combine(folder, "example.mod.zip");
        var first = File.ReadAllBytes(source);
        w.Review(source);
        Assert.Equal(first, File.ReadAllBytes(original));
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
        w.Review(original);
        w.Review(source);
        Assert.Single(Directory.GetFiles(folder));

        using (var zip = System.IO.Compression.ZipFile.Open(source, System.IO.Compression.ZipArchiveMode.Update))
            zip.Comment = "Same installable files in a different package.";
        var library = new ArchiveLibrary(w.Game);
        library.Import(source);
        Assert.Single(Directory.GetFiles(folder));
        Assert.Equal(first, File.ReadAllBytes(original));

        using (var zip = System.IO.Compression.ZipFile.Open(source, System.IO.Compression.ZipArchiveMode.Update))
            zip.CreateEntry("Mods/Empty/");
        library.Import(source);
        var numbered = Path.Combine(folder, "example.mod-1.zip");
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(numbered));
        library.Import(source);
        Assert.Equal(2, Directory.GetFiles(folder).Length);

        File.Copy(w.Zip(w.Payload(true)), source, overwrite: true);
        library.Import(source);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(Path.Combine(folder, "example.mod-2.zip")));
        Assert.Equal(3, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void ImportUsesAnotherNameWhenTheCachedCopyCannotBeVerified()
    {
        using var w = new Workspace();
        var source = w.Zip(w.Payload());
        var library = new ArchiveLibrary(w.Game);
        library.Import(source);
        var stored = library.StoredArchivePath(Path.GetFileName(source));
        using (File.Open(stored, FileMode.Open, FileAccess.Read, FileShare.None))
            library.Import(source);
        var numbered = library.StoredArchivePath(Path.GetFileNameWithoutExtension(source) + "-1.zip");
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(numbered));
        Assert.Equal(2, library.ListArchives().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportRefreshesTheManifestWhenAStoredArchiveChanges(bool preserveTimestamp)
    {
        using var w = new Workspace();
        var source = w.Zip(new Dictionary<string, byte[]> { ["a.ini"] = [1] });
        var library = new ArchiveLibrary(w.Game);
        library.Import(source);
        var folder = Path.Combine(w.Game, "Servitor/archives");
        var stored = Path.Combine(folder, Path.GetFileName(source));
        var timestamp = File.GetLastWriteTimeUtc(stored);
        var changed = w.Zip(new Dictionary<string, byte[]> { ["a.ini"] = [2] });
        Assert.Equal(new FileInfo(stored).Length, new FileInfo(changed).Length);
        File.Copy(changed, stored, overwrite: true);
        File.SetLastWriteTimeUtc(stored, preserveTimestamp ? timestamp : timestamp.AddDays(-1));

        var match = Assert.Single(library.Preview(source).ArchiveMatches);
        Assert.Equal(new ArchiveMatch(Path.GetFileName(source), 0, 1, false), match);
        var numbered = Path.Combine(folder, Path.GetFileNameWithoutExtension(source) + "-1.zip");
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(numbered));
        Assert.Equal(File.ReadAllBytes(changed), File.ReadAllBytes(stored));
    }

    [Fact]
    public async Task ConcurrentImportsOfOneFileShareOneStoredCopy()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var source = w.Zip(w.Payload());
        var reviews = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => library.Import(source))));
        Assert.All(reviews, imported => Assert.Empty(imported.Preview().ArchiveMatches));
        var stored = Assert.Single(Directory.GetFiles(Path.Combine(w.Game, "Servitor/archives")));
        Assert.Equal(Path.GetFileName(source), Path.GetFileName(stored));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(stored));
    }

    [Fact]
    public void DottedPathsNormalizeAtReviewAndExtraction()
    {
        using var w = new Workspace();
        var source = w.Zip(new Dictionary<string, byte[]> { ["./BepInEx/./plugins/Fixture/Client.dll"] = [3] });
        using (var zip = System.IO.Compression.ZipFile.Open(source, System.IO.Compression.ZipArchiveMode.Update))
            zip.CreateEntry("./");
        var review = w.Review(source);
        Assert.Contains(review.Changes, c => c.Path == Workspace.Client);
        review.Apply();
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(Path.Combine(w.Game, Workspace.Client)));

        var duplicate = w.Zip(new Dictionary<string, byte[]> { ["./file"] = [1], ["file"] = [2] });
        Assert.Throws<InvalidDataException>(() => w.Review(duplicate));
    }

    [Fact]
    public void ZipExtensionCannotEnableAnUnsupportedFormat()
    {
        using var w = new Workspace();
        var tar = Path.Combine(w.Downloads, "unsupported.zip");
        var payload = Directory.CreateDirectory(Path.Combine(w.Downloads, "payload")).FullName;
        File.WriteAllText(Path.Combine(payload, "readme.txt"), "fixture");
        System.Formats.Tar.TarFile.CreateFromDirectory(payload, tar, includeBaseDirectory: false);
        Assert.Throws<InvalidDataException>(() => w.Review(tar));
    }

    [Fact]
    public void InstallsLzma2PayloadBeyond64MiB()
    {
        using var w = new Workspace();
        const long length = 64L * 1024 * 1024 + 1;
        var payload = Path.Combine(w.Downloads, "large.bundle");
        using (var file = File.Create(payload))
            file.SetLength(length);
        var archive = Path.Combine(w.Downloads, "large.7z");
        var sevenZip = SevenZip.FindExecutable();
        Workspace.Run(sevenZip, "a", "-t7z", "-mx=1", "-m0=LZMA2:d=256m", "-mmt=1", archive, payload);

        w.Review(archive).Apply();
        Assert.Equal(length, new FileInfo(Path.Combine(w.Game, "large.bundle")).Length);
        Assert.Equal(InstallState.Matching, w.Review(archive).State);
    }

    [Theory]
    [InlineData(".7z")]
    [InlineData(".zip")]
    public void SevenZipRoundTripsThroughInstall(string extension)
    {
        using var w = new Workspace();
        var payload = Directory.CreateDirectory(Path.Combine(w.Downloads, "payload")).FullName;
        foreach (var (path, bytes) in w.Payload())
        {
            var dest = Path.Combine(payload, path);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllBytes(dest, bytes);
        }
        var output = Path.Combine(w.Downloads, "fixture" + extension);
        var sevenZip = SevenZip.FindExecutable();
        Workspace.Run(sevenZip, "a", "-t7z", output, Path.Combine(payload, "*"));
        var review = w.Review(output);
        var row = Assert.Single(new ArchiveLibrary(w.Game).ListArchiveStatuses());
        Assert.True(row.HasServer && row.HasClient);
        review.Apply();
        Assert.Equal(w.Payload()[Workspace.Client], File.ReadAllBytes(Path.Combine(w.Game, Workspace.Client)));
        var repeated = w.Review(output);
        Assert.Equal(InstallState.Matching, repeated.State);
        Assert.Empty(repeated.ArchiveMatches);
        File.Delete(Path.Combine(w.Game, Workspace.Server));
        w.Review(output).Apply();
        Assert.Equal(w.Payload()[Workspace.Server], File.ReadAllBytes(Path.Combine(w.Game, Workspace.Server)));
        Deployment.Preview(w.Game, output, DeploymentMode.Uninstall).Apply();
        Assert.All(w.Payload().Keys, path => Assert.False(File.Exists(Path.Combine(w.Game, path))));
    }

    [Fact]
    public void NativeExtractionPreservesLiteralSelectionsAndArchiveOrder()
    {
        using var w = new Workspace();
        var source = Path.Combine(w.Downloads, "fixture with spaces.7z");
        var payload = Directory.CreateDirectory(Path.Combine(w.Downloads, "payload")).FullName;
        foreach (var name in new[] { "a", "b", "c", "d" }) File.WriteAllText(Path.Combine(payload, name), name);
        var sevenZip = SevenZip.FindExecutable();
        Workspace.Run(sevenZip, "a", "-ms=off", source, Path.Combine(payload, "*"));
        Workspace.Run(sevenZip, "rn", "--", source, "a", "  lead", "b", "./mods/./@日本語.bin", "d", "-last");
        var review = w.Review(source);
        review.Apply(["-last", "mods/@日本語.bin", "  lead"], []);
        Assert.Equal("a", File.ReadAllText(Path.Combine(w.Game, "  lead")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(w.Game, "mods/@日本語.bin")));
        Assert.Equal("d", File.ReadAllText(Path.Combine(w.Game, "-last")));
        Assert.False(File.Exists(Path.Combine(w.Game, "c")));
    }

    [Fact]
    public void NativeExtractionErrorPreservesInstalledFiles()
    {
        using var w = new Workspace();
        var source = Path.Combine(w.Downloads, "fixture.7z");
        var input = Path.Combine(w.Downloads, "fixture.txt");
        byte[] payload = "fixture for a damaged native archive"u8.ToArray();
        File.WriteAllBytes(input, payload);
        Workspace.Run(SevenZip.FindExecutable(), "a", "-m0=Copy", source, input);
        var installed = w.Write("fixture.txt", "original");
        var imported = new ArchiveLibrary(w.Game).Import(source);
        var review = imported.Preview();
        var archive = File.ReadAllBytes(imported.Path);
        int index = archive.AsSpan().IndexOf(payload);
        Assert.True(index >= 0);
        archive[index] ^= 1;
        File.WriteAllBytes(imported.Path, archive);
        Assert.Contains("7-Zip extraction failed", Assert.Throws<InvalidDataException>(() => review.Apply()).Message);
        Assert.Equal("original", File.ReadAllText(installed));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(w.Game, "Servitor/staging")));
    }

}
