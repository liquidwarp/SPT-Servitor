using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Servitor.Core;

internal sealed record InstalledPlugin(string Dll, string Id, string Name, string Version)
{
    internal static IReadOnlyList<InstalledPlugin> Read(string game, string dll)
    {
        var path = GamePaths.Target(game, dll);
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
