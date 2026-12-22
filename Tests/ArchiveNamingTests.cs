using Servitor.Core;
using Xunit;

namespace Servitor.Tests;

public sealed class ArchiveNamingTests
{
    [Fact]
    public async Task RenameOnlyAffectsTheCopyAndUsesExistingCollisionRules()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var source = Path.Combine(w.Downloads, "Fixture.zip");
        File.Move(w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client] = Workspace.PluginDll("BepInEx", "first", "second"),
            [Workspace.Server] = Workspace.ServerDll("1.2.3+abc123"),
            ["SPT_Runtime/user/mods/Fixture/Dependency.dll"] = Workspace.ServerDll("8.9.0", mod: false)
        }), source);
        var original = File.ReadAllBytes(source);
        w.Write("Servitor/archives/Custom.zip", "occupied");
        var imported = await library.ImportAsync(source, proposal =>
        {
            Assert.Equal("Fixture.zip", proposal.Original);
            Assert.Equal("Fixture-1.2.3.zip", proposal.Suggested);
            Assert.Empty(proposal.Conflicts);
            Assert.Equal(["Custom.zip"], library.ListArchives());
            return Task.FromResult<string?>("Custom.zip");
        });
        Assert.Equal(library.StoredArchivePath("Custom-1.zip"), imported.Path);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(original, File.ReadAllBytes(imported.Path));
        await library.ImportAsync(source, _ => Task.FromResult<string?>("Custom.zip"));
        await library.ImportAsync(imported.Path, _ => throw new Exception("Prompted for a stored copy"));
        Assert.Equal(2, library.ListArchives().Count);
        imported.Preview().Apply();
        Assert.Equal(InstallState.Matching, imported.Preview().State);
    }

    [Theory]
    [InlineData("2.4.1-beta.2+abc123", "2.4.1-beta.2")]
    [InlineData(null, "3.2.1")]
    public async Task ServerModUsesInformationalThenAssemblyVersion(string? version, string expected)
    {
        using var w = new Workspace();
        var payload = Directory.CreateDirectory(Path.Combine(w.Downloads, "payload")).FullName;
        var dll = Path.Combine(payload, Workspace.Server);
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        File.WriteAllBytes(dll, Workspace.ServerDll(version));
        var source = Path.Combine(w.Downloads, "Server.7z");
        Workspace.Run(SevenZip.FindExecutable(), "a", source, Path.Combine(payload, "*"));
        var library = new ArchiveLibrary(w.Game);
        var imported = await library.ImportAsync(source, proposal => Task.FromResult<string?>(proposal.Suggested));
        Assert.Equal(library.StoredArchivePath($"Server-{expected}.7z"), imported.Path);
    }

    [Fact]
    public async Task DecliningKeepsTheOriginalNameWithUnrelatedDllsPresent()
    {
        using var w = new Workspace();
        var files = w.Payload();
        files[Workspace.Client] = Workspace.PluginDll("BepInEx.Core", "fixture");
        var source = Path.Combine(w.Downloads, "Fixture-main.zip");
        File.Move(w.Zip(files), source);
        var library = new ArchiveLibrary(w.Game);
        string? proposed = null;
        await library.ImportAsync(source, proposal =>
        {
            Assert.Empty(proposal.Conflicts);
            proposed = proposal.Suggested;
            return Task.FromResult<string?>(null);
        });
        Assert.Equal("Fixture-main-1.2.3.zip", proposed);
        Assert.Equal(["Fixture-main.zip"], library.ListArchives());
    }

    [Theory]
    [InlineData("Fixture-v1.3.2.zip")]
    [InlineData("Fixture_2.0.0-beta.1.zip")]
    [InlineData("Fixture 1.2.3.4.zip")]
    [InlineData("Fixture1.3.zip")]
    public async Task SkipsNamesWithVersionSuffix(string name)
    {
        using var w = new Workspace();
        var source = Path.Combine(w.Downloads, name);
        File.Move(w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client] = Workspace.PluginDll("BepInEx.Core", "fixture")
        }), source);
        var library = new ArchiveLibrary(w.Game);
        await library.ImportAsync(source, _ => throw new Exception("Unexpected rename proposal"));
        Assert.Equal([name], library.ListArchives());
    }

    [Fact]
    public async Task CanEnterNameWhenClientAndServerVersionsConflict()
    {
        using var w = new Workspace();
        var source = w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client] = Workspace.PluginDll("BepInEx.Core", "fixture"),
            [Workspace.Server] = Workspace.ServerDll("2.0.0")
        });
        var library = new ArchiveLibrary(w.Game);
        var imported = await library.ImportAsync(source, proposal =>
        {
            Assert.Equal(proposal.Original, proposal.Suggested);
            Assert.Equal([(Workspace.Client, "1.2.3", false), (Workspace.Server, "2.0.0", true)], proposal.Conflicts);
            return Task.FromResult<string?>("Manual-2.0.0.zip");
        });
        Assert.Equal(library.StoredArchivePath("Manual-2.0.0.zip"), imported.Path);
    }

    [Fact]
    public async Task ConflictingPluginsListEachDllAndVersionOnce()
    {
        using var w = new Workspace();
        const string other = "BepInEx/plugins/Fixture/Other.dll";
        var source = w.Zip(new Dictionary<string, byte[]> {
            [other] = Workspace.VersionedPluginDll("BepInEx.Core", "2.0.0-beta.1+abc123", "other"),
            [Workspace.Client] = Workspace.PluginDll("BepInEx.Core", "first", "second")
        });
        var library = new ArchiveLibrary(w.Game);
        ArchiveNameSuggestion? prompt = null;
        var imported = await library.ImportAsync(source, proposal =>
        {
            prompt = proposal;
            return Task.FromResult<string?>(null);
        });
        Assert.NotNull(prompt);
        Assert.Equal([(Workspace.Client, "1.2.3", false), (other, "2.0.0-beta.1", false)], prompt.Conflicts);
        Assert.Equal(library.StoredArchivePath(Path.GetFileName(source)), imported.Path);
    }

    [Fact]
    public async Task CanKeepOriginalNameWithoutModMetadata()
    {
        using var w = new Workspace();
        var source = w.Zip(new Dictionary<string, byte[]> { ["assets/data.bin"] = [1] });
        var library = new ArchiveLibrary(w.Game);
        string? proposed = null;
        var imported = await library.ImportAsync(source, proposal =>
        {
            Assert.Empty(proposal.Conflicts);
            proposed = proposal.Suggested;
            return Task.FromResult<string?>(null);
        });
        var original = Path.GetFileName(source);
        Assert.Equal(original, proposed);
        Assert.Equal(library.StoredArchivePath(original), imported.Path);
        await library.ImportAsync(imported.Path, _ => throw new Exception("Prompted again for a stored copy"));
    }

    [Fact]
    public async Task RenamedCopyCanBeInstalledAfterMovingDownload()
    {
        using var w = new Workspace();
        var plugin = Workspace.PluginDll("BepInEx.Core", "fixture");
        var source = w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = plugin });
        var library = new ArchiveLibrary(w.Game);
        var imported = await library.ImportAsync(source, _ => Task.FromResult<string?>("Edited.zip"));
        var review = imported.Preview();
        File.Move(source, source + ".moved");

        review.Apply();
        Assert.Equal(library.StoredArchivePath("Edited.zip"), imported.Path);
        Assert.Equal(plugin, File.ReadAllBytes(Path.Combine(w.Game, Workspace.Client)));
    }

    [Theory]
    [InlineData("../escape.zip")]
    [InlineData(@"a\b.zip")]
    [InlineData("CON.zip")]
    [InlineData(".zip")]
    [InlineData("other.7z")]
    [InlineData("other:stream.zip")]
    public async Task RejectsUnsafeOrMismatchedEdits(string edit)
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var source = w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client] = Workspace.PluginDll("BepInEx.Core", "fixture")
        });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            library.ImportAsync(source, _ => Task.FromResult<string?>(edit)));
        Assert.Empty(library.ListArchives());
    }
}
