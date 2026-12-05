using SharpCompress.Common;

namespace Servitor.Core;

public sealed record ArchiveMatch(string Name, int Unchanged, int Changed, bool SameFiles);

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
    public Deployment Preview() => Deployment.Review(game, release, matches);
}

public sealed class ArchiveLibrary
{
    private readonly Dictionary<string, IReadOnlyDictionary<string, FileFingerprint>> manifests = new(GamePaths.Comparer);
    public string Game { get; }
    public IReadOnlyList<string> UnreadableArchives { get; }

    public ArchiveLibrary(string game)
    {
        Game = GamePaths.GameRoot(game);
        var folder = GamePaths.Target(Game, Deployment.ArchivesFolder);
        var unreadable = new List<string>();
        if (Directory.Exists(folder))
        {
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                var name = Path.GetFileName(path);
                try
                {
                    GamePaths.CheckLinks(path);
                    using var source = File.OpenRead(path);
                    manifests[name] = ModArchive.Inspect(source).Files;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                    InvalidDataException or SharpCompressException or NotSupportedException)
                {
                    unreadable.Add(name);
                }
            }
        }
        UnreadableArchives = unreadable;
    }

    public Deployment Preview(string archive) => Import(archive).Preview();

    public ImportedArchive Import(string archive)
    {
        var game = GamePaths.GameRoot(Game);
        archive = Path.GetFullPath(archive);
        GamePaths.CheckLinks(archive);
        using var source = File.OpenRead(archive);
        var release = ModArchive.Inspect(source);
        Deployment.ValidateLayout(release);
        var name = StoreArchive(game, source);
        return new(game, release, Record(name, release));
    }

    private static string StoreArchive(string game, FileStream source)
    {
        var folder = Directory.CreateDirectory(GamePaths.Target(game, Deployment.ArchivesFolder));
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
                var destination = GamePaths.Target(game, $"{Deployment.ArchivesFolder}/{name}");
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

    private IReadOnlyList<ArchiveMatch> Record(string name, Release incoming)
    {
        lock (manifests)
        {
            var matches = new List<ArchiveMatch>();
            foreach (var (storedName, files) in manifests)
            {
                if (GamePaths.Comparer.Equals(name, storedName)) continue;
                int unchanged = 0, changed = 0;
                foreach (var (path, entry) in incoming.Files)
                {
                    if (!files.TryGetValue(path, out var previous)) continue;
                    if (entry.Crc32 == previous.Crc32) unchanged++;
                    else changed++;
                }
                if (unchanged + changed > 0)
                    matches.Add(new(storedName, unchanged, changed, unchanged == files.Count && unchanged == incoming.Files.Count));
            }
            manifests[name] = incoming.Files;
            return matches.OrderByDescending(m => m.SameFiles).ThenByDescending(m => m.Unchanged + m.Changed)
                .ThenBy(m => m.Name, GamePaths.Comparer).ToArray();
        }
    }
}
