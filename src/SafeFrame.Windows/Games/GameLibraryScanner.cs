using Microsoft.Win32;
using SafeFrame.Core.Games;

namespace SafeFrame.Windows.Games;

/// <summary>
/// Finds installed games from launcher metadata only (Steam manifests, Epic manifests, GOG registry).
/// Read-only: never opens game folders for writing and never reads game config files.
/// </summary>
public sealed class GameLibraryScanner
{
    private readonly Func<string?> _steamPath;
    private readonly string _epicManifestDir;
    private readonly bool _includeGog;

    public GameLibraryScanner(Func<string?>? steamPath = null, string? epicManifestDir = null, bool includeGog = true)
    {
        _steamPath = steamPath ?? (() => Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") as string);
        _epicManifestDir = epicManifestDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
        _includeGog = includeGog;
    }

    public sealed record ScanResult(IReadOnlyList<DetectedGame> Games, IReadOnlyList<string> Warnings);

    public ScanResult Scan()
    {
        var games = new List<DetectedGame>();
        var warnings = new List<string>();
        Run("Steam", warnings, () => games.AddRange(ScanSteam()));
        Run("Epic Games", warnings, () => games.AddRange(ScanEpic()));
        if (_includeGog) Run("GOG", warnings, () => games.AddRange(ScanGog()));
        var unique = games
            .GroupBy(g => g.Id, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new ScanResult(unique, warnings);
    }

    private static void Run(string name, List<string> warnings, Action a)
    {
        try { a(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { warnings.Add($"{name}: library could not be read ({ex.GetType().Name})."); }
    }

    private IEnumerable<DetectedGame> ScanSteam()
    {
        var steam = _steamPath();
        if (string.IsNullOrWhiteSpace(steam)) yield break;
        steam = Path.GetFullPath(steam.Replace('/', '\\'));
        var libraries = new List<string> { steam };
        var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
            libraries.AddRange(SteamLibraryParser.LibraryPaths(File.ReadAllText(vdf)));

        foreach (var lib in libraries.Select(l => l.Replace(@"\\", @"\")).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Path.IsPathFullyQualified(lib)) continue;
            var steamapps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(steamapps)) continue;
            foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
            {
                var g = SteamLibraryParser.ParseAppManifest(File.ReadAllText(acf), steamapps);
                if (g is not null && Directory.Exists(g.InstallDirectory)) yield return g;
            }
        }
    }

    private IEnumerable<DetectedGame> ScanEpic()
    {
        if (!Directory.Exists(_epicManifestDir)) yield break;
        foreach (var item in Directory.EnumerateFiles(_epicManifestDir, "*.item"))
        {
            var g = EpicManifestParser.Parse(File.ReadAllText(item));
            if (g is null || !Directory.Exists(g.InstallDirectory)) continue;
            if (g.ExecutablePath is not null && !File.Exists(g.ExecutablePath)) g = g with { ExecutablePath = null };
            yield return g;
        }
    }

    private static IEnumerable<DetectedGame> ScanGog()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        if (root is null) yield break;
        foreach (var id in root.GetSubKeyNames())
        {
            using var k = root.OpenSubKey(id);
            var name = k?.GetValue("gameName") as string;
            var path = k?.GetValue("path") as string;
            var exe = k?.GetValue("exe") as string;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;
            yield return new DetectedGame
            {
                Id = "gog:" + id, Name = name, Source = GameSource.Gog, InstallDirectory = path,
                ExecutablePath = !string.IsNullOrWhiteSpace(exe) && File.Exists(exe) ? exe : null,
            };
        }
    }
}
