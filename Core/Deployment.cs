namespace Servitor.Core;

public enum InstallState { New, Matching, Partial }
public enum FileState { New, NewDirectory, Matching, Different, ExtraFile, ExtraDirectory }

public sealed record Change(string Path, FileState State, FileFingerprint? Before)
{
    public bool Extra => State is FileState.ExtraFile or FileState.ExtraDirectory;
    public bool RequiredRemoval { get; init; }
    internal (long Size, DateTime Written)? ExtraStamp { get; init; }
    public string PreviewText(bool cleanup) => State switch
    {
        FileState.New => $"Copy → {Path}",
        FileState.Different => $"Overwrite → {Path}",
        FileState.Matching => $"Skip → {Path}",
        FileState.NewDirectory => $"Create folder → {Path}/",
        FileState.ExtraDirectory when RequiredRemoval => $"Remove blocking folder → {Path}/",
        FileState.ExtraFile when RequiredRemoval => $"Remove blocking file → {Path}",
        FileState.ExtraDirectory => $"{(cleanup ? "Remove" : "Keep")} extra folder → {Path}/",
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
    public IReadOnlyList<ArchiveMatch> ArchiveMatches { get; private set; } = [];
    public InstallState State { get; }
    public bool RequiresCleanup => Changes.Any(c => c.RequiredRemoval);

    private Deployment(string game, Release release, List<Change> changes)
    {
        this.game = game;
        this.release = release;
        Changes = changes.OrderBy(c => c.Path, GamePaths.Comparer).ThenBy(c => c.State).ToArray();
        State = changes.All(c => c.State is FileState.New or FileState.NewDirectory) ? InstallState.New :
            changes.All(c => c.State == FileState.Matching) ? InstallState.Matching : InstallState.Partial;
    }

    public static string PrepareGameFolder(string folder)
    {
        var game = GamePaths.GameRoot(folder);
        Directory.CreateDirectory(GamePaths.Target(game, ArchivesFolder));
        Directory.CreateDirectory(GamePaths.Target(game, StagingFolder));
        return game;
    }

    public static Deployment Preview(string game, string archive) => new ArchiveLibrary(game).Preview(archive);

    internal static Deployment Preview(ArchiveLibrary library, string archive)
    {
        var game = GamePaths.GameRoot(library.Game);
        archive = Path.GetFullPath(archive);
        GamePaths.CheckLinks(archive);
        using var source = File.OpenRead(archive);
        var review = Compare(game, ModArchive.Inspect(source));
        var storedName = StoreArchive(game, source);
        review.ArchiveMatches = library.Record(storedName, review.release);
        return review;
    }

    private static string StoreArchive(string game, FileStream source)
    {
        var folder = Directory.CreateDirectory(GamePaths.Target(game, ArchivesFolder));
        var name = Path.GetFileName(source.Name);
        if (GamePaths.Comparer.Equals(Path.GetDirectoryName(source.Name), folder.FullName)) return name;

        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var temporary = Path.Combine(folder.FullName, $"{Guid.NewGuid():N}.tmp");
        try
        {
            source.Position = 0;
            using (var copy = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                source.CopyTo(copy);

            for (int n = 1; ; n++)
            {
                var destination = GamePaths.Target(game, $"{ArchivesFolder}/{name}");
                try { File.Move(temporary, destination); return name; }
                catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
                {
                    var ending = $"-{n}{extension}";
                    int length = Math.Min(stem.Length, 255 - ending.Length);
                    if (length < 0) throw new PathTooLongException(name);
                    if (length > 0 && length < stem.Length && char.IsHighSurrogate(stem[length - 1])) length--;
                    name = stem[..length] + ending;
                }
            }
        }
        finally { File.Delete(temporary); }
    }

    private static Deployment Compare(string game, Release release, HashSet<string>? selectedExtras = null)
    {
        if (release.Files.ContainsKey("Servitor") || release.Files.ContainsKey(StagingFolder) || release.Folders.Contains(StagingFolder))
            throw new IOException($"The archive conflicts with Servitor's staging folder: {StagingFolder}");
        if (release.Files.ContainsKey(ArchivesFolder) || release.Folders.Contains(ArchivesFolder))
            throw new IOException($"The archive conflicts with Servitor's archive folder: {ArchivesFolder}");
        var changes = new List<Change>();
        var parents = selectedExtras?.SelectMany(GamePaths.Parents).ToHashSet(GamePaths.Comparer);
        foreach (var (relative, entry) in release.Files)
        {
            var target = GamePaths.Target(game, relative);
            if (GamePaths.Comparer.Equals(target, release.Archive))
                throw new IOException($"The selected archive occupies its own destination: {relative}");
            var before = File.Exists(target) ? FileFingerprint.Read(target) : (FileFingerprint?)null;
            var state = before == null ? FileState.New :
                before == entry ? FileState.Matching : FileState.Different;
            changes.Add(new(relative, state, before));
            if (Directory.Exists(target))
            {
                if (!GamePaths.InsideModFolder(relative) || GamePaths.InStockPluginFolder(relative))
                    throw new IOException($"A folder occupies the archive destination: {relative}");
                if (release.Archive.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"The selected archive is inside the folder to be replaced: {relative}");
                CollectExtras(target, required: true);
                changes.Add(new(relative, FileState.ExtraDirectory, null) { RequiredRemoval = true });
            }
        }

        foreach (var folder in release.Folders)
        {
            var path = GamePaths.Target(game, folder);
            if (GamePaths.Comparer.Equals(path, release.Archive))
                throw new IOException($"The selected archive occupies its own destination: {folder}");
            if (!Directory.Exists(path)) changes.Add(new(folder, FileState.NewDirectory, null));
            bool modFolder = GamePaths.IsModFolder(folder);
            if (File.Exists(path))
            {
                if ((!modFolder && !GamePaths.InsideModFolder(folder)) || GamePaths.InStockPluginFolder(folder))
                    throw new IOException($"A file occupies the required folder: {folder}");
                AddExtraFile(folder, path, required: true);
            }
            else if (modFolder && (parents == null || parents.Contains(folder)) &&
                !GamePaths.InStockPluginFolder(folder) && Directory.Exists(path))
                CollectExtras(path, required: false, wholeFolder: selectedExtras == null);
        }
        return new(game, release, changes);

        void CollectExtras(string directory, bool required, bool wholeFolder = true)
        {
            GamePaths.CheckLinks(directory);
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
                    // A directory occupying an archive file is handled with its required removals above.
                    if (release.Files.ContainsKey(relative)) continue;
                    CollectExtras(path, required, wholeFolder: include);
                    if (include && !release.Folders.Contains(relative) && !release.Archive.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        changes.Add(new(relative, FileState.ExtraDirectory, null) { RequiredRemoval = required });
                }
                else if (include && !release.Files.ContainsKey(relative) && !release.Folders.Contains(relative) && !GamePaths.Comparer.Equals(path, release.Archive))
                    AddExtraFile(relative, path, required);
            }
        }

        void AddExtraFile(string relative, string path, bool required)
        {
            var info = new FileInfo(path);
            changes.Add(new(relative, FileState.ExtraFile, null)
            {
                RequiredRemoval = required,
                ExtraStamp = (info.Length, info.LastWriteTimeUtc)
            });
        }
    }

    public void Apply(bool cleanup = false) => Apply(cleanup, replaceConflicts: cleanup);

    public void Apply(bool cleanup, bool replaceConflicts) =>
        ApplySelection(cleanup ? null : new HashSet<string>(GamePaths.Comparer), replaceConflicts);

    public void Apply(IEnumerable<string> selectedExtras, bool replaceConflicts = false)
    {
        var paths = selectedExtras.ToHashSet(GamePaths.Comparer);
        if (!paths.IsSubsetOf(Changes.Where(c => c.Extra && !c.RequiredRemoval).Select(c => c.Path)))
            throw new ArgumentException("Select only optional extras from this review.", nameof(selectedExtras));
        ApplySelection(paths, replaceConflicts);
    }

    private void ApplySelection(HashSet<string>? selectedExtras, bool replaceConflicts)
    {
        if (RequiresCleanup && !replaceConflicts)
            throw new IOException("Confirm the required file and folder replacements before installing.");
        using var mutex = new Mutex(false, @"Local\Servitor-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(game.ToUpperInvariant()))));
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new IOException("Another installation is in progress.");
        try
        {
            var fresh = Compare(GamePaths.GameRoot(game), release, selectedExtras);
            var selected = Changes.Where(c => !c.Extra || c.RequiredRemoval || selectedExtras == null ||
                    selectedExtras.Contains(c.Path) || GamePaths.Parents(c.Path).Any(selectedExtras.Contains))
                .Where(c => c.State != FileState.NewDirectory || !Directory.Exists(GamePaths.Target(game, c.Path)));
            if (!selected.SequenceEqual(fresh.Changes)) throw new IOException("Installed files changed. Import the archive again to review them.");
            fresh.ApplyFiles();
        }
        finally { mutex.ReleaseMutex(); }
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
            ModArchive.Stage(release, writes);
            // Remove children before parents so a directory can become an archive file.
            foreach (var change in Changes.Where(c => c.Extra).OrderByDescending(c => c.Path.Length))
            {
                var path = GamePaths.Target(game, change.Path);
                if (change.State == FileState.ExtraDirectory)
                {
                    Directory.Delete(path, recursive: false);
                    undo.Push(() => Directory.CreateDirectory(GamePaths.Target(game, change.Path)));
                }
                else MoveToBackup(change, path);
            }
            foreach (var folder in Changes.Where(c => c.State == FileState.NewDirectory))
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
            try { while (undo.TryPop(out var restore)) restore(); }
            catch (Exception error)
            {
                throw new IOException($"{installError.Message} Rollback incomplete. Backups preserved in {staging.FullName}.",
                    new AggregateException(installError, error));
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
            if (change.ExtraStamp is { } stamp)
            {
                var original = new FileInfo(backup);
                if ((original.Length, original.LastWriteTimeUtc) != stamp) throw new IOException($"Changed since review: {change.Path}");
            }
            else if (FileFingerprint.Read(backup) != change.Before) throw new IOException($"Changed since review: {change.Path}");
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
