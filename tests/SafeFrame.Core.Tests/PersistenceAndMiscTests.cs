using SafeFrame.Core.Benchmarking;
using SafeFrame.Core.Changes;
using SafeFrame.Core.Logging;
using SafeFrame.Core.Recommendations;

namespace SafeFrame.Core.Tests;

public sealed class JsonJournalStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "safeframe-tests-" + Guid.NewGuid().ToString("N"));
    private string JournalPath => Path.Combine(_dir, "journal.json");

    [Fact]
    public void Round_trips_sessions_and_updates_in_place()
    {
        var store = new JsonJournalStore(JournalPath);
        var s = new ChangeSession { Title = "one" };
        s.Entries.Add(new ChangeEntry { Kind = "Fake", Target = "t", Before = "a", After = "b", State = EntryState.Applied });
        store.Save(s);
        s.Status = SessionStatus.Applied;
        store.Save(s);

        var loaded = new JsonJournalStore(JournalPath).LoadAll().Single();
        Assert.Equal(s.Id, loaded.Id);
        Assert.Equal(SessionStatus.Applied, loaded.Status);
        Assert.Equal("a", loaded.Entries.Single().Before);
        Assert.Contains("\"Applied\"", File.ReadAllText(JournalPath)); // enums stored as readable text
    }

    [Fact]
    public void Corrupt_journal_falls_back_to_backup_and_is_quarantined()
    {
        var store = new JsonJournalStore(JournalPath);
        store.Save(new ChangeSession { Title = "first" });
        store.Save(new ChangeSession { Title = "second" }); // creates .bak containing "first"
        File.WriteAllText(JournalPath, "{ not json");

        var loaded = store.LoadAll();
        Assert.Contains(loaded, s => s.Title == "first");
        Assert.NotEmpty(Directory.GetFiles(_dir, "journal.json.corrupt-*"));
    }

    [Fact]
    public void Missing_journal_is_empty_and_no_temp_file_left_behind()
    {
        var store = new JsonJournalStore(JournalPath);
        Assert.Empty(store.LoadAll());
        store.Save(new ChangeSession());
        Assert.False(File.Exists(JournalPath + ".tmp"));
    }

    [Fact]
    public void Engine_with_file_journal_survives_restart()
    {
        var h = new FakeHandler(); h.State["t1"] = "orig1";
        var e1 = new ChangeEngine(new IChangeHandler[] { h }, new JsonJournalStore(JournalPath));
        var s = e1.Apply(Build.Rec(RiskLevel.Low, Build.Change("t1", "orig1", "new1")), Build.Allowed);

        var e2 = new ChangeEngine(new IChangeHandler[] { h }, new JsonJournalStore(JournalPath)); // "restart"
        Assert.Equal(SessionStatus.Undone, e2.Undo(s.Id).Status);
        Assert.Equal("orig1", h.State["t1"]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}

public class PerformanceComparerTests
{
    private static PerformanceSample S(double cpu, uint mem, int procs) => new() { CpuPercent = cpu, MemoryLoadPercent = mem, ProcessCount = procs };

    [Fact]
    public void Small_differences_reported_as_no_measurable_change()
    {
        var r = PerformanceComparer.Compare(S(10, 50, 200), S(11, 51, 201));
        Assert.All(r, m => Assert.Equal(ComparisonVerdict.NoMeasurableChange, m.Verdict));
    }

    [Fact]
    public void Large_differences_classified()
    {
        var r = PerformanceComparer.Compare(S(20, 50, 200), S(10, 60, 200));
        Assert.Equal(ComparisonVerdict.Improved, r[0].Verdict);
        Assert.Equal(ComparisonVerdict.Worse, r[1].Verdict);
        Assert.Equal(-10, r[0].Delta);
    }
}

public class RedactorTests
{
    [Fact]
    public void Removes_profile_path()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var redacted = Redactor.Redact(Path.Combine(profile, "Games", "x.exe"));
        Assert.StartsWith("%USERPROFILE%", redacted);
        Assert.DoesNotContain(profile, redacted, StringComparison.OrdinalIgnoreCase);
    }
}
