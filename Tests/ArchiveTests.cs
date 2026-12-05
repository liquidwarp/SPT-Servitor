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
        var matches = library.Preview(update).ArchiveMatches;
        Assert.Equal([new ArchiveMatch(Path.GetFileName(update), 2, 0, true), new ArchiveMatch("previous.zip", 0, 1, false)], matches);

        var storedCopy = Path.Combine(folder, Path.GetFileNameWithoutExtension(update) + "-1.zip");
        Assert.DoesNotContain(library.Preview(storedCopy).ArchiveMatches, m => m.Name == Path.GetFileName(storedCopy));
        var unrelated = w.Zip(new Dictionary<string, byte[]> { ["different/file"] = [3] });
        Assert.Empty(library.Preview(unrelated).ArchiveMatches);
        var subset = w.Zip(new Dictionary<string, byte[]> { ["./new"] = [2] });
        Assert.Collection(library.Preview(subset).ArchiveMatches,
            m => Assert.Equal(new ArchiveMatch(Path.GetFileName(storedCopy), 1, 0, false), m),
            m => Assert.Equal(new ArchiveMatch(Path.GetFileName(update), 1, 0, false), m));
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
        Assert.Single(Directory.GetFiles(folder));

        using (File.Open(original, FileMode.Open, FileAccess.Read, FileShare.None))
            w.Review(source);
        File.Copy(w.Zip(w.Payload(true)), source, overwrite: true);
        w.Review(source);
        Assert.Equal(first, File.ReadAllBytes(original));
        Assert.Equal(first, File.ReadAllBytes(Path.Combine(folder, "example.mod-1.zip")));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(Path.Combine(folder, "example.mod-2.zip")));
        Assert.Equal(3, Directory.GetFiles(folder).Length);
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
        var sevenZip = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe");
        Workspace.Run(sevenZip, "a", "-t7z", output, Path.Combine(payload, "*"));
        var review = w.Review(output);
        review.Apply();
        Assert.Equal(w.Payload()[Workspace.Client], File.ReadAllBytes(Path.Combine(w.Game, Workspace.Client)));
        var repeated = w.Review(output);
        Assert.Equal(InstallState.Matching, repeated.State);
        Assert.True(Assert.Single(repeated.ArchiveMatches).SameFiles);
    }

}
