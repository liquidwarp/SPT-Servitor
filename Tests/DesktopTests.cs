using Servitor.Core;
using Xunit;

namespace Servitor.Tests;

public sealed class DesktopTests
{
    [Theory, Trait("Category", "Desktop")]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportReviewAndInstall(bool fromGame)
    {
        using var w = new Workspace();
        var archive = w.Zip(w.Payload());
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
