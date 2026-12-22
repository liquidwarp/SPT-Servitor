using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Servitor.Core;

internal sealed record InstalledPlugin(string Dll, string Id, string Name, string Version)
{
    internal string ConfigPath => $"BepInEx/config/{Id}.cfg";

    internal static bool IsPluginDll(string path) => GamePaths.Under(path, "BepInEx/plugins") &&
        path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<string> ReadArchiveConfigs(Release release)
    {
        var configs = new HashSet<string>(GamePaths.Comparer);
        VisitArchiveDlls(release, IsPluginDll, (path, dll) =>
        {
            foreach (var plugin in ReadFile(path, dll)) configs.Add(plugin.ConfigPath);
        });
        return configs.ToArray();
    }

    internal static void VisitArchiveDlls(Release release, Func<string, bool> include, Action<string, string> visit)
    {
        var dlls = release.Files.Keys.Where(include).ToArray();
        if (dlls.Length == 0) return;
        var staging = Directory.CreateTempSubdirectory("Servitor-");
        try
        {
            var targets = new Dictionary<string, string>(GamePaths.Comparer);
            foreach (var dll in dlls) targets.Add(dll, Path.Combine(staging.FullName, $"{targets.Count}.dll"));
            ModArchive.Stage(release, staging.FullName, targets);
            foreach (var (dll, path) in targets) visit(path, dll);
        }
        finally { staging.Delete(true); }
    }

    internal static IReadOnlyList<InstalledPlugin> Read(string game, string dll, Action<string>? unreadable = null)
    {
        var path = GamePaths.Target(game, dll);
        try { return ReadFile(path, dll); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            unreadable?.Invoke(dll);
            return [];
        }
    }

    internal static IReadOnlyList<InstalledPlugin> ReadFile(string path, string dll)
    {
        var plugins = new List<InstalledPlugin>();
        try
        {
            using var file = File.OpenRead(path);
            using var pe = new PEReader(file);
            if (!pe.HasMetadata) return plugins;
            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.CustomAttributes)
            {
                var attribute = reader.GetCustomAttribute(handle);
                if (attribute.Parent.Kind != HandleKind.TypeDefinition ||
                    attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                var ctor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (ctor.Parent.Kind != HandleKind.TypeReference) continue;
                var type = reader.GetTypeReference((TypeReferenceHandle)ctor.Parent);
                if (!reader.StringComparer.Equals(type.Name, "BepInPlugin") ||
                    !reader.StringComparer.Equals(type.Namespace, "BepInEx") ||
                    type.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
                var assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
                if (reader.GetString(assembly.Name) is not ("BepInEx" or "BepInEx.Core")) continue;
                var owner = reader.GetTypeDefinition((TypeDefinitionHandle)attribute.Parent);
                if ((owner.Attributes & TypeAttributes.Abstract) != 0) continue;

                var value = reader.GetBlobReader(attribute.Value);
                if (value.ReadUInt16() != 1) continue;
                var id = value.ReadSerializedString();
                var name = value.ReadSerializedString();
                var version = value.ReadSerializedString();
                if (id is not { Length: > 0 and <= 251 } || name == null || version == null ||
                    id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')) ||
                    GamePaths.Comparer.Equals(id, "BepInEx")) continue;
                // Valid GUID characters can still form a reserved Windows filename (e.g. CON.cfg).
                try { GamePaths.Validate(id + ".cfg"); }
                catch (InvalidDataException) { continue; }
                plugins.Add(new(dll, id, name, version));
            }
        }
        catch (BadImageFormatException)
        {
            // A native or invalid image cannot load as a managed BepInEx plugin.
        }
        return plugins;
    }
}
