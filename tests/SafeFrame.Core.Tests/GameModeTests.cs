using SafeFrame.Core.Analysis;
using SafeFrame.Core.Changes;
using SafeFrame.Core.GameMode;
using SafeFrame.Core.Games;

namespace SafeFrame.Core.Tests;

internal sealed class FakeInspector : IExecutableInspector
{
    public Dictionary<string, string> Hashes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ExecutableIdentity Inspect(string path) => new()
    {
        FullPath = path, SizeBytes = 1, SignatureValid = true, Signer = "Test Studio",
        Sha256 = Hashes.TryGetValue(path, out var h) ? h : "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
    };
}

internal sealed class FakeProcesses : IProcessSource
{
    public int CurrentSessionId => 1;
    public List<ProcessInfo> Running { get; } = new();
    public IReadOnlyList<ProcessInfo> Snapshot() => Running.ToList();

    public ProcessInfo Start(int pid, string path, int session = 1)
    {
        var p = new ProcessInfo(pid, new DateTime(2026, 1, 1, 0, 0, pid % 60, DateTimeKind.Utc), path, Path.GetFileNameWithoutExtension(path), session);
        Running.Add(p);
        return p;
    }

    public void Exit(ProcessInfo p) => Running.Remove(p);
}

/// <summary>In-memory priorities keyed by process target; exited processes are "gone".</summary>
internal sealed class FakePriority : IChangeHandler, IEphemeralTargetHandler
{
    private readonly FakeProcesses _procs;
    public FakePriority(FakeProcesses procs) => _procs = procs;
    public Dictionary<string, string> Priority { get; } = new();
    public string? FailOnTargetContaining { get; set; }

    public string Kind => ChangeKinds.ProcessPriority;
    public bool TargetExists(string target) => _procs.Running.Any(p => p.Target == target);
    public string ReadCurrent(string target)
    {
        if (!TargetExists(target)) throw new InvalidOperationException("gone");
        return Priority.TryGetValue(target, out var v) ? v : PriorityValues.Normal;
    }
    public string Describe(string target, string value) => value;
    public bool IsAllowed(string target, string value, out string reason)
    {
        reason = "";
        return PriorityValues.Writable.Contains(value);
    }
    public void Apply(string target, string value)
    {
        if (FailOnTargetContaining is { } f && target.Contains(f) && value != PriorityValues.Normal)
            throw new InvalidOperationException("access denied");
        Priority[target] = value;
    }
}

internal sealed class FakeHost : IGameModeHost
{
    public EnvironmentFlags Environment { get; set; } = Build.GoodEnv;
    public bool HighPerf { get; set; } = true;
    public bool IsHighPerformancePlanAvailable() => HighPerf;
}

internal sealed class FakeRecovery : IRecoveryRegistration
{
    public bool IsRegistered { get; private set; }
    public int Registrations { get; private set; }
    public void Register() { IsRegistered = true; Registrations++; }
    public void Unregister() => IsRegistered = false;
}

/// <summary>Power handler over a single in-memory value; only "active" target.</summary>
internal sealed class FakePower : IChangeHandler
{
    public string Value { get; set; } = KnownPowerSchemes.Balanced.ToString();
    public string Kind => ChangeKinds.PowerScheme;
    public string ReadCurrent(string target) => Value;
    public string Describe(string target, string value) => value;
    public bool IsAllowed(string target, string value, out string reason) { reason = ""; return Guid.TryParse(value, out _); }
    public void Apply(string target, string value) => Value = value;
}

public sealed class GameModeTests : IDisposable
{
    private const string GameExe = @"D:\Games\Space\space.exe";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sf-gm-" + Guid.NewGuid().ToString("N"));
    private readonly FakeProcesses _procs = new();
    private readonly FakePriority _prio;
    private readonly FakePower _power = new();
    private readonly FakeHost _host = new();
    private readonly FakeRecovery _recovery = new();
    private readonly FakeInspector _inspector = new();
    private readonly MemoryJournal _journal = new();
    private readonly GameProfileService _profiles;

    public GameModeTests()
    {
        _prio = new FakePriority(_procs);
        _profiles = new GameProfileService(Path.Combine(_dir, "games.json"), _inspector, _ => true);
    }

