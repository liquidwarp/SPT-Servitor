using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using SharpCompress.Common;

namespace Servitor.Core;

public sealed record ArchiveNameSuggestion(string Original, string Suggested,
    IReadOnlyList<(string Dll, string Version, bool IsServer)> Conflicts);

internal static class ArchiveVersion
{
    private const string VersionPattern =
        @"[vV]?(?<number>[0-9]+(?:\.[0-9]+){1,3})(?<tag>-[a-zA-Z0-9-]+(?:\.[a-zA-Z0-9-]+)*)?(?:\+[a-zA-Z0-9.-]+)?\z";
    private static readonly Regex VersionSuffix = new(VersionPattern, RegexOptions.NonBacktracking);
    private static readonly Regex VersionValue = new(@"\A" + VersionPattern, RegexOptions.NonBacktracking);

    internal static ArchiveNameSuggestion? SuggestName(Release release)
    {
        var original = Path.GetFileName(release.Archive);
        var stem = Path.GetFileNameWithoutExtension(original);
        if (VersionSuffix.IsMatch(stem)) return null;

        var detected = DetectVersions(release);
        if (detected.Count == 0) return new(original, original, []);

        var version = detected.First().Version;
        if (detected.Any(item => item.Version != version))
        {
            var conflicts = detected.OrderBy(item => item.IsServer)
                .ThenBy(item => item.Dll, GamePaths.Comparer).ThenBy(item => item.Version, StringComparer.Ordinal).ToArray();
            return new(original, original, conflicts);
        }

        var name = $"{stem}-{version}{Path.GetExtension(original)}";
        return new(original, name.Length <= 255 ? name : original, []);
    }

    private static HashSet<(string Dll, string Version, bool IsServer)> DetectVersions(Release release)
    {
        var versions = new HashSet<(string, string, bool)>();
        try
        {
            InstalledPlugin.VisitArchiveDlls(release, IsCandidate, CollectVersions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or SharpCompressException or NotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Optional metadata must never be required to store a valid archive.
            return [];
        }

        return versions;

        void CollectVersions(string path, string dll)
        {
            if (GamePaths.IsServerMod(dll))
            {
                if (ServerVersion(path) is { } version) versions.Add((dll, version, true));
                return;
            }

            foreach (var plugin in InstalledPlugin.ReadFile(path, dll))
                if (Normalize(plugin.Version) is { } version) versions.Add((dll, version, false));
        }
    }

    private static bool IsCandidate(string path) => InstalledPlugin.IsPluginDll(path) ||
        (GamePaths.IsServerMod(path) && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));

    private static string? Normalize(string value)
    {
        var match = VersionValue.Match(value);
        if (!match.Success || !Version.TryParse(match.Groups["number"].Value, out var version)) return null;
        return (version.Revision == 0 ? version.ToString(3) : version.ToString()) + match.Groups["tag"].Value;
    }

    private static string? ServerVersion(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            using var pe = new PEReader(file);
            if (!pe.HasMetadata) return null;
            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly || !reader.TypeDefinitions.Any(handle => ImplementsModMetadata(reader, handle)))
                return null;

            return ReadAssemblyVersion(reader);
        }
        catch (BadImageFormatException)
        {
            // A native or invalid DLL cannot implement the server mod contract.
            return null;
        }
    }

    private static string? ReadAssemblyVersion(MetadataReader reader)
    {
        var assembly = reader.GetAssemblyDefinition();
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var ctor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (ctor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)ctor.Parent);
            if (!reader.StringComparer.Equals(type.Namespace, "System.Reflection") ||
                !reader.StringComparer.Equals(type.Name, nameof(AssemblyInformationalVersionAttribute))) continue;
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() == 1 && blob.ReadSerializedString() is { } value && Normalize(value) is { } version)
                return version;
        }
        return assembly.Version == new Version(0, 0, 0, 0) ? null : Normalize(assembly.Version.ToString());
    }

    private static bool ImplementsModMetadata(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        if ((type.Attributes & TypeAttributes.Abstract) != 0) return false;
        foreach (var implementation in type.GetInterfaceImplementations())
        {
            var contract = reader.GetInterfaceImplementation(implementation).Interface;
            if (contract.Kind != HandleKind.TypeReference) continue;
            var reference = reader.GetTypeReference((TypeReferenceHandle)contract);
            if (reader.StringComparer.Equals(reference.Name, "IModMetadata") &&
                reader.StringComparer.Equals(reference.Namespace, "SPTarkov.Server.Core.Models.Spt.Mod")) return true;
        }
        return false;
    }
}
