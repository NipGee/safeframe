namespace SafeFrame.Core.Games;

public enum GameSource { Steam, Epic, Gog, Manual }

/// <summary>A game found in a launcher's own metadata. Read-only; nothing in the game folder is touched.</summary>
public sealed record DetectedGame
{
    /// <summary>Stable id, e.g. "steam:730" or "epic:Fortnite".</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required GameSource Source { get; init; }
    public required string InstallDirectory { get; init; }
    /// <summary>Main executable when the launcher records it (GOG/Epic). Steam does not, so the user picks it.</summary>
    public string? ExecutablePath { get; init; }
}

/// <summary>Result of inspecting an executable: what SafeFrame pins in a profile.</summary>
public sealed record ExecutableIdentity
{
    public required string FullPath { get; init; }
    public required string Sha256 { get; init; }
    public required long SizeBytes { get; init; }
    /// <summary>Authenticode signer subject when the file has a valid signature; null if unsigned.</summary>
    public string? Signer { get; init; }
    /// <summary>
    /// Full distinguished name of the signer certificate (CN, O, L, C…) when the signature is valid.
    /// Used for same-publisher checks: CAs validate these fields, unlike a bare display name.
    /// </summary>
    public string? SignerSubject { get; init; }
    public bool SignatureValid { get; init; }
}

public interface IExecutableInspector
{
    ExecutableIdentity Inspect(string validatedFullPath);
}

public enum PriorityBoost { None, AboveNormal }

/// <summary>Per-game settings. Everything here is temporary and is restored when the game closes.</summary>
public sealed class GameProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public GameSource Source { get; set; }
    public string ExecutablePath { get; set; } = "";
    /// <summary>Pinned hash. If the exe changes (e.g. a game update) Game Mode pauses for this game until the user re-approves.</summary>
    public string Sha256 { get; set; } = "";
    public string? Signer { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>Raise the game's priority to Above normal (never High or Realtime).</summary>
    public PriorityBoost Priority { get; set; } = PriorityBoost.AboveNormal;
    /// <summary>Switch to the High performance plan while playing, if it exists and the PC is plugged in.</summary>
    public bool UseHighPerformancePower { get; set; }
    /// <summary>Process names (e.g. "OneDrive") the user approved for Below-normal priority while playing.</summary>
    public List<string> DeprioritizeApps { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed class GameModeSettings
{
    /// <summary>Off by default. Turning it on is the user's consent to the profile's temporary changes.</summary>
    public bool Enabled { get; set; }
    public int PollSeconds { get; set; } = 3;
}
