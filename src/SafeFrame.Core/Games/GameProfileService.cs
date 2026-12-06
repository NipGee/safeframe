using SafeFrame.Core.GameMode;
using SafeFrame.Core.Persistence;

namespace SafeFrame.Core.Games;

public sealed class GameLibrary
{
    public List<GameProfile> Profiles { get; set; } = new();
    public GameModeSettings GameMode { get; set; } = new();
}

public sealed class ProfileRejectedException(string message) : Exception(message);

/// <summary>Creates, validates and stores per-game profiles.</summary>
public sealed class GameProfileService
{
    private readonly AtomicJsonFile<GameLibrary> _file;
    private readonly IExecutableInspector _inspector;
    private readonly Func<string, bool> _fileExists;

    public GameProfileService(string path, IExecutableInspector inspector, Func<string, bool>? fileExists = null)
    {
        _file = new AtomicJsonFile<GameLibrary>(path);
        _inspector = inspector;
        _fileExists = fileExists ?? File.Exists;
    }

    public GameLibrary Load() => _file.Load();

    public IReadOnlyList<GameProfile> Profiles() => _file.Load().Profiles;

    public GameModeSettings Settings() => _file.Load().GameMode;

    public void SaveSettings(GameModeSettings settings)
    {
        var lib = _file.Load();
        settings.PollSeconds = Math.Clamp(settings.PollSeconds, 1, 30);
        lib.GameMode = settings;
        _file.Save(lib);
    }

    /// <summary>Adds or replaces a profile after validating and pinning the executable.</summary>
    public GameProfile AddOrUpdate(string id, string name, GameSource source, string executablePath,
        PriorityBoost priority = PriorityBoost.AboveNormal, bool useHighPerformancePower = false,
        IEnumerable<string>? deprioritizeApps = null)
    {
        if (!PathSafety.TryValidateExecutable(executablePath, _fileExists, out var full, out var error))
            throw new ProfileRejectedException(error);
        if (ProcessSafety.IsProtectedName(Path.GetFileNameWithoutExtension(full)))
            throw new ProfileRejectedException("That program is a system, security or anti-cheat component and can't be used as a game profile.");
        var cleanName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(full) : name.Trim();
        if (cleanName.Length > 120) cleanName = cleanName[..120];

        var apps = NormalizeApps(deprioritizeApps, Path.GetFileNameWithoutExtension(full));
        var identity = _inspector.Inspect(full);
        var lib = _file.Load();
        var profileId = string.IsNullOrWhiteSpace(id) ? "manual:" + identity.Sha256[..16] : id;
        if (lib.Profiles.Any(p => p.Id != profileId && string.Equals(p.ExecutablePath, full, StringComparison.OrdinalIgnoreCase)))
            throw new ProfileRejectedException("A profile for that program already exists.");

        var profile = new GameProfile
        {
            Id = profileId, Name = cleanName, Source = source, ExecutablePath = full,
            Sha256 = identity.Sha256, Signer = identity.SignatureValid ? identity.Signer : null,
            Priority = priority, UseHighPerformancePower = useHighPerformancePower, DeprioritizeApps = apps,
        };
        lib.Profiles.RemoveAll(p => p.Id == profileId);
        lib.Profiles.Add(profile);
        _file.Save(lib);
        return profile;
    }

    /// <summary>Updates options only (exe and pinned hash unchanged).</summary>
    public void UpdateOptions(string id, bool enabled, PriorityBoost priority, bool useHighPerformancePower, IEnumerable<string> deprioritizeApps)
    {
        var lib = _file.Load();
        var p = lib.Profiles.FirstOrDefault(x => x.Id == id) ?? throw new ProfileRejectedException("Profile not found.");
        p.Enabled = enabled;
        p.Priority = priority;
        p.UseHighPerformancePower = useHighPerformancePower;
        p.DeprioritizeApps = NormalizeApps(deprioritizeApps, Path.GetFileNameWithoutExtension(p.ExecutablePath));
        _file.Save(lib);
    }

    /// <summary>Re-pins the hash after the user confirms a game update.</summary>
    public GameProfile Repin(string id)
    {
        var lib = _file.Load();
        var p = lib.Profiles.FirstOrDefault(x => x.Id == id) ?? throw new ProfileRejectedException("Profile not found.");
        var identity = _inspector.Inspect(p.ExecutablePath);
        p.Sha256 = identity.Sha256;
        p.Signer = identity.SignatureValid ? identity.Signer : null;
        _file.Save(lib);
        return p;
    }

    public void Remove(string id)
    {
        var lib = _file.Load();
        lib.Profiles.RemoveAll(p => p.Id == id);
        _file.Save(lib);
    }

    private static List<string> NormalizeApps(IEnumerable<string>? apps, string gameName)
    {
        var result = new List<string>();
        foreach (var raw in apps ?? Enumerable.Empty<string>())
        {
            var n = raw.Trim();
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
            if (n.Length == 0 || n.Length > 100 || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            if (ProcessSafety.IsProtectedName(n))
                throw new ProfileRejectedException($"\"{n}\" is a system, security, audio, input or anti-cheat process and can't be deprioritized.");
            if (string.Equals(n, gameName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!result.Contains(n, StringComparer.OrdinalIgnoreCase)) result.Add(n);
        }
        return result;
    }
}
