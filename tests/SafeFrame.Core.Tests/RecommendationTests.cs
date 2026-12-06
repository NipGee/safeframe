using SafeFrame.Core.Analysis;
using SafeFrame.Core.Changes;
using SafeFrame.Core.Recommendations;

namespace SafeFrame.Core.Tests;

public class PowerPlanRuleTests
{
    private static Recommendation? Run(SystemSnapshot s) => new PowerPlanRule().Evaluate(s).SingleOrDefault();

    [Fact]
    public void Recommends_high_performance_when_plugged_in_and_available()
    {
        var r = Run(Build.Snapshot())!;
        Assert.Equal(PowerPlanRule.Id, r.Id);
        Assert.True(r.IsActionable);
        Assert.Equal(RiskLevel.Low, r.Risk);
        var c = Assert.Single(r.ProposedChanges);
        Assert.Equal(ChangeKinds.PowerScheme, c.Kind);
        Assert.Equal(KnownPowerSchemes.Balanced.ToString(), c.CurrentValue);
        Assert.Equal(KnownPowerSchemes.HighPerformance.ToString(), c.NewValue);
        Assert.False(string.IsNullOrWhiteSpace(r.ReversalMethod));
        Assert.Contains("Balanced", r.ReversalMethod);
    }

    [Fact]
    public void Explanation_does_not_promise_fps()
    {
        var r = Run(Build.Snapshot())!;
        Assert.Contains("little or no FPS change", r.Explanation);
    }

    [Theory]
    [InlineData(true, false, false, "battery")]
    [InlineData(false, true, false, "virtual machine")]
    [InlineData(false, false, true, "Group Policy")]
    public void Blocked_in_unsafe_environments(bool onBattery, bool vm, bool policy, string expected)
    {
        var env = Build.GoodEnv with { HasBattery = onBattery, OnBattery = onBattery, IsVirtualMachine = vm, PowerSchemePolicyControlled = policy };
        var r = Run(Build.Snapshot(env: env))!;
        Assert.False(r.IsActionable);
        Assert.Contains(expected, r.BlockedReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void No_recommendation_when_already_high_performance()
    {
        Assert.Null(Run(Build.Snapshot(active: Build.High)));
    }

    [Fact]
    public void Advice_only_when_high_performance_plan_missing()
    {
        var r = Run(Build.Snapshot(available: new[] { Build.Balanced }))!;
        Assert.False(r.IsActionable);
        Assert.Empty(r.ProposedChanges);
        Assert.Equal("ms-settings:powersleep", r.SettingsUri);
    }

    [Fact]
    public void Unknown_active_plan_yields_informational_only()
    {
        var s = Build.Snapshot() with { Power = new PowerInfo() };
        var r = Run(s)!;
        Assert.False(r.IsActionable);
    }
}

public class OtherRuleTests
{
    [Fact]
    public void Low_memory_flagged_as_high_impact_advice()
    {
        var s = Build.Snapshot() with { Memory = new MemoryInfo { TotalBytes = 4UL << 30, LoadPercent = 70 } };
        var r = new MemoryRule().Evaluate(s).Single();
        Assert.Equal(ImpactLevel.High, r.EstimatedImpact);
        Assert.False(r.IsActionable);
    }

    [Fact]
    public void Low_disk_space_and_hdd_flagged()
    {
        var s = Build.Snapshot() with
        {
            Drives = new[] { new DriveInfoModel { Name = "C:\\", TotalBytes = 100, FreeBytes = 5, IsSystemDrive = true, Media = MediaKind.Hdd } },
        };
        var ids = new StorageRule().Evaluate(s).Select(r => r.Id).ToList();
        Assert.Contains("storage.low-space", ids);
        Assert.Contains("storage.hdd", ids);
    }

    [Fact]
    public void Startup_rule_threshold()
    {
        var few = Build.Snapshot() with { StartupItems = Enumerable.Range(0, 3).Select(i => new StartupItem($"a{i}", "x", StartupScope.CurrentUser)).ToList() };
        var many = Build.Snapshot() with { StartupItems = Enumerable.Range(0, StartupRule.Threshold).Select(i => new StartupItem($"a{i}", "x", StartupScope.CurrentUser)).ToList() };
        Assert.Empty(new StartupRule().Evaluate(few));
        Assert.Single(new StartupRule().Evaluate(many));
    }

    [Fact]
    public void Old_gpu_driver_flagged_with_stable_id()
    {
        var s = Build.Snapshot() with { Gpus = new[] { new GpuInfo { Name = "Test GPU 9000", DriverDate = new DateTime(2020, 1, 1), DriverVersion = "1" } } };
        var rule = new GpuDriverAgeRule(() => new DateTime(2026, 1, 1));
        var r = rule.Evaluate(s).Single();
        Assert.Equal("gpu.old-driver.testgpu9000", r.Id);
    }

    [Fact]
    public void Environment_rule_explains_restrictions()
    {
        var env = new EnvironmentFlags { IsSupportedOs = false, IsManagedDevice = true, IsVirtualMachine = true, OnBattery = true, HasBattery = true };
        var ids = new EnvironmentRule().Evaluate(Build.Snapshot(env: env)).Select(r => r.Id).ToList();
        Assert.Equal(new[] { "env.unsupported-os", "env.managed", "env.vm", "env.battery" }, ids);
    }

    private sealed class ThrowingRule : IRecommendationRule
    {
        public IEnumerable<Recommendation> Evaluate(SystemSnapshot snapshot) => throw new InvalidOperationException("boom");
    }

    [Fact]
    public void Failing_rule_is_reported_not_fatal()
    {
        var engine = new RecommendationEngine(new IRecommendationRule[] { new ThrowingRule(), new PowerPlanRule() });
        var recs = engine.Evaluate(Build.Snapshot());
        Assert.Contains(recs, r => r.Id == PowerPlanRule.Id);
        Assert.Contains(recs, r => r.Id.StartsWith("rule-error."));
        Assert.Equal(PowerPlanRule.Id, recs[0].Id); // actionable sorted first
    }

    [Fact]
    public void Restore_defaults_targets_balanced()
    {
        var r = DefaultsProvider.RestorePowerDefault(Build.Snapshot(active: Build.High))!;
        Assert.Equal(KnownPowerSchemes.Balanced.ToString(), r.ProposedChanges.Single().NewValue);
        Assert.Null(DefaultsProvider.RestorePowerDefault(Build.Snapshot(active: Build.Balanced)));
    }
}
