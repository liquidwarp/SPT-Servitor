using Servitor.Core;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using Xunit;

namespace Servitor.Tests;

public sealed class DesktopTests
{
    [Fact, Trait("Category", "Desktop")]
    public async Task LaunchWaitsForHealthyServerBeforeStartingLauncher()
    {
        using var w = new Workspace();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        w.Write("SPT_Runtime/SPT_Data/configs/http.json", $$"""{"ip":"0.0.0.0","port":{{port}}}""");
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        // Windows Schannel needs a key it can reopen for server authentication.
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        w.Write("SPT_Runtime/user/certs/server.crt", cert.ExportCertificatePem());
        using var stop = new CancellationTokenSource();
        var health = ServeHealth();
        try
        {
            Workspace.Run("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(AppContext.BaseDirectory, "ExerciseDesktop.ps1"),
                Environment.GetEnvironmentVariable("SERVITOR_APP")!, w.Game, "-TestLaunch");
        }
        finally
        {
            stop.Cancel();
            try { await health; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task ServeHealth()
        {
            for (int poll = 1; ; poll++)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, stop.Token);
                using var reader = new StreamReader(tls);
                Assert.Equal("GET /health HTTP/1.1", await reader.ReadLineAsync(stop.Token));
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                var ready = File.Exists(Path.Combine(w.Game, "SPT_Runtime/ready"));
                var body = ready ? """{"status":"healthy"}""" : """{"status":"starting"}""";
                var response = $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}";
                await tls.WriteAsync(Encoding.ASCII.GetBytes(response), stop.Token);
                w.Write($"SPT_Runtime/poll-{poll}", "");
            }
        }
    }

    [Fact, Trait("Category", "Desktop"), SupportedOSPlatform("windows")]
    public void IncompleteRollbackStopsBatchAndKeepsBackupsVisibleAfterCloseRequest()
    {
        using var w = new Workspace();
        const string original = "tools/recovery/original-before-interrupted-uninstall.txt";
        var payload = new Dictionary<string, byte[]> { [original] = [1], ["last"] = [2] };
        // Keep the transaction active while the desktop test requests close.
        for (int i = 0; i < 512; i++) payload.Add($"tools/assets/{i:D4}.bin", [3]);
        foreach (var (path, bytes) in payload) File.WriteAllBytes(w.Write(path, ""), bytes);
        var first = Path.Combine(w.Downloads, "First.zip");
        File.Move(w.Zip(payload), first);
        File.Move(w.Zip(new Dictionary<string, byte[]> { ["next.ini"] = [1] }), Path.Combine(w.Downloads, "Next.zip"));
        w.Write("next.ini", "keep");

        // The first file can move out, but restoring it into this folder will fail.
        var folder = new DirectoryInfo(Path.GetDirectoryName(Path.Combine(w.Game, original))!);
        var originalAcl = folder.GetAccessControl();
        var acl = folder.GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
        using var locked = File.OpenRead(Path.Combine(w.Game, "last"));
        folder.SetAccessControl(acl);
        try
        {
            Workspace.Run("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(AppContext.BaseDirectory, "ExerciseDesktop.ps1"),
                Environment.GetEnvironmentVariable("SERVITOR_APP")!, w.Game, first, "-IncompleteRollback");
            var staging = Assert.Single(Directory.GetDirectories(Path.Combine(w.Game, "Servitor/staging")));
            Assert.Equal(payload[original], File.ReadAllBytes(Path.Combine(staging, "backups", original)));
            Assert.False(File.Exists(Path.Combine(w.Game, original)));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(w.Game, "next.ini")));
        }
        finally { folder.SetAccessControl(originalAcl); }
    }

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
        w.Write("SPT_Runtime/SPT.Server.exe", "server");
        var archive = w.Zip(w.Payload());
        if (!fromGame)
        {
            foreach (var (name, bytes) in new[] { ("Batch A.zip", new byte[] { 1 }), ("Batch B.zip", new byte[] { 2 }), ("Batch C.zip", new byte[] { 3 }) })
                File.Move(w.Zip(new Dictionary<string, byte[]> { ["batch.ini"] = bytes }), Path.Combine(w.Downloads, name));
            File.WriteAllText(Path.Combine(w.Downloads, "Damaged.zip"), "invalid");
            File.Move(w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = [9] }), Path.Combine(w.Downloads, "Partial.zip"));
            File.Move(w.Zip(new Dictionary<string, byte[]> { ["SPT_Runtime/user/mods/Other/Mod.dll"] = [8] }), Path.Combine(w.Downloads, "Server.zip"));
            File.Move(w.Zip(new Dictionary<string, byte[]> { ["occupied/file"] = [1] }), Path.Combine(w.Downloads, "Blocked.zip"));
            File.Move(w.Zip(new Dictionary<string, byte[]> {
                ["BepInEx/plugins/Transition/asset/first"] = [1], ["BepInEx/plugins/Transition/asset/second"] = [2],
                ["selected.ini"] = [3]
            }), Path.Combine(w.Downloads, "Transition.zip"));
            w.Write("BepInEx/plugins/Transition/asset", "original");
            w.Write("BepInEx/config/removed.cfg", "orphaned");
            w.Write("occupied", "keep");
            const string removal = "BepInEx/plugins/Removal/mod.ini";
            File.Move(w.Zip(new Dictionary<string, byte[]> { [removal] = "remove"u8.ToArray() }), Path.Combine(w.Downloads, "Removal.zip"));
            w.Write(removal, "remove");
            w.Write("BepInEx/plugins/Removal/UNLICENSE", "license");
            w.Write("BepInEx/plugins/Removal/old.ini", "old");
        }
        var executable = Environment.GetEnvironmentVariable("SERVITOR_APP")!;
        if (fromGame)
        {
            var archives = Directory.CreateDirectory(Path.Combine(w.Game, "Servitor/archives"));
            File.Move(w.Zip(new Dictionary<string, byte[]> {
                [Workspace.Client] = [9], ["BepInEx/config/packaged.json"] = [8]
            }), Path.Combine(archives.FullName, "previous.zip"));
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

    [Fact, Trait("Category", "Desktop")]
    public void ConfirmEditOrDeclineEachRenameBeforeStorage()
    {
        using var w = new Workspace();
        foreach (var name in new[] { "First", "Second", "Third" })
            File.Move(w.Zip(new Dictionary<string, byte[]> {
                [Workspace.Client] = Workspace.PluginDll("BepInEx.Core", name)
            }), Path.Combine(w.Downloads, name + ".zip"));
        File.Move(w.Zip(new Dictionary<string, byte[]> { ["assets/data.bin"] = [1] }), Path.Combine(w.Downloads, "Manual.zip"));
        File.Move(w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client] = Workspace.PluginDll("BepInEx.Core", "fixture"),
            [Workspace.Server] = Workspace.ServerDll("2.0.0")
        }), Path.Combine(w.Downloads, "Mixed.zip"));
        Workspace.Run("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(AppContext.BaseDirectory, "ExerciseDesktop.ps1"),
            Environment.GetEnvironmentVariable("SERVITOR_APP")!, w.Game, Path.Combine(w.Downloads, "Third.zip"), "-TestRename");
        Assert.Equal(["Edited.zip", "First-1.2.3.zip", "Manual-4.5.6.zip", "Mixed.zip", "Second.zip"],
            new ArchiveLibrary(w.Game).ListArchives());
        Assert.Equal(5, Directory.GetFiles(w.Downloads).Length);
    }

    [Fact, Trait("Category", "Desktop")]
    public void ClientOnlyInstallLeavesServerFilesForExplicitSelection()
    {
        using var w = new Workspace();
        var archive = w.Zip(w.Payload());
        Workspace.Run("powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            Path.Combine(AppContext.BaseDirectory, "ExerciseDesktop.ps1"),
            Environment.GetEnvironmentVariable("SERVITOR_APP")!, w.Game, archive, "-ClientOnly");
        Assert.Equal(InstallState.Matching, w.Review(archive).State);
    }
}
