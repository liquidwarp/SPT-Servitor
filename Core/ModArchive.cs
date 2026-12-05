using SharpCompress.Archives;
using SharpCompress.Common;

namespace Servitor.Core;

public readonly record struct FileFingerprint(long Size, uint Crc32)
{
    internal static FileFingerprint Read(string path)
    {
        using var file = File.OpenRead(path);
        var crc = new System.IO.Hashing.Crc32();
        crc.Append(file);
        return new(file.Length, crc.GetCurrentHashAsUInt32());
    }
}

internal sealed record Release(string Archive, IReadOnlyDictionary<string, FileFingerprint> Files, IReadOnlySet<string> Folders)
{
    internal bool SamePayload(Release other) => Folders.SetEquals(other.Folders) && Files.Count == other.Files.Count && Files.All(file =>
        other.Files.TryGetValue(file.Key, out var entry) && file.Value == entry);
}

internal static class ModArchive
{
    public static Release Inspect(string path)
    {
        path = Path.GetFullPath(path);
        GamePaths.CheckLinks(path);
        using var input = File.OpenRead(path);
        using var archive = ArchiveFactory.OpenArchive(input);
        return ReadManifest(path, archive);
    }

    private static Release ReadManifest(string path, IArchive archive)
    {
        if (archive.Type is not (ArchiveType.Zip or ArchiveType.SevenZip))
            throw new InvalidDataException("Select a ZIP or 7z archive.");

        var files = new Dictionary<string, FileFingerprint>(GamePaths.Comparer);
        var folders = new HashSet<string>(GamePaths.Comparer);
        foreach (var entry in archive.Entries)
        {
            var key = EntryPath(entry.Key, entry.IsDirectory);
            if (entry.IsEncrypted || entry.LinkTarget != null || (entry.Attrib.GetValueOrDefault() & 0x400) != 0)
                throw new InvalidDataException($"Encrypted or linked archive entry: {key}");
            if (entry.IsDirectory)
            {
                if (key.Length > 0) folders.Add(key);
                continue;
            }
            var crc = (uint)entry.Crc;
            if (crc == 0)
                throw new InvalidDataException($"Archive file requires a nonzero CRC-32: {key}");
            if (!files.TryAdd(key, new(entry.Size, crc)))
                throw new InvalidDataException($"Duplicate archive path: {key}");
        }
        if (files.Count == 0) throw new InvalidDataException("Archive contains no installable files.");
        foreach (var key in files.Keys.Concat(folders.ToArray()))
        {
            for (int slash = key.LastIndexOf('/'); slash >= 0; slash = key.LastIndexOf('/', slash - 1))
            {
                var parent = key[..slash];
                folders.Add(parent);
            }
        }
        foreach (var folder in folders)
            if (files.ContainsKey(folder))
                throw new InvalidDataException($"Invalid archive directory: {folder}");
        return new(path, files, folders);
    }

    private static string EntryPath(string? name, bool directory)
    {
        var path = (name ?? "").Replace('\\', '/');
        if (directory) path = path.TrimEnd('/');
        var parts = path.Split('/').Where(part => part != ".").ToArray();
        if (directory && parts.Length == 0) return ""; // Explicit archive root.
        return GamePaths.Validate(string.Join('/', parts));
    }

    internal static void Stage(Release release, IReadOnlyDictionary<string, string> destinations)
    {
        GamePaths.CheckLinks(release.Archive);
        using var input = File.OpenRead(release.Archive);
        using var archive = ArchiveFactory.OpenArchive(input);
        var current = ReadManifest(release.Archive, archive);
        if (!current.SamePayload(release)) throw new IOException("Archive contents changed. Import it again.");
        if (destinations.Count == 0) return;
        var targets = new Dictionary<string, string>(destinations, GamePaths.Comparer);
        if (archive.Type == ArchiveType.SevenZip)
        {
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                if (reader.Entry.IsDirectory || !targets.Remove(EntryPath(reader.Entry.Key, false), out var target)) continue;
                using var stream = reader.OpenEntryStream();
                using var output = new FileStream(target, FileMode.CreateNew);
                stream.CopyTo(output);
                if (targets.Count == 0) break;
            }
        }
        else
        {
            foreach (var entry in archive.Entries.Where(e => !e.IsDirectory))
            {
                if (!targets.Remove(EntryPath(entry.Key, false), out var target)) continue;
                using var stream = entry.OpenEntryStream();
                using var output = new FileStream(target, FileMode.CreateNew);
                stream.CopyTo(output);
            }
        }
        if (targets.Count != 0) throw new InvalidDataException("Archive entries missing during extraction.");
        foreach (var (path, staged) in destinations)
            if (FileFingerprint.Read(staged) != release.Files[path])
                throw new InvalidDataException($"Extracted contents differ from the archive header for {path}.");
    }
}
