using SafeFrame.Core.Changes;
using SafeFrame.Core.GameMode;
using SafeFrame.Core.Maintenance;
using SafeFrame.Core.Recommendations;
using Xunit;

namespace SafeFrame.Core.Tests;

public class UninstallCleanupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sf-un-" + Guid.NewGuid().ToString("N"));
    public UninstallCleanupTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class FakeRegistration : IRecoveryRegistration
    {
        public bool IsRegistered { get; set; } = true;
        public void Register() => IsRegistered = true;
        public void Unregister() => IsRegistered = false;
    }

    private (ChangeEngine Engine, FakeHandler Handler) Setup()
    {
        var h = new FakeHandler();
        h.State["temp"] = "a"; h.State["persist"] = "orig1";
        var journal = new JsonJournalStore(Path.Combine(_dir, "journal.json"));
        var e = new ChangeEngine(new IChangeHandler[] { h }, journal);
        e.Apply(Build.Rec(RiskLevel.Low, Build.Change("temp", "a", "b", temporary: true)), Build.Allowed);
        e.Apply(Build.Rec(RiskLevel.Low, Build.Change("persist", "orig1", "new1")), Build.Allowed);
        Directory.CreateDirectory(Path.Combine(_dir, "logs"));
        File.WriteAllText(Path.Combine(_dir, "logs", "a.jsonl"), "{}");
        return (e, h);
    }

    [Fact]
    public void Restores_temporary_changes_keeps_persistent_ones_listed_and_archives()
    {
        var (engine, h) = Setup();
        var reg = new FakeRegistration();
        var r = UninstallCleanup.Run(engine, reg, _dir, restoreAll: false, DateTimeOffset.Now);

        Assert.Equal("a", h.State["temp"]);      // temporary restored
        Assert.Equal("new1", h.State["persist"]); // persistent left as the user chose
        Assert.False(reg.IsRegistered);
        Assert.Single(r.StillInEffect);
        Assert.Contains("originally ORIG1, now NEW1", r.Summary);
        Assert.NotNull(r.ArchiveFolder);
        Assert.True(File.Exists(Path.Combine(r.ArchiveFolder!, "journal.json")));
        Assert.True(File.Exists(Path.Combine(r.ArchiveFolder!, "summary.txt")));
        Assert.True(File.Exists(Path.Combine(r.ArchiveFolder!, "logs", "a.jsonl")));
        Assert.True(File.Exists(Path.Combine(_dir, "journal.json"))); // nothing deleted
    }

    [Fact]
    public void Restore_all_runs_emergency_recovery()
    {
        var (engine, h) = Setup();
        var r = UninstallCleanup.Run(engine, null, _dir, restoreAll: true, DateTimeOffset.Now);
        Assert.Equal("orig1", h.State["persist"]);
        Assert.Empty(r.StillInEffect);
        Assert.Contains("Nothing changed by SafeFrame is still in effect.", r.Summary);
    }

    [Fact]
    public void Running_twice_is_harmless()
    {
        var (engine, _) = Setup();
        UninstallCleanup.Run(engine, null, _dir, false, DateTimeOffset.Now);
        var second = UninstallCleanup.Run(engine, null, _dir, false, DateTimeOffset.Now.AddSeconds(1));
        Assert.Empty(second.Recovered);
        Assert.NotNull(second.ArchiveFolder);
    }
}
