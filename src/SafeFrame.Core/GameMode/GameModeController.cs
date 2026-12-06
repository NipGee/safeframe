using SafeFrame.Core.Analysis;
using SafeFrame.Core.Changes;
using SafeFrame.Core.Games;
using SafeFrame.Core.Logging;
using SafeFrame.Core.Recommendations;
using SafeFrame.Core.Safety;

namespace SafeFrame.Core.GameMode;

/// <summary>Facts about the PC Game Mode needs at the moment a game starts.</summary>
public interface IGameModeHost
{
    EnvironmentFlags Environment { get; }
    bool IsHighPerformancePlanAvailable();
}

/// <summary>Registers/unregisters a sign-in task that restores temporary changes after a crash or restart.</summary>
public interface IRecoveryRegistration
{
    bool IsRegistered { get; }
    void Register();
    void Unregister();
}

public enum GameModeState { Off, Watching, Active, NeedsReapproval, Failed }

public sealed record GameModeStatus(GameModeState State, string Message, string? GameName = null, Guid? SessionId = null);

/// <summary>
/// Watches for a profiled game, applies its temporary changes through the journaled
/// <see cref="ChangeEngine"/> when it starts, and restores them when it exits.
/// Call <see cref="Tick"/> periodically from one thread.
/// </summary>
public sealed class GameModeController
{
    private readonly GameProfileService _profiles;
    private readonly IProcessSource _processes;
    private readonly IExecutableInspector _inspector;
    private readonly ChangeEngine _engine;
    private readonly IChangeHandler _priority;
    private readonly IChangeHandler? _power;
    private readonly IGameModeHost _host;
    private readonly IRecoveryRegistration? _recovery;
    private readonly ILogSink _log;

    private ProcessInfo? _activeGame;
    private GameProfile? _activeProfile;
    private Guid? _activeSession;
    // Game instances we already decided about (hash mismatch / failure), so we don't retry every tick.
    private readonly HashSet<string> _skipInstances = new(StringComparer.OrdinalIgnoreCase);

    public GameModeController(GameProfileService profiles, IProcessSource processes, IExecutableInspector inspector,
        ChangeEngine engine, IChangeHandler priorityHandler, IChangeHandler? powerHandler, IGameModeHost host,
        IRecoveryRegistration? recovery = null, ILogSink? log = null)
    {
        _profiles = profiles;
        _processes = processes;
        _inspector = inspector;
        _engine = engine;
        _priority = priorityHandler;
        _power = powerHandler;
        _host = host;
        _recovery = recovery;
        _log = log ?? NullLogSink.Instance;
    }

    public GameModeStatus Status { get; private set; } = new(GameModeState.Off, "Game Mode is off.");

    public GameModeStatus Tick()
    {
        var settings = _profiles.Settings();
        if (!settings.Enabled)
        {
            if (_activeGame is not null) RestoreActive("Game Mode was turned off");
            return Status = new(GameModeState.Off, "Game Mode is off.");
        }

        var running = _processes.Snapshot();

        if (_activeGame is { } game)
        {
            if (running.Any(p => p.Pid == game.Pid && p.StartTimeUtc == game.StartTimeUtc))
                return Status;
            RestoreActive($"{_activeProfile?.Name} closed");
        }

        var profiles = _profiles.Profiles().Where(p => p.Enabled).ToList();
        foreach (var proc in running)
        {
            var profile = profiles.FirstOrDefault(p => string.Equals(p.ExecutablePath, proc.Path, StringComparison.OrdinalIgnoreCase));
            if (profile is null || proc.SessionId != _processes.CurrentSessionId) continue;
            if (_skipInstances.Contains(proc.Target)) continue;
            return Status = Activate(profile, proc, running);
        }

        if (Status.State is not (GameModeState.NeedsReapproval or GameModeState.Failed) ||
            !running.Any(p => _skipInstances.Contains(p.Target)))
            Status = new(GameModeState.Watching, profiles.Count == 0
                ? "Watching, but no game profiles are enabled."
                : $"Watching for {profiles.Count} game(s).");
        return Status;
    }

    /// <summary>Restores everything Game Mode changed (used when the app exits or the user presses "Restore now").</summary>
    public void Stop()
    {
        if (_activeGame is not null) RestoreActive("SafeFrame is closing");
        Status = new(GameModeState.Off, "Game Mode is off.");
    }

