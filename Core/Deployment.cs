namespace Servitor.Core;

public enum DeploymentMode { Install, Uninstall }
public enum InstallState { New, Matching, Partial }
public enum FileState { New, NewDirectory, Matching, Different, ExtraFile, ExtraDirectory, Remove, RemoveModified, Missing, NewEmptyDirectory, RemoveEmptyDirectory }

public sealed class IncompleteRollbackException(string staging, Exception operationError, IReadOnlyList<Exception> rollbackErrors)
    : IOException($"{operationError.Message} Rollback incomplete. Backups preserved in {staging}.",
        new AggregateException([operationError, .. rollbackErrors]));

public sealed record Change(string Path, FileState State, FileFingerprint? Before)
{
    public bool Extra => State is FileState.ExtraFile or FileState.ExtraDirectory;
    public string? BlockingInstallPath { get; init; }
    public bool RequiredRemoval => BlockingInstallPath != null;
    public bool OptionalExtra => Extra && !RequiredRemoval;
    internal bool RemovesLicense => State == FileState.Remove && GamePaths.IsLicenseFile(Path);
    public bool CanSelect => State is not (FileState.Matching or FileState.Missing or FileState.NewDirectory);
    internal DateTime? ExtraWriteTimeUtc { get; init; }
    internal InstalledPlugin? ConfigOwner { get; init; }
    public string PreviewText(bool cleanup) => State switch
    {
        FileState.New => $"Copy → {Path}",
        FileState.Different => $"Overwrite → {Path}",
        FileState.Matching => $"Already matches → {Path}",
        FileState.NewDirectory or FileState.NewEmptyDirectory => $"Create folder → {Path}/",
        FileState.RemoveEmptyDirectory => $"Remove empty folder → {Path}/",
        FileState.Remove => $"Remove → {Path}",
        FileState.RemoveModified => $"Remove modified file → {Path}",
        FileState.Missing => $"Already absent → {Path}",
        FileState.ExtraDirectory when RequiredRemoval => $"Remove blocking folder → {Path}/",
        FileState.ExtraFile when RequiredRemoval => $"Remove blocking file → {Path}",
        FileState.ExtraDirectory => $"{(cleanup ? "Remove" : "Keep")} extra folder → {Path}/",
        FileState.ExtraFile when ConfigOwner is { } plugin =>
            $"{(cleanup ? "Remove" : "Keep")} config for {plugin.Name} {plugin.Version} → {Path}",
        FileState.ExtraFile => $"{(cleanup ? "Remove" : "Keep")} extra file → {Path}",
        _ => throw new ArgumentOutOfRangeException()
    };
}

public sealed class Deployment
{
    private const string StagingFolder = "Servitor/staging";
    internal const string ArchivesFolder = "Servitor/archives";
    private readonly string game;
    private readonly Release release;
    public IReadOnlyList<Change> Changes { get; }
    public IReadOnlyList<ArchiveMatch> ArchiveMatches { get; }
    public InstallState State { get; }
    public DeploymentMode Mode { get; }
    public bool HasActions { get; }
    public bool RequiresCleanup => Changes.Any(c => c.RequiredRemoval);
    public bool SkipServerModsByDefault { get; }

    public bool SelectedByDefault(Change change) => change.CanSelect && !change.OptionalExtra &&
        !(SkipServerModsByDefault && GamePaths.IsServerMod(change.BlockingInstallPath ?? change.Path));

    private Deployment(string game, Release release, List<Change> changes, IReadOnlyList<ArchiveMatch> matches, DeploymentMode mode)
    {
        this.game = game;
        this.release = release;
        Mode = mode;
        ArchiveMatches = matches;
        Changes = changes.OrderBy(c => c.Path, GamePaths.Comparer).ThenBy(c => c.State).ToArray();
        HasActions = changes.Any(c => c.CanSelect);
        SkipServerModsByDefault = mode == DeploymentMode.Install &&
            changes.Any(c => !c.Extra && c.CanSelect && GamePaths.IsServerMod(c.Path)) &&
            !File.Exists(Path.Combine(game, "SPT_Runtime", "SPT.Server.exe"));
        State = changes.All(c => c.State is FileState.New or FileState.NewDirectory or FileState.NewEmptyDirectory or FileState.Missing) ? InstallState.New :
            changes.All(c => c.State is FileState.Matching or FileState.Remove or FileState.RemoveEmptyDirectory) ? InstallState.Matching : InstallState.Partial;
    }

