using System.IO.Compression;
using SharpCompress.Common;

namespace Servitor.Core;

public sealed record ArchiveMatch(string Name, int Unchanged, int Changed, bool SameFiles);
public enum ArchiveStatus { Installed, PartiallyInstalled, Uninstalled, UnreadableArchive, StatusUnavailable }

public sealed record StoredArchive(string Name, ArchiveStatus Status)
{
    public bool HasServer { get; init; }
    public bool HasClient { get; init; }
    public bool ServerOnly => HasServer && !HasClient;
    public bool ClientOnly => HasClient && !HasServer;
    public bool HasBoth => HasServer && HasClient;
    public string? WarningDetail { get; init; }
    public string StatusLabel => Status is ArchiveStatus.UnreadableArchive or ArchiveStatus.StatusUnavailable ? "⚠" : StatusText;
    public string? WarningToolTip => WarningDetail == null ? null : $"{StatusText}\n{WarningDetail}";
    public string StatusText => Status switch
    {
        ArchiveStatus.PartiallyInstalled => "Partial",
        ArchiveStatus.UnreadableArchive => "Unreadable archive",
        ArchiveStatus.StatusUnavailable => "Status unavailable",
        _ => Status.ToString()
    };
    public override string ToString() => Name;
}

public sealed record AuditReport(int ArchivesChecked, IReadOnlyList<string> MissingFiles,
    IReadOnlyList<string> UnreadableArchives)
{
    public IReadOnlyList<StoredArchive> Archives { get; init; } = [];
    public IReadOnlyList<(string Path, string Archive)> ModifiedFiles { get; init; } = [];
    public IReadOnlyList<string> UnmanagedPaths { get; init; } = [];
    public IReadOnlyList<string> OrphanedConfigs { get; init; } = [];
    public IReadOnlyList<string> Issues { get; init; } = [];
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

        public bool HasServer { get; } = Release.HasFilesUnder(GamePaths.ServerMods);
        public bool HasClient { get; } = GamePaths.ClientMods.Any(Release.HasFilesUnder);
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
        UnreadableArchives = StoredFiles().Where(file => ReadStoredManifest(file, out _) == null)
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

    public void ExportArchives(IReadOnlyList<string> names, string destination)
    {
        if (names.Count == 0) throw new ArgumentException("Select at least one archive.", nameof(names));
        destination = Path.GetFullPath(destination);
        if (!GamePaths.Comparer.Equals(Path.GetExtension(destination), ".zip"))
            throw new InvalidDataException("Choose a ZIP filename ending in .zip.");
        GamePaths.CheckLinks(destination);
        var folder = Path.GetDirectoryName(destination)!;
        if (GamePaths.Comparer.Equals(folder, GamePaths.Target(Game, Deployment.ArchivesFolder)))
            throw new IOException("Choose a location outside the stored archive folder.");

        // Finish the ZIP before replacing any previous export.
        var temporary = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
        var zip = ZipFile.Open(temporary, ZipArchiveMode.Create);
        try
        {
            using (zip)
            {
                foreach (var name in names)
                    zip.CreateEntryFromFile(StoredArchivePath(name), name, CompressionLevel.NoCompression);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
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

    private readonly record struct InstalledFile(bool Missing, FileFingerprint? Fingerprint, string? ReadError = null);

    public IReadOnlyList<StoredArchive> ListArchiveStatuses() => CompareArchives(new(GamePaths.Comparer));

    private List<StoredArchive> CompareArchives(Dictionary<string, InstalledFile> installed,
        Action<FileInfo, StoredManifest, ArchiveStatus>? onCompared = null)
    {
        var archives = new List<StoredArchive>();
        FileInfo[] files;
        lock (manifests)
        {
            files = StoredFiles().ToArray();
            foreach (var removed in manifests.Keys.Except(files.Select(f => f.Name), GamePaths.Comparer).ToArray())
                manifests.Remove(removed);
        }
        foreach (var file in files)
        {
            if (ReadStoredManifest(file, out var readError) is not { } manifest)
            {
                archives.Add(new(file.Name, ArchiveStatus.UnreadableArchive) { WarningDetail = readError });
                continue;
            }
            var release = manifest.Release;
            int present = 0, matching = 0;
            List<string>? readErrors = null;
            foreach (var (path, expected) in release.Files) ComparePath(path, expected);
            foreach (var folder in release.EmptyFolders) ComparePath(folder, null);

            void ComparePath(string path, FileFingerprint? expected)
            {
                // Separate keys when two versions require different types at the same path.
                var key = expected == null ? path + "/" : path;
                if (!installed.TryGetValue(key, out var actual))
                    installed[key] = actual = CheckInstalledPath(path, folder: expected == null);
                if (actual.Missing) return;
                present++;
                if (actual.ReadError != null) (readErrors ??= []).Add($"{path} — {actual.ReadError}");
                else if (actual.Fingerprint == expected) matching++;
            }
            var status = readErrors != null ? ArchiveStatus.StatusUnavailable :
                present == 0 ? ArchiveStatus.Uninstalled :
                matching == release.Files.Count + release.EmptyFolders.Count ? ArchiveStatus.Installed : ArchiveStatus.PartiallyInstalled;
            archives.Add(new(file.Name, status)
            {
                HasServer = manifest.HasServer,
                HasClient = manifest.HasClient,
                WarningDetail = readErrors == null ? null : string.Join("\n", readErrors)
            });
            onCompared?.Invoke(file, manifest, status);
        }
        return archives;
    }

    private InstalledFile CheckInstalledPath(string relative, bool folder)
    {
        try
        {
            var path = GamePaths.Target(Game, relative);
            if (File.GetAttributes(path).HasFlag(FileAttributes.Directory) != folder) return new(true, null);
            return new(false, folder ? null : FileFingerprint.Read(path));
        }
        catch (FileNotFoundException) { return new(true, null); }
        catch (DirectoryNotFoundException) { return new(true, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new(false, null, error.Message); }
    }

    public AuditReport Audit()
    {
        var installed = new Dictionary<string, InstalledFile>(GamePaths.Comparer);
        var modFolders = new HashSet<string>(GamePaths.Comparer);
        var missing = new SortedSet<string>(GamePaths.Comparer);
        var modified = new List<(string Path, string Archive)>();
        var archives = CompareArchives(installed, (file, manifest, status) =>
        {
            if (status == ArchiveStatus.PartiallyInstalled)
            {
                foreach (var (path, expected) in manifest.Release.Files)
                {
                    var actual = installed[path];
                    if (actual.Missing) missing.Add(path);
                    else if (actual.Fingerprint != expected) modified.Add((path, file.Name));
                }
                foreach (var folder in manifest.Release.EmptyFolders)
                    if (installed[folder + "/"].Missing) missing.Add(folder + "/");
            }
            if (status != ArchiveStatus.Uninstalled)
                modFolders.UnionWith(manifest.Release.Folders.Where(GamePaths.IsCleanupRoot));
        });

        var scan = ScanModFolders(installed, modFolders);
        var unreadable = archives.Where(a => a.Status == ArchiveStatus.UnreadableArchive).Select(a => a.Name).ToList();
        return new(archives.Count - unreadable.Count, missing.ToArray(), unreadable)
        {
            Archives = archives,
            ModifiedFiles = modified.OrderBy(file => file.Path, GamePaths.Comparer).ToArray(),
            UnmanagedPaths = scan.UnmanagedPaths,
            OrphanedConfigs = scan.OrphanedConfigs,
            Issues = scan.Issues
        };
    }

    private (string[] UnmanagedPaths, string[] OrphanedConfigs, string[] Issues) ScanModFolders(
        Dictionary<string, InstalledFile> installed, HashSet<string> modFolders)
    {
        var unmanaged = new SortedSet<string>(GamePaths.Comparer);
        var configs = new SortedSet<string>(GamePaths.Comparer);
        var pluginDlls = new List<string>();
        bool pluginScanComplete = true;
        var issues = new SortedSet<string>(GamePaths.Comparer);
        foreach (var root in GamePaths.ModRoots)
        {
            VisitAuditFiles(root, path =>
            {
                // Even stock and manually installed plugins can own generated configs.
                if (InstalledPlugin.IsPluginDll(path)) pluginDlls.Add(path);
                if (installed.ContainsKey(path) || GamePaths.IsStockFile(path) || GamePaths.IsLicenseFile(path)) return;

                int slash = path.IndexOf('/', root.Length + 1);
                if (slash >= 0)
                {
                    // Known mods can generate their own settings and data at runtime.
                    if (!modFolders.Contains(path[..slash])) unmanaged.Add(path[..(slash + 1)]);
                }
                else if (root == GamePaths.Config && path.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
                    configs.Add(path);
                else unmanaged.Add(path);
            }, path =>
            {
                issues.Add($"Could not scan {path}.");
                if (root == GamePaths.Plugins) pluginScanComplete = false;
            });
        }

        var orphaned = pluginScanComplete ? FindOrphanedConfigs(configs, pluginDlls, issues) : [];
        return (unmanaged.ToArray(), orphaned, issues.ToArray());
    }

    private string[] FindOrphanedConfigs(SortedSet<string> configs, List<string> pluginDlls, SortedSet<string> issues)
    {
        foreach (var dll in pluginDlls)
        {
            if (configs.Count == 0) break;
            bool unreadable = false;
            var plugins = InstalledPlugin.Read(Game, dll, _ => unreadable = true);
            if (unreadable)
            {
                issues.Add($"Could not verify config ownership at {dll}.");
                return [];
            }
            foreach (var plugin in plugins) configs.Remove(plugin.ConfigPath);
        }
        return configs.ToArray();
    }

    private void VisitAuditFiles(string relative, Action<string> visitFile, Action<string> skipped)
    {
        try
        {
            var path = GamePaths.Target(Game, relative);
            if (!File.GetAttributes(path).HasFlag(FileAttributes.Directory))
            {
                skipped(relative);
                return;
            }
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                var child = relative + "/" + entry.Name;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) skipped(child);
                else if (entry is DirectoryInfo) VisitAuditFiles(child, visitFile, skipped);
                else visitFile(child);
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { skipped(relative); }
    }

    public Deployment Preview(string archive, DeploymentMode mode = DeploymentMode.Install) => Import(archive).Preview(mode);

    public ImportedArchive Import(string archive)
    {
        var (source, release, stored, _) = PrepareImport(archive, suggestName: false);
        using (source) return CompleteImport(source, release, stored, null);
    }

    public async Task<ImportedArchive> ImportAsync(string archive, Func<ArchiveNameSuggestion, Task<string?>> chooseName)
    {
        var (source, release, stored, suggestion) = await Task.Run(() => PrepareImport(archive, suggestName: true));
        using (source)
        {
            var selected = suggestion == null ? null : await chooseName(suggestion);
            return await Task.Run(() => CompleteImport(source, release, stored, selected));
        }
    }

    public static bool IsValidArchiveName(string name, string original)
    {
        if (Path.GetFileName(name) != name || string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name)) ||
            !GamePaths.Comparer.Equals(Path.GetExtension(name), Path.GetExtension(original))) return false;
        try { GamePaths.Validate(name); return true; }
        catch (InvalidDataException) { return false; }
    }

    private (FileStream Source, Release Release, bool AlreadyStored, ArchiveNameSuggestion? Suggestion) PrepareImport(
        string archive, bool suggestName)
    {
        GamePaths.GameRoot(Game);
        archive = Path.GetFullPath(archive);
        GamePaths.CheckLinks(archive);
        var folder = GamePaths.Target(Game, Deployment.ArchivesFolder);
        var stored = GamePaths.Comparer.Equals(Path.GetDirectoryName(archive), folder);

        // The caller keeps this file locked through confirmation and copying.
        var source = File.OpenRead(archive);
        try
        {
            var release = Inspect(source);
            var suggestion = suggestName && !stored ? ArchiveVersion.SuggestName(release) : null;
            return (source, release, stored, suggestion);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private static Release Inspect(FileStream source)
    {
        var release = ModArchive.Inspect(source);
        Deployment.ValidateLayout(release);
        return release;
    }

    private ImportedArchive CompleteImport(FileStream source, Release release, bool alreadyStored, string? selected)
    {
        var original = Path.GetFileName(source.Name);
        if (selected != null && !IsValidArchiveName(selected, original))
            throw new InvalidDataException("Enter a valid archive filename with the original extension.");

        var stored = alreadyStored ? new StoredManifest(release, new FileInfo(source.Name))
            : StoreArchive(source, release, selected ?? original);
        // Identical imports can share a stored copy but come from different download paths.
        var imported = stored.Release with { SourcePath = source.Name };
        return new(Game, imported, Record(Path.GetFileName(imported.Archive), stored));
    }

    private StoredManifest StoreArchive(FileStream source, Release release, string name)
    {
        var folder = Directory.CreateDirectory(GamePaths.Target(Game, Deployment.ArchivesFolder));
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        string? temporary = null;
        try
        {
            for (int n = 1; ; n++)
            {
                var destination = StoredArchivePath(name);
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
                    var copied = new StoredManifest(release with { Archive = destination }, new FileInfo(temporary));
                    try
                    {
                        File.Move(temporary, destination);
                        Interlocked.Increment(ref archiveRevision);
                        return copied;
                    }
                    catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
                    {
                        // Another import claimed this name. Compare its completed copy below.
                        file.Refresh();
                    }
                }
                // A replacement can preserve the original length and timestamp. Only skip copying
                // when we can confirm the payload currently stored at this name.
                if (file.Exists && ReadStoredManifest(file, out _, useCache: false) is { } stored && release.SamePayload(stored.Release))
                    return stored;

                var ending = $"-{n}{extension}";
                int length = Math.Min(stem.Length, 255 - ending.Length);
                if (length < 0) throw new PathTooLongException(name);
                if (length > 0 && length < stem.Length && char.IsHighSurrogate(stem[length - 1])) length--;
                name = stem[..length] + ending;
            }
        }
        finally { if (temporary != null) File.Delete(temporary); }
    }

    private StoredManifest? ReadStoredManifest(FileInfo file, out string? readError, bool useCache = true)
    {
        readError = null;
        try
        {
            GamePaths.CheckLinks(file.FullName);
            lock (manifests)
                if (useCache && manifests.TryGetValue(file.Name, out var cached) &&
                    cached.Length == file.Length && cached.LastWriteTimeUtc == file.LastWriteTimeUtc)
                    return cached;

            using var source = file.OpenRead();
            file.Refresh();
            var release = Inspect(source);
            var stored = new StoredManifest(release, file);
            lock (manifests) manifests[file.Name] = stored;
            return stored;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidDataException or SharpCompressException or NotSupportedException)
        {
            lock (manifests) manifests.Remove(file.Name);
            readError = error.Message;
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
