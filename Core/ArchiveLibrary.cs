using SharpCompress.Common;

namespace Servitor.Core;

public sealed record ArchiveMatch(string Name, int Unchanged, int Changed, bool SameFiles);
public enum ArchiveStatus { Installed, PartiallyInstalled, Uninstalled, UnreadableArchive, StatusUnavailable }

public sealed record StoredArchive(string Name, ArchiveStatus Status)
{
    public string StatusText => Status switch
    {
        ArchiveStatus.PartiallyInstalled => "Partially installed",
        ArchiveStatus.UnreadableArchive => "Unreadable archive",
        ArchiveStatus.StatusUnavailable => "Status unavailable",
        _ => Status.ToString()
    };
    public override string ToString() => Name;
}

public sealed record AuditReport(int ArchivesChecked, IReadOnlyList<string> MissingFiles,
    IReadOnlyList<string> ExtraFiles, IReadOnlyList<string> UnreadableArchives)
{
    public IReadOnlyList<StoredArchive> Archives { get; init; } = [];
}

public sealed class ImportedArchive
{
    private readonly string game;
    private readonly Release release;
    private readonly IReadOnlyList<ArchiveMatch> matches;

    internal ImportedArchive(string game, Release release, IReadOnlyList<ArchiveMatch> matches)
    {
        this.game = game;
        this.release = release;
        this.matches = matches;
    }

    public string Path => release.Archive;
    public Deployment Preview(DeploymentMode mode = DeploymentMode.Install) => Deployment.Compare(game, release, matches, mode);
}

public sealed class ArchiveLibrary
{
    private sealed record StoredManifest(Release Release, long Length, DateTime LastWriteTimeUtc)
    {
        public StoredManifest(Release release, FileInfo file) : this(release, file.Length, file.LastWriteTimeUtc) { }

        private IReadOnlyList<string>? pluginConfigs;
        public IReadOnlyList<string> PluginConfigs(string archivePath) =>
            pluginConfigs ??= InstalledPlugin.ReadArchiveConfigs(Release with { Archive = archivePath });
    }

    private readonly Dictionary<string, StoredManifest> manifests = new(GamePaths.Comparer);
    private int archiveRevision;
    public int ArchiveRevision => Volatile.Read(ref archiveRevision);
    public string Game { get; }
    public IReadOnlyList<string> UnreadableArchives { get; }

    public ArchiveLibrary(string game)
    {
        SevenZip.FindExecutable();
        Game = GamePaths.GameRoot(game);
        UnreadableArchives = StoredFiles().Where(file => ReadStoredManifest(file) == null)
            .Select(file => file.Name).ToArray();
    }

    private IEnumerable<FileInfo> StoredFiles()
    {
        var folder = new DirectoryInfo(GamePaths.Target(Game, Deployment.ArchivesFolder));
        return folder.Exists ? folder.EnumerateFiles().OrderBy(file => file.Name, GamePaths.Comparer) : [];
    }

    public IReadOnlyList<string> ListArchives() => StoredFiles().Select(file => file.Name).ToArray();

    public string StoredArchivePath(string name)
    {
        if (Path.GetFileName(name) != name) throw new ArgumentException("Select a stored archive filename.", nameof(name));
        return GamePaths.Target(Game, $"{Deployment.ArchivesFolder}/{name}");
    }

    public void DeleteStoredArchive(string name)
    {
        var path = StoredArchivePath(name);
        lock (manifests)
        {
            File.Delete(path);
            Interlocked.Increment(ref archiveRevision);
            manifests.Remove(name);
        }
    }

    private readonly record struct InstalledFile(bool Missing, FileFingerprint? Fingerprint);

    public IReadOnlyList<StoredArchive> ListArchiveStatuses() => CompareArchives(new(GamePaths.Comparer));

