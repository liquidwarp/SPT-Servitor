using System.Reflection;
using System.Reflection.Emit;
using Servitor.Core;
using Xunit;

namespace Servitor.Tests;

public sealed class PluginConfigTests
{
    [Fact]
    public void AuditReportsOnlyConfigsOwnedExclusivelyByAbsentPlugins()
    {
        using var w = new Workspace();
        var library = new ArchiveLibrary(w.Game);
        var source = w.Zip(new Dictionary<string, byte[]> {
            [Workspace.Client] = PluginDll("BepInEx.Core", "fixture.client", "shared", "packaged", "BepInEx")
        });
        var imported = library.Import(source);
        imported.Preview().Apply();
        w.Write(Workspace.Config, "player settings");
        w.Write("BepInEx/config/shared.cfg", "in use");
        w.Write("BepInEx/config/BepInEx.cfg", "global settings");
        w.Write("BepInEx/config/unrelated.cfg", "unknown owner");
        const string packaged = "BepInEx/config/packaged.cfg";
        library.Preview(w.Zip(new Dictionary<string, byte[]> { [packaged] = [1] })).Apply();
        Assert.Empty(library.Audit().ExtraFiles);

        imported.Preview(DeploymentMode.Uninstall).Apply();
        File.Delete(source);
        var otherDll = w.Write("BepInEx/plugins/Renamed.dll", "");
        File.WriteAllBytes(otherDll, PluginDll("BepInEx", "shared"));
        var report = library.Audit();
        Assert.Empty(report.MissingFiles);
        Assert.Equal([Workspace.Config], report.ExtraFiles);
        using (File.Open(otherDll, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var locked = library.Audit();
            Assert.Empty(locked.ExtraFiles);
            Assert.Contains("BepInEx/plugins/Renamed.dll", Assert.Single(locked.Issues));
        }
        Assert.Empty(library.Audit().Issues);
        Assert.Equal([Workspace.Config], library.Audit().ExtraFiles);
        File.Delete(otherDll);
        Assert.Equal([Workspace.Config, "BepInEx/config/shared.cfg"], new ArchiveLibrary(w.Game).Audit().ExtraFiles);
    }

    [Theory]
    [InlineData(DeploymentMode.Install, Workspace.Client, "BepInEx")]
    [InlineData(DeploymentMode.Install, "BepInEx/plugins/Fixture/renamed.dll", "BepInEx.Core")]
    [InlineData(DeploymentMode.Uninstall, Workspace.Client, "BepInEx")]
    [InlineData(DeploymentMode.Uninstall, "BepInEx/plugins/Loose.dll", "BepInEx.Core")]
    public void InstalledPluginOffersItsDefaultConfig(DeploymentMode mode, string installed, string framework)
    {
        using var w = new Workspace();
        var bytes = PluginDll(framework, "fixture.client", "fixture.other", "../outside", "BepInEx", "CON");
        var dll = w.Write(installed, "");
        File.WriteAllBytes(dll, bytes);
        var config = w.Write(Workspace.Config, "player settings");
        const string other = "BepInEx/config/fixture.other.cfg";
        var kept = w.Write(other, "preserve");
        w.Write("BepInEx/config/BepInEx.cfg", "global settings");
        w.Write("BepInEx/outside.cfg", "unrelated");
        var payload = w.Payload();
        if (mode == DeploymentMode.Uninstall) payload[installed] = bytes;
        var review = Deployment.Preview(w.Game, w.Zip(payload), mode);
        var configs = review.Changes.Where(c => c.OptionalExtra && c.Path.EndsWith(".cfg")).ToArray();
        Assert.Equal(new[] { Workspace.Config, other }, configs.Select(c => c.Path));
        Assert.Contains("Client fixture 1.2.3", configs[0].PreviewText(false));
        review.Apply(payload.Keys, mode == DeploymentMode.Install && installed != Workspace.Client
            ? [installed, Workspace.Config] : [Workspace.Config]);
        Assert.False(File.Exists(config));
        Assert.Equal("preserve", File.ReadAllText(kept));
    }

    [Fact]
    public void SelectionRechecksTheConfigAndItsInstalledOwner()
    {
        using var w = new Workspace();
        var dll = w.Write(Workspace.Client, "");
        var plugin = PluginDll("BepInEx", "fixture.client");
        File.WriteAllBytes(dll, plugin);
        var config = w.Write(Workspace.Config, "local");
        var archive = w.Zip(w.Payload());
        var review = w.Review(archive);
        w.Write(Workspace.Config, "edited after review");
        Assert.Throws<IOException>(() => review.Apply([], [Workspace.Config]));
        review = w.Review(archive);
        File.WriteAllBytes(dll, PluginDll("BepInEx", "different.id"));
        Assert.Throws<IOException>(() => review.Apply([], [Workspace.Config]));
        File.WriteAllBytes(dll, plugin);
        review.Apply([], [Workspace.Config]);
        Assert.False(File.Exists(config));
        Assert.Equal(plugin, File.ReadAllBytes(dll));
    }

    [Fact]
    public void ConfigIsOptionalAndPackagedConfigsKeepTheirArchiveAction()
    {
        using var w = new Workspace();
        var plugin = PluginDll("BepInEx.Core", "fixture.client");
        var config = w.Write(Workspace.Config, "local");
        var archive = w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = plugin });
        Assert.DoesNotContain(w.Review(archive).Changes, c => c.Path == Workspace.Config);
        w.Review(archive).Apply();
        Assert.DoesNotContain(w.Review(archive).Changes, c => c.Path == Workspace.Config);
        var packaged = w.Zip(new Dictionary<string, byte[]> { [Workspace.Client] = [4], [Workspace.Config] = [3] });
        Assert.Equal(FileState.Different, Assert.Single(w.Review(packaged).Changes, c => c.Path == Workspace.Config).State);
        Deployment.Preview(w.Game, archive, DeploymentMode.Uninstall).Apply();
        Assert.Equal("local", File.ReadAllText(config));
    }

    // Emit an external attribute reference just as a plugin compiled against BepInEx would.
    private static byte[] PluginDll(string framework, params string[] ids)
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
            type.SetCustomAttribute(new CustomAttributeBuilder(constructor, [ids[i], "Client fixture", "1.2.3"]));
            type.CreateType();
        }
        using var stream = new MemoryStream();
        assembly.Save(stream);
        return stream.ToArray();
    }
}
