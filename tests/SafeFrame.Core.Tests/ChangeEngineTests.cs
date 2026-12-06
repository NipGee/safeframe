using SafeFrame.Core.Changes;
using SafeFrame.Core.Recommendations;
using SafeFrame.Core.Safety;

namespace SafeFrame.Core.Tests;

public class ChangeEngineTests
{
    private readonly FakeHandler _h = new();
    private readonly MemoryJournal _j = new();
    private ChangeEngine Engine() => new(new IChangeHandler[] { _h }, _j);

    public ChangeEngineTests()
    {
        _h.State["t1"] = "orig1";
        _h.State["t2"] = "orig2";
    }

    private static Recommendation TwoStep() =>
        Build.Rec(RiskLevel.Low, Build.Change("t1", "orig1", "new1"), Build.Change("t2", "orig2", "new2"));

    [Fact]
    public void Apply_records_before_and_after_and_changes_state()
    {
        var s = Engine().Apply(TwoStep(), Build.Allowed);
        Assert.Equal(SessionStatus.Applied, s.Status);
        Assert.Equal("new1", _h.State["t1"]);
        Assert.Equal("new2", _h.State["t2"]);
        Assert.All(s.Entries, e => Assert.Equal(EntryState.Applied, e.State));
        Assert.Equal("orig1", s.Entries[0].Before);
        Assert.Equal("ORIG1", s.Entries[0].BeforeDisplay);
        var stored = _j.LoadAll().Single();
        Assert.Equal(SessionStatus.Applied, stored.Status);
        Assert.True(stored.CanUndo);
    }

    [Fact]
    public void Analysis_only_mode_rejects_without_touching_system()
    {
        var ctx = new SafetyContext(Build.GoodEnv, ChangesAllowed: false);
        Assert.Throws<ChangeRejectedException>(() => Engine().Apply(TwoStep(), ctx));
        Assert.Empty(_h.Applied);
        Assert.Empty(_j.LoadAll());
    }

    [Fact]
    public void Medium_risk_needs_explicit_confirmation()
    {
        var rec = TwoStep() with { Risk = RiskLevel.Medium };
        Assert.Throws<ChangeRejectedException>(() => Engine().Apply(rec, Build.Allowed));
        Assert.Empty(_h.Applied);
        var s = Engine().Apply(rec, Build.Allowed, userConfirmedExtraRisk: true);
        Assert.Equal(SessionStatus.Applied, s.Status);
    }

    [Fact]
    public void Disallowed_value_rejected_before_session_starts()
    {
        var rec = Build.Rec(RiskLevel.Low, Build.Change("t1", "orig1", "evil"));
        Assert.Throws<ChangeRejectedException>(() => Engine().Apply(rec, Build.Allowed));
        Assert.Empty(_j.LoadAll());
        Assert.Empty(_h.Applied);
    }

    [Fact]
    public void Unknown_change_kind_rejected()
    {
        var rec = Build.Rec(RiskLevel.Low, Build.Change("t1", "orig1", "new1") with { Kind = "Registry" });
        Assert.Throws<ChangeRejectedException>(() => Engine().Apply(rec, Build.Allowed));
    }

    [Fact]
    public void Failure_in_second_step_rolls_back_first_step()
    {
        _h.FailApplyOnTarget = "t2";
        var s = Engine().Apply(TwoStep(), Build.Allowed);
        Assert.Equal(SessionStatus.RolledBack, s.Status);
        Assert.Equal("orig1", _h.State["t1"]);
        Assert.Equal("orig2", _h.State["t2"]);
        Assert.Equal(EntryState.Reverted, s.Entries[0].State);
        Assert.Equal(EntryState.Failed, s.Entries[1].State);
        Assert.Contains("injected", s.Notes.Single());
        Assert.False(_j.LoadAll().Single().CanUndo);
    }

    [Fact]
    public void Verification_failure_triggers_rollback()
    {
        _h.IgnoreApplyOnTarget = "t2"; // Apply "succeeds" but value never changes
        var s = Engine().Apply(TwoStep(), Build.Allowed);
        Assert.Equal(SessionStatus.RolledBack, s.Status);
        Assert.Equal("orig1", _h.State["t1"]);
        Assert.Contains("did not take effect", s.Notes.Single());
    }

    [Fact]
    public void Failed_rollback_is_reported_as_RollbackFailed()
    {
        _h.FailApplyOnTarget = "t2";
        _h.FailRevertOnTarget = "t1";
        var s = Engine().Apply(TwoStep(), Build.Allowed);
        Assert.Equal(SessionStatus.RollbackFailed, s.Status);
        Assert.Equal(EntryState.RevertFailed, s.Entries[0].State);
        Assert.True(_j.LoadAll().Single().CanUndo); // still offered for retry / emergency recovery
    }

    [Fact]
    public void Drift_since_preview_aborts()
    {
        _h.State["t1"] = "a"; // something else changed the setting after the scan
        var s = Engine().Apply(TwoStep(), Build.Allowed);
        Assert.Equal(SessionStatus.RolledBack, s.Status);
        Assert.Empty(_h.Applied);
        Assert.Contains("changed since the scan", s.Notes.Single());
    }

    [Fact]
    public void Already_in_desired_state_is_not_reapplied()
    {
        var rec = Build.Rec(RiskLevel.Low, Build.Change("t1", "orig1", "orig1"));
        var s = Engine().Apply(rec, Build.Allowed);
        Assert.Equal(EntryState.AlreadyInDesiredState, s.Entries.Single().State);
        Assert.Empty(_h.Applied);
        Assert.Contains("nothing was changed", s.Notes.Single());
        Assert.False(_j.LoadAll().Single().CanUndo);
    }

