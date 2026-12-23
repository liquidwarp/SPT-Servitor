using System.Text.RegularExpressions;

namespace Servitor.Core;

public static class GamePaths
{
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();
    internal static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    internal const string ServerMods = "SPT_Runtime/user/mods";
    internal const string Plugins = "BepInEx/plugins";
    internal const string Config = "BepInEx/config";
    internal static readonly string[] ClientMods =
        [Plugins, "BepInEx/patchers", Config, "BepInEx/scripts"];
    internal static readonly string[] ModRoots = [.. ClientMods, ServerMods];

    internal static bool IsServerMod(string path) => Comparer.Equals(path, ServerMods) || Under(path, ServerMods);

    internal static bool Under(string path, string root) =>
        path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsLicenseFile(string path) => LicenseName.IsMatch(Path.GetFileName(path));

    private static readonly Regex LicenseName = new(
        @"^(?:LICEN[CS]ES?|UNLICENSE|COPYING)(?:[-_][a-z0-9-]+(?:\.\d+)*|\.LESSER)?(?:\.(?:txt|md|rst|html?))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static IEnumerable<string> Parents(string path)
    {
        for (int slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            yield return path[..slash];
    }

    internal static bool InStockPluginFolder(string path) =>
        Comparer.Equals(path, "BepInEx/plugins/spt") || Under(path, "BepInEx/plugins/spt") ||
        Comparer.Equals(path, "BepInEx/plugins/sptushonka") || Under(path, "BepInEx/plugins/sptushonka");

    internal static bool IsStockFile(string path) =>
        InStockPluginFolder(path) ||
        Comparer.Equals(path, "BepInEx/patchers/spt-prepatch.dll") ||
        Comparer.Equals(path, "BepInEx/patchers/sptushonka-prepatch.dll") ||
        Comparer.Equals(path, "BepInEx/config/BepInEx.cfg") ||
        Comparer.Equals(path, "BepInEx/config/com.bepis.bepinex.configurationmanager.cfg");

    private static bool IsModFolder(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash >= 0 && ModRoots.Contains(path[..slash], Comparer);
    }

    internal static bool InsideModFolder(string path) =>
        ModRoots.Any(root => Under(path, root) && path.IndexOf('/', root.Length + 1) >= 0);

    // Scan each mod once at its root. Cleanup may also remove folders below it.
    internal static bool IsCleanupRoot(string path) => IsModFolder(path) && !InStockPluginFolder(path);

    internal static bool IsCleanupFolder(string path) =>
        (IsModFolder(path) || InsideModFolder(path)) && !InStockPluginFolder(path);

    internal static string Validate(string name)
    {
        var normalized = name.Replace('\\', '/');
        foreach (var part in normalized.Split('/'))
        {
            if (part.Length is 0 or > 255 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(InvalidNameChars) >= 0 ||
                Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidDataException($"Invalid Windows path: {name}");
        }
        return normalized;
    }

    internal static string Root(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        CheckLinks(full);
        return full;
    }

    public static bool IsGameFolder(string path) =>
        File.Exists(Path.Combine(path, "EscapeFromTarkov.exe")) && Directory.Exists(Path.Combine(path, "BepInEx"));

    public static string GameRoot(string path)
    {
        var game = Root(path);
        if (!IsGameFolder(game))
            throw new InvalidDataException("Select an SPT folder containing EscapeFromTarkov.exe and BepInEx.");
        return game;
    }

    public static (string Server, string Launcher) LaunchPaths(string game)
    {
        var root = GameRoot(game);
        string Required(string name)
        {
            var path = Target(root, $"SPT_Runtime/{name}");
            if (!File.Exists(path)) throw new FileNotFoundException($"{name} was not found in SPT_Runtime.", path);
            return path;
        }

        return (Required("SPT.Server.exe"), Required("SPT.Launcher.exe"));
    }

    internal static void CheckLinks(string path)
    {
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Linked paths are unsupported: {current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static string Target(string root, string relative)
    {
        Validate(relative);
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        CheckLinks(path);
        return path;
    }

}
