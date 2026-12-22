using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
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

    // Emit an external attribute reference just as a plugin compiled against BepInEx would.
    internal static byte[] PluginDll(string framework, params string[] ids) =>
        VersionedPluginDll(framework, "1.2.3", ids);

    internal static byte[] VersionedPluginDll(string framework, string version, params string[] ids)
    {
        var contract = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(framework), AssemblyBuilderAccess.Run);
        var attribute = contract.DefineDynamicModule(framework).DefineType("BepInEx.BepInPlugin",
            TypeAttributes.Public, typeof(Attribute));
        Type[] strings = [typeof(string), typeof(string), typeof(string)];
        attribute.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, strings)
            .GetILGenerator().Emit(OpCodes.Ret);
        var constructor = attribute.CreateType()!.GetConstructor(strings)!;
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Fixture"), typeof(object).Assembly);
        var module = assembly.DefineDynamicModule("Fixture");
        for (var i = 0; i < ids.Length; i++)
        {
            var type = module.DefineType("Plugin" + i, TypeAttributes.Public);
            type.SetCustomAttribute(new CustomAttributeBuilder(constructor, [ids[i], "Client fixture", version]));
            type.CreateType();
        }
        using var stream = new MemoryStream();
        assembly.Save(stream);
        return stream.ToArray();
    }

    internal static byte[] ServerDll(string? version, bool mod = true)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Fixture") { Version = new(3, 2, 1, 0) }, typeof(object).Assembly);
        if (version != null)
        {
            var ctor = typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!;
            assembly.SetCustomAttribute(new CustomAttributeBuilder(ctor, [version]));
        }
        var type = assembly.DefineDynamicModule("Fixture").DefineType("Metadata", TypeAttributes.Public);
        if (mod)
        {
            var contract = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SPTarkov.Server.Core"), AssemblyBuilderAccess.Run);
            var metadata = contract.DefineDynamicModule("Core").DefineType("SPTarkov.Server.Core.Models.Spt.Mod.IModMetadata",
                TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
            type.AddInterfaceImplementation(metadata.CreateType()!);
        }
        type.CreateType();
        using var stream = new MemoryStream();
        assembly.Save(stream);
        return stream.ToArray();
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
