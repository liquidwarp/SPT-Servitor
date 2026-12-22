using Servitor.Core;
using Xunit;

namespace Servitor.Tests;

public sealed class LifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InstallDefaultsFollowTheServerExecutableAndIncludeLinkedBlockers(bool fullInstall)
    {
        using var w = new Workspace();
        if (fullInstall) w.Write("SPT_Runtime/SPT.Server.exe", "server");
        const string folder = "spt_runtime/User/Mods/Fixture/templates";
        const string other = "SPT_Runtime/user/mods-other/file";
        var payload = w.Payload();
        payload[folder + "/"] = [];
        payload[other] = [4];
        var blocker = w.Write(Workspace.Server + "/old", "previous");
        var extra = w.Write(Workspace.Preset, "local");
        var archive = w.Zip(payload);
        var install = w.Review(archive);
        Assert.Equal(!fullInstall, install.SkipServerModsByDefault);
        var selected = install.Changes.Where(install.SelectedByDefault).ToArray();
        Assert.Contains(selected, c => c.Path == Workspace.Client);
        Assert.Contains(selected, c => c.Path == other);
        Assert.DoesNotContain(selected, c => c.OptionalExtra);
        Assert.Equal(fullInstall, selected.Any(c => c.Path == folder));
        Assert.Equal(fullInstall, selected.Any(c => c.Path == Workspace.Server && !c.Extra));
        Assert.Equal(fullInstall, selected.Any(c => c.RequiredRemoval));
        var paths = selected.Where(c => !c.Extra).Select(c => c.Path).ToArray();
        Assert.True(install.RequiredBlockers(paths).SetEquals(selected.Where(c => c.RequiredRemoval).Select(c => c.Path)));
        install.Apply(paths, [], replaceConflicts: fullInstall);
        Assert.Equal(!fullInstall, File.Exists(blocker));
        if (!fullInstall)
        {
            var manual = w.Review(archive);
            Assert.True(manual.SkipServerModsByDefault);
            manual.Apply([Workspace.Server], [], replaceConflicts: true);
        }
        Assert.True(File.Exists(extra));
        var uninstall = Deployment.Preview(w.Game, archive, DeploymentMode.Uninstall);
        Assert.False(uninstall.SkipServerModsByDefault);
        Assert.Contains(uninstall.Changes, c => c.Path == Workspace.Server && uninstall.SelectedByDefault(c));
        Assert.DoesNotContain(uninstall.Changes, c => c.OptionalExtra && uninstall.SelectedByDefault(c));
    }

    [Fact]
    public void UninstallReviewsModifiedAndAbsentFilesAndOffersScopedCleanup()
    {
        using var w = new Workspace();
        var archive = w.Zip(w.Payload());
        w.Review(archive).Apply();
        var client = w.Write(Workspace.Client, "local edit");
        File.Delete(Path.Combine(w.Game, Workspace.OldData));
        var preset = w.Write(Workspace.Preset, "keep");
        var license = w.Write("BepInEx/plugins/Fixture/LICENSE.md", "license");
        var sibling = w.Write("BepInEx/plugins/Other/extra.dll", "unrelated");
        var imported = new ArchiveLibrary(w.Game).Import(archive);
        var review = imported.Preview(DeploymentMode.Uninstall);
        Assert.Contains(review.Changes, c => c.Path == Workspace.Client && c.State == FileState.RemoveModified);
        Assert.Contains(review.Changes, c => c.Path == Workspace.Server && c.State == FileState.Remove);
        Assert.Contains(review.Changes, c => c.Path == Workspace.OldData && !c.CanSelect);
        Assert.Contains(review.Changes, c => c.Path == Workspace.Preset && c.OptionalExtra);
        Assert.Contains(review.Changes, c => c.Path.EndsWith("LICENSE.md") && review.SelectedByDefault(c));
        Assert.DoesNotContain(review.Changes, c => c.Path.Contains("/Other/"));

        review.Apply([Workspace.Server], []);
        Assert.Equal("license", File.ReadAllText(license));
        Assert.Equal("local edit", File.ReadAllText(client));
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Server)));
        imported.Preview(DeploymentMode.Uninstall).Apply();
        Assert.False(File.Exists(client));
        Assert.True(File.Exists(preset));
        var cleanup = imported.Preview(DeploymentMode.Uninstall);
        Assert.True(cleanup.HasActions);
        cleanup.Apply([], ["SPT_Runtime/user/mods/Fixture/presets"]);
        Assert.False(Directory.Exists(Path.Combine(w.Game, "SPT_Runtime/user/mods/Fixture")));
        Assert.True(Directory.Exists(Path.Combine(w.Game, "SPT_Runtime/user/mods")));
        Assert.False(File.Exists(license));
        Assert.Equal("unrelated", File.ReadAllText(sibling));
        Assert.True(File.Exists(archive));
        Assert.True(File.Exists(Path.Combine(w.Game, "Servitor/archives", Path.GetFileName(archive))));
        Assert.False(imported.Preview(DeploymentMode.Uninstall).HasActions);
    }

    [Fact]
    public void UninstallRechecksReviewedFilesAndRollsBackAnInterruptedRemoval()
    {
        using var w = new Workspace();
        var archive = w.Zip(w.Payload());
        w.Review(archive).Apply();
        var preset = w.Write(Workspace.Preset, "keep");
        var imported = new ArchiveLibrary(w.Game).Import(archive);
        var stale = imported.Preview(DeploymentMode.Uninstall);
        var client = w.Write(Workspace.Client, "new local edit");
        Assert.Throws<IOException>(() => stale.Apply(cleanup: true));
        var review = imported.Preview(DeploymentMode.Uninstall);
        using (File.OpenRead(client))
            Assert.ThrowsAny<IOException>(() => review.Apply(cleanup: true));
        Assert.True(File.Exists(Path.Combine(w.Game, Workspace.Server)));
        Assert.Equal("keep", File.ReadAllText(preset));
        Assert.Equal("new local edit", File.ReadAllText(client));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(w.Game, "Servitor/staging")));
        review.Apply(cleanup: true);
        Assert.False(File.Exists(client));
        Assert.False(File.Exists(preset));
    }

    [Fact]
    public void UninstallTreatsTypeConflictsAsOptionalOnlyInModFolders()
    {
        using var w = new Workspace();
        var payload = w.Payload();
        payload["BepInEx/plugins/spt/module.dll"] = [7];
        payload["Tool/bin/a.exe"] = [3];
        var archive = w.Zip(payload);
        var dirContent = w.Write(Workspace.Client + "/keep.ini", "local");
        var wrongType = w.Write("SPT_Runtime/user/mods/Fixture", "local");
        var stock = w.Write("BepInEx/plugins/spt/core.dll", "stock");
        var tool = w.Write("Tool", "keep");
        var review = Deployment.Preview(w.Game, archive, DeploymentMode.Uninstall);
        Assert.False(review.RequiresCleanup);
        review.Apply();
        Assert.True(File.Exists(dirContent));
        Assert.True(File.Exists(wrongType));
        Assert.DoesNotContain(review.Changes, c => c.Path == "SPT_Runtime/user/mods/Fixture");
        review.Apply([], [Workspace.Client]);
        Assert.False(File.Exists(dirContent));
        Assert.True(File.Exists(wrongType));
        Assert.True(File.Exists(stock));
        Assert.True(File.Exists(tool));
    }

    [Fact]
    public void MissingGameMarkerStopsPreparationAndAnOutstandingInstall()
    {
        using var w = new Workspace();
        var review = w.Review(w.Zip(w.Payload()));
        File.Delete(Path.Combine(w.Game, "EscapeFromTarkov.exe"));
        Assert.Throws<InvalidDataException>(() => Deployment.PrepareGameFolder(w.Downloads));
        Assert.False(Directory.Exists(Path.Combine(w.Downloads, "Servitor")));
        Assert.Throws<InvalidDataException>(() => review.Apply());
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
    }

    [Fact]
    public void CopyPreviewPreservesRootFilesAndArbitraryNestedPaths()
    {
        using var w = new Workspace();
        var payload = new Dictionary<string, byte[]> {
            ["root.ini"] = [1], ["README.md"] = [2], ["BepInEx/config/BepInEx.cfg"] = [3],
            ["Extras/BepInEx/plugins/Example.dll"] = [4], ["SPT_Runtime/user/profiles/example.json"] = [5]
        };
        var other = w.Write("Extras/local.txt", "local");
        var sibling = w.Write("SPT_Runtime/user/profiles/player.json", "player");
        var archive = w.Zip(payload);
        var review = w.Review(archive);
        foreach (var path in payload.Keys)
            Assert.Contains(review.Changes, c => c.PreviewText(false) == $"Copy → {path}");
        review.Apply(cleanup: true);
        Assert.Equal(InstallState.Matching, w.Review(archive).State);
        foreach (var (path, content) in payload)
            Assert.Equal(content, File.ReadAllBytes(Path.Combine(w.Game, path)));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(sibling));
        var singleFolder = w.Zip(new Dictionary<string, byte[]> { ["Tool/bin/app.exe"] = [1] });
        w.Review(singleFolder).Apply();
        Assert.True(File.Exists(Path.Combine(w.Game, "Tool/bin/app.exe")));
    }

    [Fact]
    public void InstallSkipsLicenseDocumentsAndCleanupKeepsExistingCopies()
    {
        using var w = new Workspace();
        const string mod = "BepInEx/plugins/Fixture/";
        string[] licenses = ["LICENSE", "docs/LICENSE.md", mod + "LICENSE.txt", mod + "docs/LiCeNcE.TxT",
            mod + "COPYING.LESSER", mod + "LICENSE-MIT", mod + "UNLICENSE", mod + "docs/Unlicense.md"];
        var payload = licenses.ToDictionary(path => path, _ => new byte[] { 1 });
        payload[mod + "License.dll"] = [2];
        payload[mod + "LICENSE/data.json"] = [3];
        var existing = w.Write(mod + "docs/LiCeNcE.TxT", "local license");
        var old = w.Write(mod + "docs/old.ini", "old settings");
        var archive = w.Zip(payload);
        var review = w.Review(archive);
        Assert.DoesNotContain(review.Changes, c => licenses.Contains(c.Path) || c.Path == "docs" || c.Path == mod + "docs");
        Assert.Contains(review.Changes, c => c.Path == mod + "docs/old.ini" && c.Extra);
        review.Apply(cleanup: true);
        Assert.Equal("local license", File.ReadAllText(existing));
        Assert.False(File.Exists(old));
        Assert.All(licenses.Where(path => path != mod + "docs/LiCeNcE.TxT"), path =>
            Assert.False(File.Exists(Path.Combine(w.Game, path))));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(w.Game, mod + "License.dll")));
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(Path.Combine(w.Game, mod + "LICENSE/data.json")));
        Assert.Equal(InstallState.Matching, w.Review(archive).State);
    }

    [Fact]
    public void UninstallSelectsOnlyLicenseDocumentsInTheModsOwnFoldersForAutomaticCleanup()
    {
        using var w = new Workspace();
        const string mod = "BepInEx/plugins/Fixture/";
        const string server = "SPT_Runtime/user/mods/Fixture/";
        var payload = w.Payload();
        payload[mod + "UNLICENSE"] = [4];
        payload["BepInEx/plugins/spt/packaged.dll"] = [5];
        payload["Tools/app.exe"] = [6];
        var archive = w.Zip(payload);
        w.Review(archive).Apply();
        string[] licenses = [mod + "UNLICENSE", mod + "docs/License-MIT.txt", mod + "docs/sub/COPYING.LESSER",
            server + "licence.md", server + "nested/Unlicense.rst"];
        foreach (var path in licenses) w.Write(path, "local");
        string[] keep = ["UNLICENSE", "BepInEx/plugins/LICENSE", "BepInEx/plugins/Other/COPYING",
            "BepInEx/plugins/spt/UNLICENSE", "Tools/LICENSE", server + "README.md", server + "CHANGELOG",
            server + "NOTICE", server + "Unlicense.dll"];
        foreach (var path in keep) w.Write(path, "keep");

        var review = Deployment.Preview(w.Game, archive, DeploymentMode.Uninstall);
        var selected = review.Changes.Where(review.SelectedByDefault).Select(c => c.Path).ToArray();
        Assert.All(licenses, path => Assert.Contains(path, selected));
        Assert.All(keep, path => Assert.DoesNotContain(path, selected));
        review.Apply(selected, []);
        Assert.All(licenses, path => Assert.False(File.Exists(Path.Combine(w.Game, path))));
        Assert.False(Directory.Exists(Path.Combine(w.Game, mod)));
        Assert.All(keep, path => Assert.Equal("keep", File.ReadAllText(Path.Combine(w.Game, path))));
    }

    [Fact]
    public void UninstallRechecksLeftoverLicensesEvenWhenModFilesAreAbsent()
    {
        using var w = new Workspace();
        const string license = "BepInEx/plugins/Fixture/docs/UNLICENSE.txt";
        var path = w.Write(license, "local");
        var archive = w.Zip(w.Payload());
        var review = Deployment.Preview(w.Game, archive, DeploymentMode.Uninstall);
        Assert.True(review.HasActions);
        File.WriteAllText(path, "changed");
        Assert.Throws<IOException>(() => review.Apply([license], []));
        Assert.Equal("changed", File.ReadAllText(path));
        Deployment.Preview(w.Game, archive, DeploymentMode.Uninstall).Apply();
        Assert.False(Directory.Exists(Path.Combine(w.Game, "BepInEx/plugins/Fixture")));
    }

    [Fact]
    public void ArchiveContainingOnlyLicensesHasNoInstallableFiles()
    {
        using var w = new Workspace();
        var archive = w.Zip(new Dictionary<string, byte[]> { ["LICENSE.md"] = [1] });
        Assert.Equal("Archive contains no installable files.",
            Assert.Throws<InvalidDataException>(() => w.Review(archive)).Message);
    }

    [Fact]
    public void NewMatchingAndSameSizeEditNeedOnlyTheIncomingArchive()
    {
        using var w = new Workspace();
        var source = w.Zip(w.Payload());
        Assert.Equal(InstallState.New, w.Review(source).State);
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
        w.Review(source).Apply();
        var client = Path.Combine(w.Game, Workspace.Client);
        File.SetLastWriteTimeUtc(client, DateTime.UtcNow.AddDays(-1));
        var originalTime = File.GetLastWriteTimeUtc(client);
        var exact = w.Review(source);
        Assert.Equal(InstallState.Matching, exact.State);
        exact.Apply();
        Assert.Equal(originalTime, File.GetLastWriteTimeUtc(client));
        File.WriteAllBytes(client, [8, 9]);
        File.SetLastWriteTimeUtc(client, originalTime);
        var partial = w.Review(source);
        Assert.Equal(InstallState.Partial, partial.State);
        Assert.Contains(partial.Changes, c => c.Path == Workspace.Client && c.State == FileState.Different);
        using (File.Open(Path.Combine(w.Game, Workspace.Server), FileMode.Open, FileAccess.Read, FileShare.Read))
            partial.Apply();
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(client));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(w.Game, "Servitor/staging")));
    }

    [Fact]
    public void RenameWithoutAnySharedFilePathsOffersScopedOptionalCleanup()
    {
        using var w = new Workspace();
        var extra = w.Write("BepInEx/plugins/Fixture/v1/old.dll", "old");
        var other = w.Write("BepInEx/plugins/Other/old.dll", "other");
        var loose = w.Write("BepInEx/plugins/loose.dll", "loose");
        var config = w.Write("BepInEx/config/player.cfg", "config");
        var source = w.Zip(new Dictionary<string, byte[]> {
            ["BepInEx/plugins/Fixture/v2/new.dll"] = [1], ["BepInEx/config/new.cfg"] = [2]
        });
        using var locked = File.Open(other, FileMode.Open, FileAccess.Read, FileShare.None);
        var review = w.Review(source);
        Assert.Equal(InstallState.Partial, review.State);
        Assert.Equal(2, review.Changes.Count(c => c.Extra));
        review.Apply();
        Assert.True(File.Exists(extra));
        var stillExtra = w.Review(source);
        Assert.Equal(InstallState.Partial, stillExtra.State);
        Assert.All(stillExtra.Changes.Where(c => !c.Extra), c => Assert.Equal(FileState.Matching, c.State));
        stillExtra.Apply(cleanup: true);
        Assert.False(Directory.Exists(Path.GetDirectoryName(extra)));
        Assert.All(new[] { other, loose, config }, p => Assert.True(File.Exists(p)));
        Assert.Equal(InstallState.Matching, w.Review(source).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FileAndDirectoryTransitionsRequireCleanup(bool fileToDirectory)
    {
        using var w = new Workspace();
        const string parent = "BepInEx/plugins/Fixture/asset";
        const string child = parent + "/nested/data";
        var old = w.Write(fileToDirectory ? parent : child, "old");
        var target = fileToDirectory ? child : parent;
        var source = w.Zip(new Dictionary<string, byte[]> { [target] = [7] });
        var preset = w.Write("BepInEx/plugins/Fixture/player-presets.json", "keep");
        var review = w.Review(source);
        Assert.True(review.RequiresCleanup);
        Assert.Contains(review.Changes, c => c.Path == parent && c.RequiredRemoval);
        Assert.Contains(review.Changes, c => c.Path.EndsWith("player-presets.json") && c.Extra && !c.RequiredRemoval);
        Assert.Throws<IOException>(() => review.Apply());
        Assert.True(File.Exists(old));
        review.Apply(cleanup: false, replaceConflicts: true);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(Path.Combine(w.Game, target)));
        Assert.Equal("keep", File.ReadAllText(preset));
    }

    [Fact]
    public void PartialInstallOnlyChecksAndWritesSelectedPaths()
    {
        using var w = new Workspace();
        var changed = w.Write(Workspace.Client, "original");
        var extra = w.Write("BepInEx/plugins/Fixture/old.dll", "old");
        var review = w.Review(w.Zip(w.Payload()));
        using var locked = File.Open(changed, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        review.Apply([Workspace.Server], ["BepInEx/plugins/Fixture/old.dll"]);
        Assert.Equal("original".Length, locked.Length);
        Assert.False(File.Exists(extra));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(w.Game, Workspace.Server)));
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.OldData)));
        Assert.False(Directory.Exists(Path.Combine(w.Game, "BepInEx/config")));
    }

    [Fact]
    public void UninstallReviewsPackagedEmptyModFoldersAndRechecksTheirContents()
    {
        using var w = new Workspace();
        const string empty = "BepInEx/plugins/Fixture/templates/empty";
        const string stock = "BepInEx/plugins/spt/empty";
        const string outside = "Tools/empty";
        var archive = w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client] = [1], [empty + "/"] = [], [stock + "/"] = [], [outside + "/"] = []
        });
        var imported = new ArchiveLibrary(w.Game).Import(archive);
        imported.Preview().Apply();
        var uninstall = imported.Preview(DeploymentMode.Uninstall);
        Assert.Equal(empty, Assert.Single(uninstall.Changes, c => c.State == FileState.RemoveEmptyDirectory).Path);
        var userFile = w.Write(empty + "/local", "keep");
        Assert.Throws<IOException>(() => uninstall.Apply());
        Assert.True(File.Exists(userFile));
        File.Delete(userFile);
        uninstall.Apply([Workspace.Client], []);
        uninstall = imported.Preview(DeploymentMode.Uninstall);
        Assert.True(uninstall.HasActions);
        uninstall.Apply([empty], []);
        Assert.False(Directory.Exists(Path.Combine(w.Game, "BepInEx/plugins/Fixture")));
        Assert.True(Directory.Exists(Path.Combine(w.Game, stock)));
        Assert.True(Directory.Exists(Path.Combine(w.Game, outside)));
        Assert.False(imported.Preview(DeploymentMode.Uninstall).HasActions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovalRechecksContentsWhenSizeAndTimestampMatch(bool blocker)
    {
        using var w = new Workspace();
        const string original = "BepInEx/plugins/Fixture/asset";
        string target = blocker ? original + "/nested" : Workspace.Client;
        var path = w.Write(original, "first");
        var timestamp = File.GetLastWriteTimeUtc(path);
        var review = w.Review(w.Zip(new Dictionary<string, byte[]> { [target] = [1] }));
        File.WriteAllText(path, "later");
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.Throws<IOException>(() => review.Apply(cleanup: true));
        Assert.Equal("later", File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(w.Game, target)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlySelectedInstallPathsReplaceTheirBlockers(bool fileToDirectory)
    {
        using var w = new Workspace();
        const string path = "BepInEx/plugins/Fixture/asset";
        const string nested = path + "/nested/data";
        var existing = w.Write(fileToDirectory ? path : nested, "keep");
        var target = fileToDirectory ? nested : path;
        var archive = w.Zip(new Dictionary<string, byte[]> { [target] = [7], ["other.ini"] = [3] });
        var review = w.Review(archive);
        // A caller passing implicit preview directories must not select the blocker by accident.
        var implicitFolders = review.Changes.Where(c => c.State == FileState.NewDirectory).Select(c => c.Path);
        review.Apply(implicitFolders.Append("other.ini"), [], replaceConflicts: true);
        Assert.Equal("keep", File.ReadAllText(existing));
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(Path.Combine(w.Game, "other.ini")));
        Assert.Throws<IOException>(() => review.Apply([target], []));
        review.Apply([target], [], replaceConflicts: true);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(Path.Combine(w.Game, target)));
    }

    [Fact]
    public void LockedAndChangingExtrasCanBeKept()
    {
        using var w = new Workspace();
        var log = w.Write("BepInEx/plugins/Fixture/debug.log", "old log");
        var archive = w.Zip(w.Payload());
        using var locked = File.Open(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var review = w.Review(archive);
        Assert.Contains(review.Changes, c => c.Extra && c.Path.EndsWith("debug.log"));
        locked.SetLength(99);
        locked.Flush();
        var newPreset = w.Write(Workspace.Preset, "keep");
        Assert.Throws<IOException>(() => review.Apply(cleanup: true));
        review.Apply();
        Assert.True(File.Exists(Path.Combine(w.Game, Workspace.Client)));
        Assert.Equal("keep", File.ReadAllText(newPreset));
        Assert.Equal(99, locked.Length);
    }

    [Fact]
    public void SelectedFolderRemovesOnlyReviewedContents()
    {
        using var w = new Workspace();
        const string folder = "BepInEx/plugins/Fixture/old";
        var old = w.Write(folder + "/nested/file", "old");
        var kept = w.Write(folder + "-presets/local.json", "keep");
        var review = w.Review(w.Zip(w.Payload()));
        var late = w.Write(folder + "/new.txt", "new");
        Assert.Throws<IOException>(() => review.Apply([folder]));
        Assert.True(File.Exists(old));
        Assert.True(File.Exists(late));
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
        File.Delete(late);
        File.WriteAllText(kept, "updated");
        review.Apply([folder]);
        Assert.False(Directory.Exists(Path.Combine(w.Game, folder)));
        Assert.Equal("updated", File.ReadAllText(kept));
    }

    [Fact]
    public void SelectedFileKeepsItsParentAndSiblings()
    {
        using var w = new Workspace();
        const string path = "BepInEx/plugins/Fixture/extras/old.dll";
        var old = w.Write(path, "old");
        var preset = w.Write("BepInEx/plugins/Fixture/extras/player.json", "keep");
        var review = w.Review(w.Zip(w.Payload()));
        Assert.Throws<ArgumentException>(() => review.Apply([path, Workspace.Client]));
        Assert.True(File.Exists(old));
        File.WriteAllText(old, "changed");
        Assert.Throws<IOException>(() => review.Apply([path]));
        Assert.True(File.Exists(old));
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
        w.Review(w.Zip(w.Payload())).Apply([path]);
        Assert.False(File.Exists(old));
        Assert.Equal("keep", File.ReadAllText(preset));
    }

    [Fact]
    public void SourceInsideModFolderSurvivesCleanupOfNearbyExtras()
    {
        using var w = new Workspace();
        var extra = w.Write("BepInEx/plugins/Fixture/downloads/unused", "old");
        var source = Path.Combine(Path.GetDirectoryName(extra)!, "release.zip");
        File.Move(w.Zip(w.Payload()), source);
        var review = w.Review(source);
        Assert.Equal("BepInEx/plugins/Fixture/downloads/unused", Assert.Single(review.Changes, c => c.Extra).Path);
        review.Apply(cleanup: true);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(extra));
        Assert.Equal(InstallState.Matching, w.Review(source).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedConflictReplacementRestoresTheOriginalLayout(bool originallyFile)
    {
        using var w = new Workspace();
        const string asset = "BepInEx/plugins/Fixture/asset";
        const string child = asset + "/data/file";
        var old = w.Write(originallyFile ? asset : child, "original");
        var locked = w.Write("last.ini", "original settings");
        var archive = w.Zip(new Dictionary<string, byte[]> { [originallyFile ? child : asset] = [1], ["last.ini"] = [2] });
        var review = w.Review(archive);
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(Record.Exception(() => review.Apply(cleanup: true)) is IOException or UnauthorizedAccessException);
        Assert.Equal("original", File.ReadAllText(old));
        Assert.Equal("original settings", File.ReadAllText(locked));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(w.Game, "Servitor/staging")));
        review.Apply(cleanup: true);
        Assert.Equal(InstallState.Matching, w.Review(archive).State);
    }

    [Fact]
    public void OptionalCleanupRefusesAChangedExtra()
    {
        using var w = new Workspace();
        var extra = w.Write(Workspace.Preset, "before");
        var review = w.Review(w.Zip(w.Payload()));
        File.WriteAllText(extra, "new settings");
        Assert.Throws<IOException>(() => review.Apply(cleanup: true));
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
        Assert.Equal("new settings", File.ReadAllText(extra));
        review.Apply();
    }

    [Fact]
    public void ReadOnlyExtraReportsTheOriginalPathAndCanBeRetried()
    {
        using var w = new Workspace();
        var extra = new FileInfo(w.Write(Workspace.Preset, "keep"));
        extra.IsReadOnly = true;
        try
        {
            var archive = w.Zip(w.Payload());
            var review = w.Review(archive);
            var error = Assert.Throws<UnauthorizedAccessException>(() => review.Apply(cleanup: true));
            Assert.Contains(extra.Name, error.Message);
            Assert.Equal("keep", File.ReadAllText(extra.FullName));
            Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
            extra.IsReadOnly = false;
            review.Apply(cleanup: true);
            Assert.False(File.Exists(extra.FullName));
        }
        finally { if (File.Exists(extra.FullName)) extra.IsReadOnly = false; }
    }

    [Theory]
    [InlineData("BepInEx/plugins")]
    [InlineData("BepInEx/plugins/spt")]
    [InlineData("BepInEx/plugins/SPTushonka/nested")]
    [InlineData("Tools/nested")]
    public void InstallRejectsFileBlockersOutsideModCleanupFolders(string folder)
    {
        using var w = new Workspace();
        var blocker = w.Write(folder, "keep");
        var archive = w.Zip(new Dictionary<string, byte[]> { [$"{folder}/module.dll"] = [7] });
        var error = Assert.Throws<IOException>(() => w.Review(archive));
        Assert.Contains($"A file occupies the required folder: {folder}", error.Message);
        Assert.Equal("keep", File.ReadAllText(blocker));
    }

    [Theory]
    [InlineData("spt")]
    [InlineData("SPTushonka")]
    public void PatchInStockPluginFolderPreservesStockSiblings(string folder)
    {
        using var w = new Workspace();
        string root = $"BepInEx/plugins/{folder}";
        string target = $"{root}/module.dll";
        var stock = w.Write($"{root}/core.dll", "stock");
        w.Write(target, "old");
        w.Write("BepInEx/plugins/Fixture/old.dll", "old");
        var review = w.Review(w.Zip(new Dictionary<string, byte[]> { [target] = [7], [Workspace.Client] = [8] }));
        Assert.DoesNotContain(review.Changes, c => c.Path == $"{root}/core.dll");
        review.Apply(cleanup: true);
        Assert.Equal("stock", File.ReadAllText(stock));
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(Path.Combine(w.Game, target)));
        Assert.False(File.Exists(Path.Combine(w.Game, "BepInEx/plugins/Fixture/old.dll")));
    }

    [Fact]
    public void RevalidatesDiskAndArchiveBeforeMutating()
    {
        using var w = new Workspace();
        var source = w.Zip(w.Payload());
        var stale = w.Review(source);
        w.Write(Workspace.Server, "local");
        Assert.Throws<IOException>(() => stale.Apply());
        var imported = new ArchiveLibrary(w.Game).Import(source);
        var fresh = imported.Preview();
        File.Copy(w.Zip(w.Payload(true)), imported.Path, true);
        Assert.Throws<IOException>(() => fresh.Apply());
        Assert.Equal("local", File.ReadAllText(Path.Combine(w.Game, Workspace.Server)));
        Assert.False(File.Exists(Path.Combine(w.Game, Workspace.Client)));
    }

    [Fact]
    public void FailedUpdateRollsBackCleanupAndWrites()
    {
        using var w = new Workspace();
        var previousBackup = w.Write("Servitor/staging/previous/backups/local.txt", "saved");
        var old = w.Zip(w.Payload());
        w.Review(old).Apply();
        var next = w.Zip(w.Payload(true));
        var plan = w.Review(next);
        using (File.Open(Path.Combine(w.Game, Workspace.Server), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(Record.Exception(() => plan.Apply(cleanup: true)) is IOException or UnauthorizedAccessException);
        Assert.Equal(InstallState.Matching, w.Review(old).State);
        var stagingRoot = Path.Combine(w.Game, "Servitor/staging");
        Assert.Equal("previous", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(stagingRoot))));
        plan.Apply(cleanup: true);
        Assert.Equal(InstallState.Matching, w.Review(next).State);
        Assert.Equal("saved", File.ReadAllText(previousBackup));
    }

    [Theory]
    [InlineData("BepInEx/plugins")]
    [InlineData("Servitor")]
    public void PreventsTargetEscapeThroughJunction(string linkedFolder)
    {
        using var w = new Workspace();
        var source = w.Zip(w.Payload());
        var plan = w.Review(source);
        var junction = Path.GetFullPath(linkedFolder, w.Game);
        if (Directory.Exists(junction)) Directory.Move(junction, Path.Combine(w.Game, "before-junction"));
        Workspace.Run("cmd", "/d", "/c", "mklink", "/J", junction, w.Downloads);
        try { Assert.Throws<IOException>(() => plan.Apply()); }
        finally { Directory.Delete(junction); }
        Assert.Equal(source, Assert.Single(Directory.GetFiles(w.Downloads)));
    }
}