    private ChangeEngine Engine() => new(new IChangeHandler[] { _prio, _power }, _journal);

    private GameModeController Controller(ChangeEngine? engine = null) =>
        new(_profiles, _procs, _inspector, engine ?? Engine(), _prio, _power, _host, _recovery);

    private GameProfile AddProfile(bool power = false, params string[] apps)
    {
        var p = _profiles.AddOrUpdate("steam:1", "Space Game", GameSource.Steam, GameExe, PriorityBoost.AboveNormal, power, apps);
        var s = _profiles.Settings(); s.Enabled = true; _profiles.SaveSettings(s);
        return p;
    }

    [Fact]
    public void Off_by_default_and_changes_nothing()
    {
        _profiles.AddOrUpdate("steam:1", "Space Game", GameSource.Steam, GameExe);
        _procs.Start(100, GameExe);
        Assert.Equal(GameModeState.Off, Controller().Tick().State);
        Assert.Empty(_prio.Priority);
        Assert.Empty(_journal.LoadAll());
    }

    [Fact]
    public void Game_start_applies_temporary_changes_and_exit_restores_them()
    {
        AddProfile(power: false, "OneDrive");
        var gm = Controller();
        Assert.Equal(GameModeState.Watching, gm.Tick().State);

        var game = _procs.Start(100, GameExe);
        var od = _procs.Start(200, @"C:\Users\x\AppData\Local\Microsoft\OneDrive\OneDrive.exe");
        var other = _procs.Start(300, @"C:\Apps\Other\other.exe");
        var st = gm.Tick();
        Assert.Equal(GameModeState.Active, st.State);
        Assert.Equal(PriorityValues.AboveNormal, _prio.Priority[game.Target]);
        Assert.Equal(PriorityValues.BelowNormal, _prio.Priority[od.Target]);
        Assert.False(_prio.Priority.ContainsKey(other.Target));
        Assert.True(_recovery.IsRegistered);
        var session = _journal.LoadAll().Single();
        Assert.True(session.IsTemporary);
        Assert.Equal(SessionStatus.Applied, session.Status);

        Assert.Equal(GameModeState.Active, gm.Tick().State); // still running: no re-apply
        Assert.Single(_journal.LoadAll());

        _procs.Exit(game);
        Assert.Equal(GameModeState.Watching, gm.Tick().State);
        Assert.Equal(PriorityValues.Normal, _prio.Priority[od.Target]);
        Assert.Equal(SessionStatus.Undone, _journal.LoadAll().Single().Status);
        Assert.False(_recovery.IsRegistered);
    }

    [Fact]
    public void Exited_background_app_counts_as_restored()
    {
        AddProfile(power: false, "Discord");
        var gm = Controller();
        var game = _procs.Start(100, GameExe);
        var discord = _procs.Start(200, @"C:\Apps\Discord\Discord.exe");
        gm.Tick();
        _procs.Exit(discord);
        _procs.Exit(game);
        gm.Tick();
        var s = _journal.LoadAll().Single();
        Assert.Equal(SessionStatus.Undone, s.Status);
        Assert.All(s.Entries, e => Assert.Equal(EntryState.Reverted, e.State));
        Assert.Contains(s.Notes, n => n.Contains("no longer running"));
    }

    [Fact]
    public void Changed_executable_pauses_game_mode_until_reapproved()
    {
        AddProfile();
        _inspector.Hashes[GameExe] = "BBBB"; // game updated after profile was created
        var gm = Controller();
        _procs.Start(100, GameExe);
        var st = gm.Tick();
        Assert.Equal(GameModeState.NeedsReapproval, st.State);
        Assert.Empty(_prio.Priority);
        Assert.Equal(GameModeState.NeedsReapproval, gm.Tick().State); // no retry / no flip-flop
        Assert.Empty(_journal.LoadAll());

        _profiles.Repin("steam:1");
        _procs.Running.Clear();
        _procs.Start(101, GameExe); // next launch
        Assert.Equal(GameModeState.Active, gm.Tick().State);
    }

