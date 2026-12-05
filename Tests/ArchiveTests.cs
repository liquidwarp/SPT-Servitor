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
        Assert.Equal(InstallState.Matching, w.Review(output).State);
    }

}
