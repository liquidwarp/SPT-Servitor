using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Servitor.Core;

using Xunit;

namespace Servitor.Tests;

public sealed class Workspace : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("ServitorTest-");
    public string Game => Path.Combine(root.FullName, "game");

    public string Downloads => Path.Combine(root.FullName, "downloads");
    public const string Client = "BepInEx/plugins/Fixture/Client.dll";
    public const string Server = "SPT_Runtime/user/mods/Fixture/Server.dll";
    public const string Config = "BepInEx/config/fixture.client.cfg";
    public const string OldData = "SPT_Runtime/user/mods/Fixture/old.json";
    public const string Preset = "SPT_Runtime/user/mods/Fixture/presets/player.json";

    public Workspace()
    {
        Directory.CreateDirectory(Game);
        Directory.CreateDirectory(Downloads);
        Write("EscapeFromTarkov.exe", "");
        Directory.CreateDirectory(Path.Combine(Game, "BepInEx"));
    }

    public string Write(string relative, string contents)
    {
        var path = Path.Combine(Game, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }

    public Dictionary<string, byte[]> Payload(bool update = false)
    {
        // Opaque bytes deliberately contain no loadable .NET metadata.
        byte[] dll = update ? [3, 4] : [1, 2];
        var files = new Dictionary<string, byte[]>
        {
            [update ? "BepInEx/plugins/Fixture/v2/Client.dll" : Client] = dll,
            [Server] = dll,
            ["BepInEx/config/packaged.json"] = Encoding.UTF8.GetBytes(update ? "v2" : "v1")
        };
        if (!update) files.Add(OldData, "old"u8.ToArray());
        return files;
    }

    public string Zip(IEnumerable<KeyValuePair<string, byte[]>> entries, string prefix = "")
    {
        var path = Path.Combine(Downloads, Guid.NewGuid() + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            using var entry = zip.CreateEntry(prefix + name).Open();
            entry.Write(bytes);
        }
        return path;
    }

    public static string Run(string executable, params string[] args)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(90000)) { process.Kill(true); throw new TimeoutException(executable); }
        Assert.True(process.ExitCode == 0, output.Result + error.Result);
        return output.Result;
    }

    public Deployment Review(string archive) => Deployment.Preview(Game, archive);
    public void Dispose() => root.Delete(true);
}