    [Fact]
    public void Game_already_above_normal_is_left_alone()
    {
        AddProfile();
        var game = _procs.Start(100, GameExe);
        _prio.Priority[game.Target] = PriorityValues.High; // the game set this itself
        var st = Controller().Tick();
        Assert.Equal(GameModeState.Active, st.State);
        Assert.Contains("Nothing needed changing", st.Message);
        Assert.Equal(PriorityValues.High, _prio.Priority[game.Target]);
        Assert.Empty(_journal.LoadAll());
        Assert.False(_recovery.IsRegistered);
    }

    [Fact]
    public void Processes_in_other_sessions_are_ignored()
    {
        AddProfile(power: false, "OneDrive");
        var gm = Controller();
        _procs.Start(100, GameExe, session: 2);
        Assert.Equal(GameModeState.Watching, gm.Tick().State);

        var game = _procs.Start(101, GameExe);
        var foreign = _procs.Start(200, @"C:\OneDrive\OneDrive.exe", session: 2);
        gm.Tick();
        Assert.False(_prio.Priority.ContainsKey(foreign.Target));
        Assert.Equal(PriorityValues.AboveNormal, _prio.Priority[game.Target]);
    }

    [Fact]
    public void Power_plan_only_when_plugged_in_and_available()
    {
        AddProfile(power: true);
        _host.Environment = Build.GoodEnv with { HasBattery = true, OnBattery = true };
        var gm = Controller();
        var game = _procs.Start(100, GameExe);
        gm.Tick();
        Assert.Equal(KnownPowerSchemes.Balanced.ToString(), _power.Value);

        _procs.Exit(game); gm.Tick();
        _host.Environment = Build.GoodEnv;
        _procs.Start(101, GameExe);
        gm.Tick();
        Assert.Equal(KnownPowerSchemes.HighPerformance.ToString(), _power.Value);

        _procs.Running.Clear();
        gm.Tick();
        Assert.Equal(KnownPowerSchemes.Balanced.ToString(), _power.Value);
    }

    [Fact]
    public void Missing_high_performance_plan_skips_power_change()
    {
        AddProfile(power: true);
        _host.HighPerf = false;
        _procs.Start(100, GameExe);
        Controller().Tick();
        Assert.Equal(KnownPowerSchemes.Balanced.ToString(), _power.Value);
    }

    [Fact]
    public void Managed_or_unsupported_pc_changes_nothing()
    {
        AddProfile();
        _host.Environment = Build.GoodEnv with { IsManagedDevice = true };
        _procs.Start(100, GameExe);
        Assert.Equal(GameModeState.Failed, Controller().Tick().State);
        Assert.Empty(_prio.Priority);
    }

    [Fact]
    public void Partial_failure_rolls_back_everything_and_does_not_retry()
    {
        AddProfile(power: false, "OneDrive");
        _prio.FailOnTargetContaining = "OneDrive";
        var gm = Controller();
        var game = _procs.Start(100, GameExe);
        _procs.Start(200, @"C:\OneDrive\OneDrive.exe");
        var st = gm.Tick();
        Assert.Equal(GameModeState.Failed, st.State);
        Assert.Equal(PriorityValues.Normal, _prio.Priority[game.Target]); // rolled back
        Assert.Equal(SessionStatus.RolledBack, _journal.LoadAll().Single().Status);
        gm.Tick();
        Assert.Single(_journal.LoadAll()); // not retried every tick
        Assert.False(_recovery.IsRegistered);
    }

    [Fact]
    public void Turning_game_mode_off_restores_immediately()
    {
        AddProfile();
        var gm = Controller();
        var game = _procs.Start(100, GameExe);
        gm.Tick();
        var s = _profiles.Settings(); s.Enabled = false; _profiles.SaveSettings(s);
        Assert.Equal(GameModeState.Off, gm.Tick().State);
        Assert.Equal(PriorityValues.Normal, _prio.Priority[game.Target]);
    }

    [Fact]
    public void Stop_restores_when_app_closes()
    {
        AddProfile();
        var gm = Controller();
        var game = _procs.Start(100, GameExe);
        gm.Tick();
        gm.Stop();
        Assert.Equal(PriorityValues.Normal, _prio.Priority[game.Target]);
        Assert.Equal(GameModeState.Off, gm.Status.State);
    }

