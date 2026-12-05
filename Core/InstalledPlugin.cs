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
        var dlls = release.Files.Keys.Where(IsPluginDll).ToArray();
        if (dlls.Length == 0) return [];
        var staging = Directory.CreateTempSubdirectory("Servitor-");
        try
        {
            var targets = new Dictionary<string, string>(GamePaths.Comparer);
            foreach (var dll in dlls) targets.Add(dll, Path.Combine(staging.FullName, $"{targets.Count}.dll"));
            ModArchive.Stage(release, staging.FullName, targets);
            return targets.SelectMany(pair => ReadFile(pair.Value, pair.Key))
                .Select(plugin => plugin.ConfigPath).Distinct(GamePaths.Comparer).ToArray();
        }
        finally { staging.Delete(true); }
    }

    internal static void ExcludeInstalledConfigs(string game, HashSet<string> configs)
    {
        if (configs.Count == 0) return;
        var folder = GamePaths.Target(game, "BepInEx/plugins");
        if (!Directory.Exists(folder)) return;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(folder, "*.dll", options))
        {
            var dll = Path.GetRelativePath(game, file).Replace('\\', '/');
            foreach (var plugin in Read(game, dll)) configs.Remove(plugin.ConfigPath);
            if (configs.Count == 0) break;
        }
    }

    internal static IReadOnlyList<InstalledPlugin> Read(string game, string dll) =>
        ReadFile(GamePaths.Target(game, dll), dll);

    private static IReadOnlyList<InstalledPlugin> ReadFile(string path, string dll)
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
        catch (Exception e) when (e is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            // Optional metadata discovery also encounters native, damaged and locked DLLs.
        }
        return plugins;
    }
}