    [Fact]
    public void Write_ahead_journal_holds_before_value_before_apply()
    {
        string? journaledBefore = null;
        var probe = new ProbeHandler(_h, onApply: () =>
            journaledBefore = _j.LoadAll().Single().Entries.LastOrDefault()?.Before);
        var engine = new ChangeEngine(new IChangeHandler[] { probe }, _j);
        engine.Apply(Build.Rec(RiskLevel.Low, Build.Change("t1", "orig1", "new1")), Build.Allowed);
        Assert.Equal("orig1", journaledBefore);
    }

    [Fact]
    public void Undo_restores_original_values_in_reverse_order()
    {
        var engine = Engine();
        var s = engine.Apply(TwoStep(), Build.Allowed);
        _h.Applied.Clear();
        var u = engine.Undo(s.Id);
        Assert.Equal(SessionStatus.Undone, u.Status);
        Assert.Equal("orig1", _h.State["t1"]);
        Assert.Equal("orig2", _h.State["t2"]);
        Assert.Equal(new[] { "t2", "t1" }, _h.Applied.Select(a => a.Target));
        Assert.Throws<ChangeRejectedException>(() => engine.Undo(s.Id));
    }

    [Fact]
    public void Undo_skips_settings_changed_by_something_else()
    {
        var engine = Engine();
        var s = engine.Apply(TwoStep(), Build.Allowed);
        _h.State["t1"] = "c"; // user changed it in Windows later
        var u = engine.Undo(s.Id);
        Assert.Equal(SessionStatus.PartiallyUndone, u.Status);
        Assert.Equal("c", _h.State["t1"]);          // respected
        Assert.Equal("orig2", _h.State["t2"]);      // restored
        Assert.Equal(EntryState.RevertSkipped, u.Entries[0].State);
    }

    [Fact]
    public void Emergency_recovery_forces_original_values()
    {
        var engine = Engine();
        engine.Apply(TwoStep(), Build.Allowed);
        _h.State["t1"] = "c";
        var r = engine.EmergencyRecovery();
        Assert.Equal(SessionStatus.Undone, r.Single().Status);
        Assert.Equal("orig1", _h.State["t1"]);
        Assert.Equal("orig2", _h.State["t2"]);
    }

    [Fact]
    public void Emergency_recovery_across_sessions_restores_earliest_original()
    {
        var engine = Engine();
        engine.Apply(Build.Rec(RiskLevel.Low, Build.Change("t1", "orig1", "a")), Build.Allowed);
        engine.Apply(Build.Rec(RiskLevel.Low, Build.Change("t1", "a", "b")), Build.Allowed);
        engine.EmergencyRecovery();
        Assert.Equal("orig1", _h.State["t1"]);
    }

    [Fact]
    public void Crash_mid_apply_is_rolled_back_on_next_start()
    {
        // Simulate: process died after the OS change but before the journal said "Applied".
        var crashed = new ChangeSession { Title = "crashed", Status = SessionStatus.InProgress };
        crashed.Entries.Add(new ChangeEntry { Kind = FakeHandler.FakeKind, Target = "t1", Before = "orig1", After = "new1", State = EntryState.Pending });
        _j.Save(crashed);
        _h.State["t1"] = "new1";

        var r = Engine().RecoverOnStartup();
        Assert.Equal(SessionStatus.RolledBack, r.Single().Status);
        Assert.Equal("orig1", _h.State["t1"]);
        Assert.Empty(Engine().RecoverOnStartup()); // idempotent
    }

    [Fact]
    public void Crash_before_os_change_recovers_without_reapplying()
    {
        var crashed = new ChangeSession { Title = "crashed", Status = SessionStatus.InProgress };
        crashed.Entries.Add(new ChangeEntry { Kind = FakeHandler.FakeKind, Target = "t1", Before = "orig1", After = "new1", State = EntryState.Pending });
        _j.Save(crashed);
        var r = Engine().RecoverOnStartup();
        Assert.Equal(SessionStatus.RolledBack, r.Single().Status);
        Assert.Empty(_h.Applied);
    }

    [Fact]
    public void Temporary_sessions_are_restored_on_startup_but_permanent_ones_are_kept()
    {
        var engine = Engine();
        engine.Apply(Build.Rec(RiskLevel.Low, Build.Change("t1", "orig1", "new1", temporary: true)), Build.Allowed);
        engine.Apply(Build.Rec(RiskLevel.Low, Build.Change("t2", "orig2", "new2")), Build.Allowed);
        var r = Engine().RecoverOnStartup();
        Assert.Single(r);
        Assert.Equal("orig1", _h.State["t1"]);
        Assert.Equal("new2", _h.State["t2"]);
    }

    [Fact]
    public void Tampered_journal_value_is_not_restored()
    {
        var engine = Engine();
        var s = engine.Apply(Build.Rec(RiskLevel.Low, Build.Change("t1", "orig1", "new1")), Build.Allowed);
        var tampered = _j.LoadAll().Single();
        tampered.Entries[0].Before = "evil";
        _j.Save(tampered);
        var u = engine.Undo(s.Id);
        Assert.Equal(SessionStatus.PartiallyUndone, u.Status);
        Assert.Equal(EntryState.RevertFailed, u.Entries[0].State);
        Assert.Equal("new1", _h.State["t1"]);
    }

    private sealed class ProbeHandler(FakeHandler inner, Action onApply) : IChangeHandler
    {
        public string Kind => inner.Kind;
        public string ReadCurrent(string target) => inner.ReadCurrent(target);
        public string Describe(string target, string value) => inner.Describe(target, value);
        public bool IsAllowed(string target, string value, out string reason) => inner.IsAllowed(target, value, out reason);
        public void Apply(string target, string value) { onApply(); inner.Apply(target, value); }
    }
}