    [Fact]
    public void Killing_the_optimizer_mid_game_is_recovered_on_next_start()
    {
        AddProfile(power: true, "OneDrive");
        var game = _procs.Start(100, GameExe);
        var od = _procs.Start(200, @"C:\OneDrive\OneDrive.exe");
        Controller().Tick();
        Assert.Equal(KnownPowerSchemes.HighPerformance.ToString(), _power.Value);
        // SafeFrame is killed here: no Stop(), no exit handling. The game keeps running.

        var recovered = Engine().RecoverOnStartup(); // next launch, or "safeframe-cli recover" at sign-in
        Assert.Equal(SessionStatus.Undone, recovered.Single().Status);
        Assert.Equal(KnownPowerSchemes.Balanced.ToString(), _power.Value);
        Assert.Equal(PriorityValues.Normal, _prio.Priority[game.Target]);
        Assert.Equal(PriorityValues.Normal, _prio.Priority[od.Target]);
    }

    [Fact]
    public void Restart_after_crash_recovers_power_plan_even_though_processes_are_gone()
    {
        AddProfile(power: true, "OneDrive");
        _procs.Start(100, GameExe);
        _procs.Start(200, @"C:\OneDrive\OneDrive.exe");
        Controller().Tick();
        _procs.Running.Clear(); // Windows restarted: every process is gone, power plan persisted

        var recovered = Engine().RecoverOnStartup().Single();
        Assert.Equal(SessionStatus.Undone, recovered.Status);
        Assert.Equal(KnownPowerSchemes.Balanced.ToString(), _power.Value);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}

public sealed class GameProfileServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sf-gp-" + Guid.NewGuid().ToString("N"));
    private readonly FakeInspector _inspector = new();
    private GameProfileService Service() => new(Path.Combine(_dir, "games.json"), _inspector, _ => true);

    [Fact]
    public void Profile_pins_hash_and_persists()
    {
        _inspector.Hashes[@"D:\G\game.exe"] = "1234567890ABCDEF1234567890ABCDEF";
        var p = Service().AddOrUpdate("", "", GameSource.Manual, @"D:\G\game.exe", deprioritizeApps: new[] { "OneDrive.exe", " Teams ", "onedrive" });
        Assert.Equal("manual:1234567890ABCDEF", p.Id);
        Assert.Equal("game", p.Name);
        Assert.Equal(new[] { "OneDrive", "Teams" }, p.DeprioritizeApps);
        Assert.Equal("Test Studio", p.Signer);
        Assert.Equal("1234567890ABCDEF1234567890ABCDEF", Service().Profiles().Single().Sha256);
    }

    [Fact]
    public void Protected_programs_rejected()
    {
        Assert.Throws<ProfileRejectedException>(() => Service().AddOrUpdate("", "", GameSource.Manual, @"D:\AC\EasyAntiCheat.exe"));
        Assert.Throws<ProfileRejectedException>(() => Service().AddOrUpdate("", "", GameSource.Manual, @"D:\G\game.exe", deprioritizeApps: new[] { "MsMpEng" }));
        Assert.Throws<ProfileRejectedException>(() => Service().AddOrUpdate("", "", GameSource.Manual, @"D:\G\game.exe", deprioritizeApps: new[] { "vgc" }));
        Assert.Throws<ProfileRejectedException>(() => Service().AddOrUpdate("", "", GameSource.Manual, @"\\srv\g\game.exe"));
    }

    [Fact]
    public void Duplicate_executable_rejected_and_game_not_in_own_deprioritize_list()
    {
        var s = Service();
        var p = s.AddOrUpdate("steam:1", "A", GameSource.Steam, @"D:\G\game.exe", deprioritizeApps: new[] { "game" });
        Assert.Empty(p.DeprioritizeApps);
        Assert.Throws<ProfileRejectedException>(() => s.AddOrUpdate("steam:2", "B", GameSource.Steam, @"D:\G\GAME.exe"));
    }

    [Fact]
    public void Settings_poll_interval_clamped()
    {
        var s = Service();
        s.SaveSettings(new GameModeSettings { Enabled = true, PollSeconds = 0 });
        Assert.Equal(1, s.Settings().PollSeconds);
        Assert.True(s.Settings().Enabled);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
