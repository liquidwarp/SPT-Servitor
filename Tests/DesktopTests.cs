using Servitor.Core;
using Xunit;

namespace Servitor.Tests;

public sealed class DesktopTests
{
    [Theory, Trait("Category", "Desktop")]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingDuringInstallFinishesTheTransaction(bool failInstall)
    {
        using var w = new Workspace();
        var files = Enumerable.Range(0, 512).ToDictionary(i => $"BepInEx/plugins/Fixture/assets/{i}.txt",
            i => BitConverter.GetBytes(i + 1));
        var archive = w.Zip(files);
        var firstPath = files.Keys.First();
        // Allow comparison and staging, then prevent replacement during commit.
        using var locked = failInstall ? File.OpenRead(w.Write(firstPath, "original")) : null;
        Workspace.Run("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(AppContext.BaseDirectory, "ExerciseDesktop.ps1"),
            Environment.GetEnvironmentVariable("SERVITOR_APP")!, w.Game, archive, "-CloseDuringInstall");
        if (failInstall)
        {
            Assert.Equal("original", File.ReadAllText(Path.Combine(w.Game, firstPath)));
            Assert.All(files.Keys.Skip(1), path => Assert.False(File.Exists(Path.Combine(w.Game, path))));
        }
        else Assert.Equal(InstallState.Matching, w.Review(archive).State);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(w.Game, "Servitor/staging")));
    }

    [Theory, Trait("Category", "Desktop")]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportReviewAndInstall(bool fromGame)
    {
        using var w = new Workspace();
        var archive = w.Zip(w.Payload());
        if (!fromGame)
        {
            foreach (var (name, bytes) in new[] { ("Batch A.zip", new byte[] { 1 }), ("Batch B.zip", new byte[] { 2 }), ("Batch C.zip", new byte[] { 3 }) })
                File.Move(w.Zip(new Dictionary<string, byte[]> { ["batch.ini"] = bytes }), Path.Combine(w.Downloads, name));
            File.WriteAllText(Path.Combine(w.Downloads, "Damaged.zip"), "invalid");
            File.Move(w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = [9] }), Path.Combine(w.Downloads, "Partial.zip"));
            File.Move(w.Zip(new Dictionary<string, byte[]> { ["occupied/file"] = [1] }), Path.Combine(w.Downloads, "Blocked.zip"));
            w.Write("occupied", "keep");
            const string removal = "BepInEx/plugins/Removal/mod.ini";
            File.Move(w.Zip(new Dictionary<string, byte[]> { [removal] = "remove"u8.ToArray() }), Path.Combine(w.Downloads, "Removal.zip"));
            w.Write(removal, "remove");
            w.Write("BepInEx/plugins/Removal/old.ini", "old");
        }
        var executable = Environment.GetEnvironmentVariable("SERVITOR_APP")!;
        if (fromGame)
        {
            var archives = Directory.CreateDirectory(Path.Combine(w.Game, "Servitor/archives"));
            File.Move(w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = [9] }), Path.Combine(archives.FullName, "previous.zip"));
            var copy = Path.Combine(w.Game, "Servitor.exe");
            File.Copy(executable, copy);
            executable = copy;
        }
        var args = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(AppContext.BaseDirectory, "ExerciseDesktop.ps1"), executable, w.Game, archive };
        if (fromGame) args.Add("-FromGameFolder");
        Workspace.Run("powershell.exe", args.ToArray());
        Assert.Equal(InstallState.Matching, w.Review(archive).State);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(w.Game, "Servitor/staging")));
    }
}
