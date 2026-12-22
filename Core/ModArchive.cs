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

internal sealed record Release(string Archive, IReadOnlyDictionary<string, FileFingerprint> ArchiveFiles,
    IReadOnlySet<string> ArchiveFolders, IReadOnlyDictionary<string, FileFingerprint> Files, IReadOnlySet<string> Folders)
{
    // Archive is the file to read. Protect the original download even after storing a renamed copy.
    internal string SourcePath { get; init; } = Archive;

    internal IReadOnlySet<string> EmptyFolders { get; } = Folders
        .Except(Files.Keys.Concat(Folders).SelectMany(GamePaths.Parents), GamePaths.Comparer)
        .ToHashSet(GamePaths.Comparer);

    internal bool HasFilesUnder(string root) =>
        Folders.Contains(root) && Files.Keys.Any(path => GamePaths.Under(path, root));

    internal bool SamePayload(Release other) => ArchiveFolders.SetEquals(other.ArchiveFolders) &&
        ArchiveFiles.Count == other.ArchiveFiles.Count && ArchiveFiles.All(file =>
            other.ArchiveFiles.TryGetValue(file.Key, out var entry) && file.Value == entry);
}

internal static class ModArchive
{
    // SharpCompress grows the LZMA2 history on demand for large mod archives.
    static ModArchive() => DictionarySizeLimits.Lzma2 = 1L << 30;

    public static Release Inspect(FileStream input)
    {
        using var archive = ArchiveFactory.OpenArchive(input, new SharpCompress.Readers.ReaderOptions { LeaveStreamOpen = true });
        return ReadManifest(input.Name, archive);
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
            folders.UnionWith(GamePaths.Parents(key));
        foreach (var folder in folders)
            if (files.ContainsKey(folder))
                throw new InvalidDataException($"Invalid archive directory: {folder}");
        var licenses = files.Keys.Where(GamePaths.IsLicenseFile).ToArray();
        if (licenses.Length == 0) return new(path, files, folders, files, folders);

        var installFiles = new Dictionary<string, FileFingerprint>(files, GamePaths.Comparer);
        foreach (var license in licenses) installFiles.Remove(license);
        if (installFiles.Count == 0) throw new InvalidDataException("Archive contains no installable files.");

        // Drop folders used only by licenses, preserving other files and explicit empty folders.
        var installFolders = new HashSet<string>(folders, GamePaths.Comparer);
        installFolders.ExceptWith(licenses.SelectMany(GamePaths.Parents));
        foreach (var key in installFiles.Keys.Concat(installFolders.ToArray()))
            installFolders.UnionWith(GamePaths.Parents(key));
        return new(path, files, folders, installFiles, installFolders);
    }

    private static string EntryPath(string? name, bool directory)
    {
        var path = (name ?? "").Replace('\\', '/');
        if (directory) path = path.TrimEnd('/');
        var parts = path.Split('/').Where(part => part != ".").ToArray();
        if (directory && parts.Length == 0) return ""; // Explicit archive root.
        return GamePaths.Validate(string.Join('/', parts));
    }

    internal static void Stage(Release release, string staging, IReadOnlyDictionary<string, string> destinations)
    {
        GamePaths.CheckLinks(release.Archive);
        using var input = File.OpenRead(release.Archive);
        using var archive = ArchiveFactory.OpenArchive(input);
        var current = ReadManifest(release.Archive, archive);
        if (!current.SamePayload(release)) throw new IOException("Archive contents changed. Import it again.");
        if (destinations.Count == 0) return;
        if (archive.Type == ArchiveType.SevenZip)
        {
            var entries = new List<(string Name, string Target, long Size)>(destinations.Count);
            foreach (var entry in archive.Entries)
            {
                if (!entry.IsDirectory && destinations.TryGetValue(EntryPath(entry.Key, false), out var target))
                    entries.Add((entry.Key!, target, entry.Size));
            }
            SevenZip.Extract(release.Archive, staging, entries);
        }
        else
        {
            foreach (var entry in archive.Entries.Where(e => !e.IsDirectory))
            {
                if (!destinations.TryGetValue(EntryPath(entry.Key, false), out var target)) continue;
                using var stream = entry.OpenEntryStream();
                using var output = new FileStream(target, FileMode.CreateNew);
                stream.CopyTo(output);
            }
        }
        foreach (var (path, staged) in destinations)
            if (FileFingerprint.Read(staged) != release.Files[path])
                throw new InvalidDataException($"Extracted contents differ from the archive header for {path}.");
    }
}
