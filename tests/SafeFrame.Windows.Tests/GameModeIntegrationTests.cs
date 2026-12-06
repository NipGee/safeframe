using System.Diagnostics;
using SafeFrame.Core.Changes;
using SafeFrame.Core.GameMode;
using SafeFrame.Core.Games;
using SafeFrame.Core.Recommendations;
using SafeFrame.Core.Safety;
using SafeFrame.Windows.GameMode;
using SafeFrame.Windows.Games;

namespace SafeFrame.Windows.Tests;

/// <summary>
/// Real-OS tests for Phase 2. The only thing modified is the priority of a throwaway child process
/// that the test itself starts (a copy of ping.exe in a temp folder) and then kills.
/// No system setting, registry value or other process is changed.
/// </summary>
public sealed class GameModeIntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sf-it-" + Guid.NewGuid().ToString("N"));
    private Process? _child;

    public GameModeIntegrationTests() => Directory.CreateDirectory(_dir);

    private ProcessInfo StartChild()
    {
        var copy = Path.Combine(_dir, "sfdummy.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), copy);
        _child = Process.Start(new ProcessStartInfo(copy)
        {
            ArgumentList = { "-n", "60", "127.0.0.1" },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        })!;
        for (int i = 0; i < 50; i++)
        {
            var info = WindowsProcessSource.TryDescribe(_child.Id);
            if (info is not null) return info;
            Thread.Sleep(50);
        }
        throw new InvalidOperationException("child process did not start");
    }

    [Fact]
    public void Process_source_sees_current_process_with_identity()
    {
        var src = new WindowsProcessSource();
        var me = src.Snapshot().SingleOrDefault(p => p.Pid == Environment.ProcessId);
        Assert.NotNull(me);
        Assert.True(File.Exists(me!.Path));
        Assert.Equal(src.CurrentSessionId, me.SessionId);
    }

    [Fact]
    public void Priority_change_on_own_child_is_applied_verified_and_reverted_through_engine()
    {
        var child = StartChild();
        var handler = new ProcessPriorityChangeHandler();
        Assert.Equal(PriorityValues.Normal, handler.ReadCurrent(child.Target));

        var journal = new JsonJournalStore(Path.Combine(_dir, "journal.json"));
        var engine = new ChangeEngine(new IChangeHandler[] { handler }, journal);
        var rec = new Recommendation
        {
            Id = "it", Title = "integration", Category = RecommendationCategory.Gaming,
            EstimatedImpact = ImpactLevel.None, Risk = RiskLevel.Low, Explanation = "x", AffectedAreas = "x", ReversalMethod = "x",
            ProposedChanges = new[]
            {
                new ProposedChange
                {
                    Kind = ChangeKinds.ProcessPriority, Target = child.Target, DisplayName = "child",
                    CurrentValue = PriorityValues.Normal, CurrentDisplay = "Normal",
                    NewValue = PriorityValues.BelowNormal, NewDisplay = "Below normal", IsTemporary = true,
                },
            },
        };
        var env = new Core.Analysis.EnvironmentFlags { IsSupportedOs = true };
        var session = engine.Apply(rec, new SafetyContext(env, true));
        Assert.Equal(SessionStatus.Applied, session.Status);
        _child!.Refresh();
        Assert.Equal(ProcessPriorityClass.BelowNormal, _child.PriorityClass); // independent check via .NET

        var undone = engine.Undo(session.Id);
        Assert.Equal(SessionStatus.Undone, undone.Status);
        _child.Refresh();
        Assert.Equal(ProcessPriorityClass.Normal, _child.PriorityClass);
    }

    [Fact]
    public void Exited_process_counts_as_restored()
    {
        var child = StartChild();
        var handler = new ProcessPriorityChangeHandler();
        handler.Apply(child.Target, PriorityValues.BelowNormal);
        _child!.Kill();
        _child.WaitForExit(5000);
        Assert.False(handler.TargetExists(child.Target));
        Assert.Throws<InvalidOperationException>(() => handler.ReadCurrent(child.Target));
    }

    [Fact]
    public void Pid_reuse_is_detected_via_start_time()
    {
        var child = StartChild();
        var forged = ProcessTarget.Format(child.Pid, child.StartTimeUtc.AddSeconds(-30), child.Path);
        var handler = new ProcessPriorityChangeHandler();
        Assert.False(handler.TargetExists(forged));
        Assert.Throws<InvalidOperationException>(() => handler.Apply(forged, PriorityValues.BelowNormal));
        _child!.Refresh();
        Assert.Equal(ProcessPriorityClass.Normal, _child.PriorityClass);
    }

    [Fact]
    public void Windows_protected_and_realtime_targets_refused_without_touching_anything()
    {
        var h = new ProcessPriorityChangeHandler();
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        Assert.False(h.IsAllowed(ProcessTarget.Format(999, DateTime.UtcNow, explorer), PriorityValues.BelowNormal, out _));
        Assert.False(h.IsAllowed(ProcessTarget.Format(999, DateTime.UtcNow, @"D:\x\EasyAntiCheat.exe"), PriorityValues.Normal, out _));
        Assert.False(h.IsAllowed(ProcessTarget.Format(999, DateTime.UtcNow, @"D:\x\game.exe"), "Realtime", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProcessPriorityChangeHandler.ToClass("Realtime"));
    }

    [Fact]
    public void Inspector_hashes_and_verifies_signatures()
    {
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        if (File.Exists(dotnet))
        {
            var signed = new ExecutableInspector().Inspect(dotnet);
            Assert.True(signed.SignatureValid);
            Assert.False(string.IsNullOrWhiteSpace(signed.Signer)); // dotnet.exe's certificate CN is ".NET"
            // Same-publisher checks use the full subject, which includes the CA-validated organization.
            Assert.Contains("O=Microsoft Corporation", signed.SignerSubject);
            Assert.Equal(64, signed.Sha256.Length);
        }
        var fake = Path.Combine(_dir, "unsigned.exe");
        File.WriteAllBytes(fake, new byte[] { 0x4D, 0x5A, 1, 2, 3 });
        var unsigned = new ExecutableInspector().Inspect(fake);
        Assert.False(unsigned.SignatureValid);
        Assert.Null(unsigned.Signer);
    }

    [Fact]
    public void Library_scanner_reads_steam_and_epic_fixtures()
    {
        var steam = Path.Combine(_dir, "Steam");
        var lib2 = Path.Combine(_dir, "Lib2");
        Directory.CreateDirectory(Path.Combine(steam, "steamapps", "common", "Alpha"));
        Directory.CreateDirectory(Path.Combine(lib2, "steamapps", "common", "Beta"));
        File.WriteAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"),
            $"\"libraryfolders\" {{ \"0\" {{ \"path\" \"{steam.Replace("\\", "\\\\")}\" }} \"1\" {{ \"path\" \"{lib2.Replace("\\", "\\\\")}\" }} }}");
        File.WriteAllText(Path.Combine(steam, "steamapps", "appmanifest_10.acf"), "\"AppState\" { \"appid\" \"10\" \"name\" \"Alpha\" \"installdir\" \"Alpha\" }");
        File.WriteAllText(Path.Combine(lib2, "steamapps", "appmanifest_20.acf"), "\"AppState\" { \"appid\" \"20\" \"name\" \"Beta\" \"installdir\" \"Beta\" }");
        File.WriteAllText(Path.Combine(lib2, "steamapps", "appmanifest_30.acf"), "\"AppState\" { \"appid\" \"30\" \"name\" \"NotInstalled\" \"installdir\" \"Gone\" }");

        var epic = Path.Combine(_dir, "Epic");
        var epicGame = Path.Combine(_dir, "EpicGame");
        Directory.CreateDirectory(epic);
        Directory.CreateDirectory(epicGame);
        File.WriteAllText(Path.Combine(epicGame, "run.exe"), "x");
        File.WriteAllText(Path.Combine(epic, "a.item"),
            $"{{\"DisplayName\":\"Gamma\",\"InstallLocation\":\"{epicGame.Replace("\\", "\\\\")}\",\"AppName\":\"Gamma\",\"LaunchExecutable\":\"run.exe\"}}");

        var result = new GameLibraryScanner(() => steam, epic, includeGog: false).Scan();
        Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, result.Games.Select(g => g.Name));
        Assert.Equal(Path.Combine(epicGame, "run.exe"), result.Games.Single(g => g.Name == "Gamma").ExecutablePath);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Real_library_scan_is_read_only_and_does_not_throw()
    {
        var result = new GameLibraryScanner().Scan();
        Assert.All(result.Games, g => Assert.False(string.IsNullOrWhiteSpace(g.Name)));
    }

    [Fact]
    public void Recovery_command_is_fully_quoted()
    {
        var r = new RunKeyRecoveryRegistration(@"C:\Program Files\SafeFrame\safeframe-cli.exe", @"C:\Data Dir\SF\");
        Assert.Equal("\"C:\\Program Files\\SafeFrame\\safeframe-cli.exe\" recover --data-dir \"C:\\Data Dir\\SF\"", r.Command);
        Assert.Throws<ArgumentException>(() => new RunKeyRecoveryRegistration(@"C:\x\evil.bat"));
        Assert.Throws<ArgumentException>(() => new RunKeyRecoveryRegistration(@"C:\x\a.exe", "C:\\a\" & calc"));
    }

    public void Dispose()
    {
        try { if (_child is { HasExited: false }) { _child.Kill(); _child.WaitForExit(5000); } } catch (InvalidOperationException) { }
        _child?.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