    /// <summary>Builds the exact list of temporary changes for a running game. Public for preview and tests.</summary>
    public IReadOnlyList<ProposedChange> PlanChanges(GameProfile profile, ProcessInfo game, IReadOnlyList<ProcessInfo> running)
    {
        var changes = new List<ProposedChange>();

        if (profile.Priority == PriorityBoost.AboveNormal && !ProcessSafety.IsProtectedName(game.Name))
        {
            var current = SafeRead(_priority, game.Target);
            if (current == PriorityValues.Normal)
                changes.Add(Priority(game, current, PriorityValues.AboveNormal, $"{profile.Name} priority"));
        }

        foreach (var app in running.Where(p => p.SessionId == _processes.CurrentSessionId && p.Pid != game.Pid &&
                     profile.DeprioritizeApps.Contains(p.Name, StringComparer.OrdinalIgnoreCase) &&
                     !ProcessSafety.IsProtectedName(p.Name)))
        {
            var current = SafeRead(_priority, app.Target);
            if (current == PriorityValues.Normal)
                changes.Add(Priority(app, current, PriorityValues.BelowNormal, $"{app.Name} (PID {app.Pid}) priority"));
        }

        var env = _host.Environment;
        if (profile.UseHighPerformancePower && _power is not null && !env.OnBattery && !env.IsVirtualMachine &&
            !env.PowerSchemePolicyControlled && _host.IsHighPerformancePlanAvailable())
        {
            var current = SafeRead(_power, "active");
            var target = KnownPowerSchemes.HighPerformance.ToString();
            if (current is not null && !string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
                changes.Add(new ProposedChange
                {
                    Kind = ChangeKinds.PowerScheme, Target = "active", DisplayName = "Active power plan",
                    CurrentValue = current, CurrentDisplay = _power.Describe("active", current),
                    NewValue = target, NewDisplay = _power.Describe("active", target), IsTemporary = true,
                });
        }
        return changes;
    }

    private GameModeStatus Activate(GameProfile profile, ProcessInfo game, IReadOnlyList<ProcessInfo> running)
    {
        // Verify identity before trusting the process: same file the user approved?
        string hash;
        try { hash = _inspector.Inspect(game.Path).Sha256; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _skipInstances.Add(game.Target);
            return new(GameModeState.Failed, $"Couldn't verify {profile.Name}: {ex.Message}", profile.Name);
        }
        if (!string.Equals(hash, profile.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            _skipInstances.Add(game.Target);
            _log.Write("gamemode.hash-mismatch", new Dictionary<string, object?> { ["profile"] = profile.Id });
            return new(GameModeState.NeedsReapproval,
                $"{profile.Name}'s program file changed (probably a game update). Game Mode is paused for it until you re-approve it on the Game Profiles page.",
                profile.Name);
        }

        var env = _host.Environment;
        if (!env.IsSupportedOs || env.IsManagedDevice || env.IsSMode)
        {
            _skipInstances.Add(game.Target);
            return new(GameModeState.Failed, "Game Mode can't make changes on this PC (unsupported or managed).", profile.Name);
        }

        var changes = PlanChanges(profile, game, running);
        _activeGame = game;
        _activeProfile = profile;
        _activeSession = null;
        if (changes.Count == 0)
            return new(GameModeState.Active, $"{profile.Name} is running. Nothing needed changing.", profile.Name);

        var rec = new Recommendation
        {
            Id = "gamemode:" + profile.Id,
            Title = $"Game Mode: {profile.Name}",
            Category = RecommendationCategory.Gaming,
            EstimatedImpact = ImpactLevel.Low,
            Risk = RiskLevel.Low,
            Explanation = "Temporary changes from this game's profile.",
            AffectedAreas = "Deprioritized apps may respond more slowly while you play.",
            ReversalMethod = "Restored automatically when the game closes, when SafeFrame starts, or at sign-in.",
            ProposedChanges = changes,
        };

        try { _recovery?.Register(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            _log.Write("gamemode.recovery-register-failed", new Dictionary<string, object?> { ["error"] = ex.Message });
        }

        ChangeSession session;
        try { session = _engine.Apply(rec, new SafetyContext(env, ChangesAllowed: true)); }
        catch (ChangeRejectedException ex)
        {
            _skipInstances.Add(game.Target);
            _activeGame = null;
            UnregisterIfIdle();
            return new(GameModeState.Failed, $"Game Mode didn't apply: {ex.Message}", profile.Name);
        }

        if (session.Status != SessionStatus.Applied)
        {
            _skipInstances.Add(game.Target);
            _activeGame = null;
            UnregisterIfIdle();
            return new(GameModeState.Failed, $"Game Mode couldn't apply all changes for {profile.Name} and rolled them back. " + string.Join(" ", session.Notes), profile.Name, session.Id);
        }

        _activeSession = session.Id;
        var applied = session.Entries.Count(e => e.State == EntryState.Applied);
        _log.Write("gamemode.active", new Dictionary<string, object?> { ["profile"] = profile.Id, ["changes"] = applied });
        return new(GameModeState.Active, $"{profile.Name} is running — {applied} temporary change(s) in effect.", profile.Name, session.Id);
    }

    private void RestoreActive(string reason)
    {
        var name = _activeProfile?.Name;
        if (_activeSession is { } id)
        {
            try
            {
                var s = _engine.Undo(id);
                _log.Write("gamemode.restored", new Dictionary<string, object?> { ["status"] = s.Status.ToString(), ["reason"] = reason });
                Status = new(GameModeState.Watching, $"{reason}; temporary changes restored ({s.Status}).", name, id);
            }
            catch (ChangeRejectedException)
            {
                Status = new(GameModeState.Watching, $"{reason}; nothing left to restore.", name, id);
            }
        }
        else Status = new(GameModeState.Watching, $"{reason}.", name);
        _activeGame = null;
        _activeProfile = null;
        _activeSession = null;
        UnregisterIfIdle();
    }

    private void UnregisterIfIdle()
    {
        if (_recovery is null || !_recovery.IsRegistered) return;
        if (_engine.History().Any(s => s.IsTemporary && (s.CanUndo || s.Status == SessionStatus.InProgress))) return;
        try { _recovery.Unregister(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
    }

    private static string? SafeRead(IChangeHandler handler, string target)
    {
        try { return handler.ReadCurrent(target); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    private static ProposedChange Priority(ProcessInfo p, string current, string next, string display) => new()
    {
        Kind = ChangeKinds.ProcessPriority, Target = p.Target, DisplayName = display,
        CurrentValue = current, CurrentDisplay = Pretty(current), NewValue = next, NewDisplay = Pretty(next), IsTemporary = true,
    };

    public static string Pretty(string priority) => priority switch
    {
        PriorityValues.AboveNormal => "Above normal",
        PriorityValues.BelowNormal => "Below normal",
        _ => priority,
    };
}