    private List<StoredArchive> CompareArchives(Dictionary<string, InstalledFile> installed,
        Action<FileInfo, StoredManifest, ArchiveStatus>? onCompared = null)
    {
        var archives = new List<StoredArchive>();
        foreach (var file in StoredFiles())
        {
            if (ReadStoredManifest(file) is not { } manifest)
            {
                archives.Add(new(file.Name, ArchiveStatus.UnreadableArchive));
                continue;
            }
            var release = manifest.Release;
            int present = 0, matching = 0;
            bool unavailable = false;
            foreach (var (path, expected) in release.Files)
            {
                if (!installed.TryGetValue(path, out var actual))
                    installed[path] = actual = CheckInstalledFile(path);
                if (actual.Missing) continue;
                present++;
                if (actual.Fingerprint == null) unavailable = true;
                else if (actual.Fingerprint == expected) matching++;
            }
            var status = unavailable ? ArchiveStatus.StatusUnavailable :
                present == 0 ? ArchiveStatus.Uninstalled :
                matching == release.Files.Count ? ArchiveStatus.Installed : ArchiveStatus.PartiallyInstalled;
            archives.Add(new(file.Name, status));
            onCompared?.Invoke(file, manifest, status);
        }
        return archives;
    }

    private InstalledFile CheckInstalledFile(string relative)
    {
        try
        {
            var path = GamePaths.Target(Game, relative);
            if (File.GetAttributes(path).HasFlag(FileAttributes.Directory)) return new(true, null);
            return new(false, FileFingerprint.Read(path));
        }
        catch (FileNotFoundException) { return new(true, null); }
        catch (DirectoryNotFoundException) { return new(true, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new(false, null); }
    }

    public AuditReport Audit()
    {
        var installed = new Dictionary<string, InstalledFile>(GamePaths.Comparer);
        var modFolders = new HashSet<string>(GamePaths.Comparer);
        var missing = new SortedSet<string>(GamePaths.Comparer);
        var uninstalled = new List<(string Path, StoredManifest Manifest)>();
        var archives = CompareArchives(installed, (file, manifest, status) =>
        {
            if (status == ArchiveStatus.Uninstalled)
                uninstalled.Add((file.FullName, manifest));
            if (status is ArchiveStatus.Installed or ArchiveStatus.PartiallyInstalled)
            {
                missing.UnionWith(manifest.Release.Files.Keys.Where(path => installed[path].Missing));
                modFolders.UnionWith(manifest.Release.Folders.Where(GamePaths.IsCleanupFolder));
            }
        });
        var extra = new List<string>();
        foreach (var folder in modFolders)
        {
            var path = GamePaths.Target(Game, folder);
            if (Directory.Exists(path)) ScanFolder(path);
            else if (File.Exists(path) && !installed.ContainsKey(folder)) extra.Add(folder);
        }
        var unreadable = archives.Where(a => a.Status == ArchiveStatus.UnreadableArchive).Select(a => a.Name).ToList();
        if (uninstalled.Count > 0)
            extra.AddRange(FindUninstalledConfigs(uninstalled, installed, unreadable));
        extra.Sort(GamePaths.Comparer);
        return new(archives.Count - unreadable.Count, missing.ToArray(), extra, unreadable) { Archives = archives };

        void ScanFolder(string directory)
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                var relative = Path.GetRelativePath(Game, entry.FullName).Replace('\\', '/');
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Linked paths are unsupported: {relative}");
                if (entry is DirectoryInfo) ScanFolder(entry.FullName);
                else if (!installed.ContainsKey(relative) && !GamePaths.IsLicenseFile(relative)) extra.Add(relative);
            }
        }
    }

    private IEnumerable<string> FindUninstalledConfigs(List<(string Path, StoredManifest Manifest)> uninstalled,
        Dictionary<string, InstalledFile> installed, List<string> unreadable)
    {
        var folder = GamePaths.Target(Game, "BepInEx/config");
        if (!Directory.Exists(folder)) return [];
        var configs = Directory.EnumerateFiles(folder, "*.cfg")
            .Select(path => "BepInEx/config/" + Path.GetFileName(path))
            .Where(path => !installed.ContainsKey(path)).ToHashSet(GamePaths.Comparer);
        if (configs.Count == 0) return [];

        var candidates = new HashSet<string>(GamePaths.Comparer);
        foreach (var (path, manifest) in uninstalled)
        {
            try { candidates.UnionWith(manifest.PluginConfigs(path)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                InvalidDataException or SharpCompressException or NotSupportedException)
            {
                unreadable.Add(Path.GetFileName(path));
            }
        }
        candidates.IntersectWith(configs);
        InstalledPlugin.ExcludeInstalledConfigs(Game, candidates);
        return candidates;
    }

    public Deployment Preview(string archive, DeploymentMode mode = DeploymentMode.Install) => Import(archive).Preview(mode);

    public ImportedArchive Import(string archive)
    {
        var game = GamePaths.GameRoot(Game);
        archive = Path.GetFullPath(archive);
        GamePaths.CheckLinks(archive);
        using var source = File.OpenRead(archive);
        var release = ModArchive.Inspect(source);
        Deployment.ValidateLayout(release);
        var (name, stored) = StoreArchive(game, source, release);
        return new(game, release, Record(name, stored));
    }

    private (string, StoredManifest) StoreArchive(string game, FileStream source, Release release)
    {
        var folder = Directory.CreateDirectory(GamePaths.Target(game, Deployment.ArchivesFolder));
        var name = Path.GetFileName(source.Name);
        if (GamePaths.Comparer.Equals(Path.GetDirectoryName(source.Name), folder.FullName))
            return (name, new StoredManifest(release, new FileInfo(source.Name)));

        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        string? temporary = null;
        try
        {
            for (int n = 1; ; n++)
            {
                var destination = GamePaths.Target(game, $"{Deployment.ArchivesFolder}/{name}");
                var file = new FileInfo(destination);
                if (!file.Exists && !Directory.Exists(destination))
                {
                    if (temporary == null)
                    {
                        var path = Path.Combine(folder.FullName, $"{Guid.NewGuid():N}.tmp");
                        using var copy = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        temporary = path;
                        source.Position = 0;
                        source.CopyTo(copy);
                    }
                    var copied = new StoredManifest(release, new FileInfo(temporary));
                    try
                    {
                        File.Move(temporary, destination);
                        Interlocked.Increment(ref archiveRevision);
                        return (name, copied);
                    }
                    catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
                    {
                        // Another import claimed this name. Compare its completed copy below.
                        file.Refresh();
                    }
                }
                if (file.Exists && ReadStoredManifest(file) is { } stored && release.SamePayload(stored.Release))
                    return (name, stored);

                var ending = $"-{n}{extension}";
                int length = Math.Min(stem.Length, 255 - ending.Length);
                if (length < 0) throw new PathTooLongException(name);
                if (length > 0 && length < stem.Length && char.IsHighSurrogate(stem[length - 1])) length--;
                name = stem[..length] + ending;
            }
        }
        finally { if (temporary != null) File.Delete(temporary); }
    }

    private StoredManifest? ReadStoredManifest(FileInfo file)
    {
        try
        {
            GamePaths.CheckLinks(file.FullName);
            lock (manifests)
                if (manifests.TryGetValue(file.Name, out var cached) &&
                    cached.Length == file.Length && cached.LastWriteTimeUtc == file.LastWriteTimeUtc)
                    return cached;

            using var source = file.OpenRead();
            file.Refresh();
            var release = ModArchive.Inspect(source);
            Deployment.ValidateLayout(release);
            var stored = new StoredManifest(release, file);
            lock (manifests) manifests[file.Name] = stored;
            return stored;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidDataException or SharpCompressException or NotSupportedException)
        {
            lock (manifests) manifests.Remove(file.Name);
            return null;
        }
    }

    private IReadOnlyList<ArchiveMatch> Record(string name, StoredManifest stored)
    {
        lock (manifests)
        {
            var matches = new List<ArchiveMatch>();
            var incoming = stored.Release;
            foreach (var (storedName, manifest) in manifests)
            {
                if (GamePaths.Comparer.Equals(name, storedName)) continue;
                var files = manifest.Release.Files;
                int unchanged = 0, changed = 0;
                foreach (var (path, entry) in incoming.Files)
                {
                    if (!files.TryGetValue(path, out var previous)) continue;
                    if (entry == previous) unchanged++;
                    else changed++;
                }
                if (unchanged + changed > 0)
                    matches.Add(new(storedName, unchanged, changed, unchanged == files.Count && unchanged == incoming.Files.Count));
            }
            manifests[name] = stored;
            return matches.OrderByDescending(m => m.SameFiles).ThenByDescending(m => m.Unchanged + m.Changed)
                .ThenBy(m => m.Name, GamePaths.Comparer).ToArray();
        }
    }
}
