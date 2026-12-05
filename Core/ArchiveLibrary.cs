using SharpCompress.Common;

namespace Servitor.Core;

public sealed record ArchiveMatch(string Name, int Unchanged, int Changed, bool SameFiles);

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

    public Deployment Preview(string archive) => Deployment.Preview(this, archive);

    internal IReadOnlyList<ArchiveMatch> Record(string name, Release incoming)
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