    public static string PrepareGameFolder(string folder)
    {
        var game = GamePaths.GameRoot(folder);
        Directory.CreateDirectory(GamePaths.Target(game, ArchivesFolder));
        Directory.CreateDirectory(GamePaths.Target(game, StagingFolder));
        return game;
    }

    public static Deployment Preview(string game, string archive, DeploymentMode mode = DeploymentMode.Install) =>
        new ArchiveLibrary(game).Preview(archive, mode);

    internal static void ValidateLayout(Release release)
    {
        if (release.ArchiveFiles.ContainsKey("Servitor") || release.ArchiveFiles.ContainsKey(StagingFolder) || release.ArchiveFolders.Contains(StagingFolder))
            throw new IOException($"The archive conflicts with Servitor's staging folder: {StagingFolder}");
        if (release.ArchiveFiles.ContainsKey(ArchivesFolder) || release.ArchiveFolders.Contains(ArchivesFolder))
            throw new IOException($"The archive conflicts with Servitor's archive folder: {ArchivesFolder}");
    }

    internal static Deployment Compare(string game, Release release, IReadOnlyList<ArchiveMatch> matches,
        DeploymentMode mode, HashSet<string>? selectedExtras = null, HashSet<string>? installPaths = null,
        IEnumerable<string>? configSources = null)
    {
        game = GamePaths.GameRoot(game);
        bool uninstall = mode == DeploymentMode.Uninstall;
        var changes = new List<Change>();
        var parents = selectedExtras?.SelectMany(GamePaths.Parents).ToHashSet(GamePaths.Comparer);
        foreach (var (relative, entry) in release.Files)
        {
            if (installPaths != null && !installPaths.Contains(relative)) continue;
            var target = GamePaths.Target(game, relative);
            if (GamePaths.Comparer.Equals(target, release.SourcePath))
                throw new IOException($"The selected archive occupies its own destination: {relative}");
            var before = File.Exists(target) ? FileFingerprint.Read(target) : (FileFingerprint?)null;
            var state = before switch
            {
                null => uninstall ? FileState.Missing : FileState.New,
                { } installed when installed == entry => uninstall ? FileState.Remove : FileState.Matching,
                _ => uninstall ? FileState.RemoveModified : FileState.Different
            };
            changes.Add(new(relative, state, before));
            if (!uninstall && Directory.Exists(target))
            {
                if (!GamePaths.InsideModFolder(relative) || GamePaths.InStockPluginFolder(relative))
                    throw new IOException($"A folder occupies the archive destination: {relative}");
                if (release.SourcePath.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"The selected archive is inside the folder to be replaced: {relative}");
                CollectExtras(target, blockingInstallPath: relative);
                changes.Add(new(relative, FileState.ExtraDirectory, null) { BlockingInstallPath = relative });
            }
        }

        foreach (var folder in release.Folders)
        {
            bool install = !uninstall && (installPaths == null || installPaths.Contains(folder));
            bool emptyFolder = release.EmptyFolders.Contains(folder);
            bool removeEmpty = uninstall && emptyFolder && (installPaths == null || installPaths.Contains(folder)) &&
                GamePaths.IsCleanupFolder(folder);
            bool scanExtras = GamePaths.IsCleanupRoot(folder) && (parents == null || parents.Contains(folder));
            if (!install && !scanExtras && !removeEmpty) continue;
            var path = GamePaths.Target(game, folder);
            if (GamePaths.Comparer.Equals(path, release.SourcePath))
                throw new IOException($"The selected archive occupies its own destination: {folder}");
            if (removeEmpty && Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                changes.Add(new(folder, FileState.RemoveEmptyDirectory, null));
            if (install && !Directory.Exists(path))
                changes.Add(new(folder, emptyFolder ? FileState.NewEmptyDirectory : FileState.NewDirectory, null));
            if (install && File.Exists(path))
            {
                if (!GamePaths.IsCleanupFolder(folder))
                    throw new IOException($"A file occupies the required folder: {folder}");
                AddExtraFile(folder, path, blockingInstallPath: folder);
            }
            else if (scanExtras && Directory.Exists(path))
                CollectExtras(path, blockingInstallPath: null, wholeFolder: selectedExtras == null);
        }
        // During a selective apply, recheck just the DLLs that identified selected configs.
        // A config can be selected independently of its DLL, like other optional extras.
        var sources = configSources ?? changes.Where(c => c.State is FileState.Different or FileState.Remove
                or FileState.RemoveModified or FileState.ExtraFile)
            .Select(c => c.Path).Where(InstalledPlugin.IsPluginDll);
        var configs = new HashSet<string>(GamePaths.Comparer);
        foreach (var dll in sources.Distinct(GamePaths.Comparer).Order(GamePaths.Comparer).ToArray())
        {
            foreach (var plugin in InstalledPlugin.Read(game, dll))
            {
                var relative = plugin.ConfigPath;
                if ((selectedExtras != null && !selectedExtras.Contains(relative)) ||
                    release.Files.ContainsKey(relative) || release.Folders.Contains(relative) || !configs.Add(relative)) continue;
                var path = GamePaths.Target(game, relative);
                if (File.Exists(path) && !GamePaths.Comparer.Equals(path, release.SourcePath))
                    AddExtraFile(relative, path, blockingInstallPath: null, plugin);
            }
        }
        return new(game, release, changes, matches, mode);

        bool CollectExtras(string directory, string? blockingInstallPath, bool wholeFolder = true)
        {
            GamePaths.CheckLinks(directory);
            bool containsLicense = false;
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var relative = Path.GetRelativePath(game, path).Replace('\\', '/');
                bool include = wholeFolder || selectedExtras!.Contains(relative);
                if (!include && !parents!.Contains(relative)) continue;
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Linked paths are unsupported: {relative}");
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    // Install reviewed this directory as a blocker. Uninstall can offer its contents as extras.
                    if (!uninstall && release.Files.ContainsKey(relative)) continue;
                    bool keepForLicense = CollectExtras(path, blockingInstallPath, wholeFolder: include);
                    containsLicense |= keepForLicense;
                    if (include && !keepForLicense && !release.Folders.Contains(relative) && !release.SourcePath.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        changes.Add(new(relative, FileState.ExtraDirectory, null) { BlockingInstallPath = blockingInstallPath });
                }
                else if (blockingInstallPath == null && GamePaths.IsLicenseFile(relative))
                {
                    // Keep parent folders out of optional cleanup so an unchecked license stays put.
                    containsLicense = true;
                    if (uninstall && include && !GamePaths.Comparer.Equals(path, release.SourcePath))
                        AddExtraFile(relative, path, blockingInstallPath: null, state: FileState.Remove);
                }
                else if (include && !release.Files.ContainsKey(relative) && (uninstall || !release.Folders.Contains(relative)) && !GamePaths.Comparer.Equals(path, release.SourcePath))
                    AddExtraFile(relative, path, blockingInstallPath);
            }
            return containsLicense;
        }

        void AddExtraFile(string relative, string path, string? blockingInstallPath, InstalledPlugin? plugin = null,
            FileState state = FileState.ExtraFile)
        {
            FileFingerprint? before = null;
            try { before = FileFingerprint.Read(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A locked extra may be kept. Removing it requires a readable review.
            }
            changes.Add(new(relative, state, before)
            {
                BlockingInstallPath = blockingInstallPath,
                ConfigOwner = plugin,
                ExtraWriteTimeUtc = File.GetLastWriteTimeUtc(path)
            });
        }
    }

    public void Apply(bool cleanup = false) => Apply(cleanup, replaceConflicts: cleanup);

    public void Apply(bool cleanup, bool replaceConflicts) =>
        ApplySelection(null, cleanup ? null : new HashSet<string>(GamePaths.Comparer), replaceConflicts);

    public void Apply(IEnumerable<string> selectedExtras, bool replaceConflicts = false)
        => ApplySelection(null, OptionalExtras(selectedExtras), replaceConflicts);

    public void Apply(IEnumerable<string> selectedInstallPaths, IEnumerable<string> selectedExtras, bool replaceConflicts = false)
    {
        var paths = selectedInstallPaths.ToHashSet(GamePaths.Comparer);
        if (!paths.IsSubsetOf(Changes.Where(c => !c.Extra).Select(c => c.Path)))
            throw new ArgumentException("Select only archive paths from this review.", nameof(selectedInstallPaths));
        if (Mode == DeploymentMode.Install) ResolveParentFolders(paths);
        ApplySelection(paths, OptionalExtras(selectedExtras), replaceConflicts);
    }

    private void ResolveParentFolders(HashSet<string> paths)
    {
        paths.ExceptWith(Changes.Where(c => c.State == FileState.NewDirectory).Select(c => c.Path));
        paths.UnionWith(paths.ToArray().SelectMany(GamePaths.Parents));
    }

    public IReadOnlySet<string> RequiredBlockers(IEnumerable<string> selectedInstallPaths)
    {
        var paths = selectedInstallPaths.ToHashSet(GamePaths.Comparer);
        ResolveParentFolders(paths);
        return Changes.Where(c => c.BlockingInstallPath != null && paths.Contains(c.BlockingInstallPath))
            .Select(c => c.Path).ToHashSet(GamePaths.Comparer);
    }

    private HashSet<string> OptionalExtras(IEnumerable<string> selectedExtras)
    {
        var paths = selectedExtras.ToHashSet(GamePaths.Comparer);
        if (!paths.IsSubsetOf(Changes.Where(c => c.OptionalExtra).Select(c => c.Path)))
            throw new ArgumentException("Select only optional extras from this review.", nameof(selectedExtras));
        return paths;
    }

    private void ApplySelection(HashSet<string>? installPaths, HashSet<string>? selectedExtras, bool replaceConflicts)
    {
        if (!replaceConflicts && Changes.Any(c => c.BlockingInstallPath is { } path && (installPaths == null || installPaths.Contains(path))))
            throw new IOException("Confirm the required file and folder replacements before installing.");
        using var mutex = new Mutex(false, @"Local\Servitor-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(game.ToUpperInvariant()))));
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new IOException("Another operation is in progress for this SPT folder.");
        try
        {
            // Licenses appear in the main removal list but are found by the mod folder scan.
            if (Mode == DeploymentMode.Uninstall && selectedExtras != null)
                selectedExtras.UnionWith(Changes.Where(c => c.RemovesLicense && IsSelected(c)).Select(c => c.Path));
            var configSources = selectedExtras == null ? null :
                Changes.Where(c => c.ConfigOwner != null && selectedExtras.Contains(c.Path)).Select(c => c.ConfigOwner!.Dll);
            var fresh = Compare(game, release, ArchiveMatches, Mode,
                selectedExtras: selectedExtras, installPaths: installPaths, configSources: configSources);
            var selected = Changes.Where(IsSelected)
                .Where(c => c.State is not (FileState.NewDirectory or FileState.NewEmptyDirectory) || !Directory.Exists(GamePaths.Target(game, c.Path)));
            if (!selected.SequenceEqual(fresh.Changes)) throw new IOException("Installed files changed. Import the archive again to review them.");
            if (fresh.Changes.FirstOrDefault(c => c.ExtraWriteTimeUtc != null && c.Before == null) is { } unreadable)
                throw new IOException($"Could not verify {unreadable.Path}. Import the archive again when the file is readable.");
            fresh.ApplyFiles();
        }
        finally { mutex.ReleaseMutex(); }

        bool IsSelected(Change change)
        {
            // A null selection includes everything. Selecting a folder includes its extras below it.
            if (change.OptionalExtra)
                return selectedExtras == null || selectedExtras.Contains(change.Path) ||
                    GamePaths.Parents(change.Path).Any(selectedExtras.Contains);
            return installPaths == null || installPaths.Contains(change.BlockingInstallPath ?? change.Path);
        }
    }

    private void ApplyFiles()
    {
        var staging = Directory.CreateDirectory(GamePaths.Target(game, $"{StagingFolder}/{Guid.NewGuid():N}"));
        var undo = new Stack<Action>();
        try
        {
            var files = Changes.Where(c => c.State is FileState.New or FileState.Different).ToArray();
            var writes = files.ToDictionary(c => c.Path, c => Path.Combine(staging.FullName, "incoming", c.Path), GamePaths.Comparer);
            foreach (var folder in writes.Values.Select(path => Path.GetDirectoryName(path)!).Distinct(GamePaths.Comparer))
                Directory.CreateDirectory(folder);
            ModArchive.Stage(release, staging.FullName, writes);
            // Remove children before parents so a directory can become an archive file.
            var removals = Changes.Where(c => c.Extra || c.State is FileState.Remove or FileState.RemoveModified or FileState.RemoveEmptyDirectory)
                .OrderByDescending(c => c.Path.Length).ToArray();
            foreach (var change in removals)
            {
                var path = GamePaths.Target(game, change.Path);
                if (change.State is FileState.ExtraDirectory or FileState.RemoveEmptyDirectory)
                {
                    Directory.Delete(path, recursive: false);
                    undo.Push(() => Directory.CreateDirectory(GamePaths.Target(game, change.Path)));
                }
                else MoveToBackup(change, path);
            }
            if (Mode == DeploymentMode.Uninstall)
            {
                var parents = removals.SelectMany(c => c.RemovesLicense
                        ? GamePaths.Parents(c.Path) : GamePaths.Parents(c.Path).Where(release.Folders.Contains))
                    .Distinct(GamePaths.Comparer).Where(GamePaths.IsCleanupFolder)
                    .OrderByDescending(p => p.Length);
                foreach (var parent in parents)
                {
                    var path = GamePaths.Target(game, parent);
                    if (!Directory.Exists(path) || Directory.EnumerateFileSystemEntries(path).Any()) continue;
                    Directory.Delete(path, recursive: false);
                    undo.Push(() => Directory.CreateDirectory(GamePaths.Target(game, parent)));
                }
            }
            foreach (var folder in Changes.Where(c => c.State is FileState.NewDirectory or FileState.NewEmptyDirectory))
                CreateDirectories(GamePaths.Target(game, folder.Path), undo);
            foreach (var change in files)
            {
                var path = GamePaths.Target(game, change.Path);
                if (change.Before != null) MoveToBackup(change, path);
                CreateDirectories(Path.GetDirectoryName(path)!, undo);
                File.Move(writes[change.Path], path);
                undo.Push(() =>
                {
                    var target = GamePaths.Target(game, change.Path);
                    if (FileFingerprint.Read(target) != release.Files[change.Path])
                        throw new IOException($"File changed during rollback: {target}");
                    File.Delete(target);
                });
            }
        }
        catch (Exception installError)
        {
            var rollbackErrors = new List<Exception>();
            while (undo.TryPop(out var restore))
            {
                try { restore(); }
                catch (Exception error) { rollbackErrors.Add(error); }
            }
            if (rollbackErrors.Count != 0)
            {
                throw new IncompleteRollbackException(staging.FullName, installError, rollbackErrors);
            }
            try { DeleteStaging(); }
            catch (Exception cleanupError)
            {
                throw new IOException($"{installError.Message} Could not remove temporary files in {staging.FullName}.",
                    new AggregateException(installError, cleanupError));
            }
            throw;
        }
        DeleteStaging();

        void DeleteStaging()
        {
            GamePaths.CheckLinks(staging.FullName);
            staging.Delete(true);
        }

        void MoveToBackup(Change change, string path)
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                throw new UnauthorizedAccessException($"Cannot remove or overwrite read-only file: {path}");
            var backup = Path.Combine(staging.FullName, "backups", change.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            // Allow the rename while keeping writers out until the backup has been verified.
            using var originalFile = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            File.Move(path, backup);
            undo.Push(() => File.Move(backup, GamePaths.Target(game, change.Path)));
            if (FileFingerprint.Read(backup) != change.Before ||
                (change.ExtraWriteTimeUtc is { } reviewedTime && File.GetLastWriteTimeUtc(backup) != reviewedTime))
                throw new IOException($"Changed since review: {change.Path}");
        }
    }

    private static void CreateDirectories(string directory, Stack<Action> undo)
    {
        if (Directory.Exists(directory)) return;
        CreateDirectories(Path.GetDirectoryName(directory)!, undo);
        Directory.CreateDirectory(directory);
        undo.Push(() =>
        {
            GamePaths.CheckLinks(directory);
            Directory.Delete(directory, recursive: false);
        });
    }
}
