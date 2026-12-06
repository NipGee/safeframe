using SafeFrame.Core.Analysis;
using SafeFrame.Windows.Analysis;
using SafeFrame.Windows.Benchmarking;
using SafeFrame.Windows.Power;

namespace SafeFrame.Windows.Tests;

/// <summary>
/// Integration tests against the real OS. They are strictly read-only: the power API is wrapped
/// so any attempt to change the active plan fails the test instead of touching the machine.
/// Destructive apply/revert tests belong in disposable VMs (see docs/DESIGN.md §10).
/// </summary>
public class ReadOnlyIntegrationTests
{
    private sealed class ReadOnlyPowerApi : IPowerSchemeApi
    {
        private readonly PowerSchemeApi _real = new();
        public Guid GetActive() => _real.GetActive();
        public IReadOnlyList<PowerScheme> Enumerate() => _real.Enumerate();
        public void SetActive(Guid scheme) => throw new InvalidOperationException("Integration tests must not change the power plan.");
    }

    [Fact]
    public async Task Probe_returns_plausible_snapshot()
    {
        var snap = await new WindowsSystemProbe(new ReadOnlyPowerApi()).CaptureAsync();
        Assert.True(snap.Os.Build >= 10240, $"build {snap.Os.Build}");
        Assert.True(snap.Cpu.LogicalProcessors > 0);
        Assert.True(snap.Memory.TotalBytes > 1UL << 30);
        Assert.Contains(snap.Drives, d => d.IsSystemDrive);
        Assert.NotNull(snap.Power.ActiveScheme);
        Assert.NotEmpty(snap.Power.AvailableSchemes);
        Assert.True(snap.Services.Total > 0);
        Assert.True(snap.ProcessCount > 0);
    }

    [Fact]
    public async Task Scan_does_not_change_active_power_plan()
    {
        var api = new ReadOnlyPowerApi();
        var before = api.GetActive();
        await new WindowsSystemProbe(api).CaptureAsync();
        Assert.Equal(before, api.GetActive());
    }

    [Fact]
    public void Power_handler_reads_live_value_and_validates()
    {
        var api = new ReadOnlyPowerApi();
        var h = new PowerSchemeChangeHandler(api);
        Assert.Equal(api.GetActive().ToString(), h.ReadCurrent("active"));
        Assert.True(h.IsAllowed("active", api.GetActive().ToString(), out _));
        Assert.False(h.IsAllowed("active", "not-a-guid", out _));
        Assert.False(h.IsAllowed("active", Guid.NewGuid().ToString(), out var why));
        Assert.Contains("not installed", why);
        Assert.False(h.IsAllowed("other", api.GetActive().ToString(), out _));
        Assert.Throws<ArgumentException>(() => h.ReadCurrent("../../x"));
    }

    [Fact]
    public void Power_handler_refuses_to_apply_uninstalled_plan_without_calling_os()
    {
        var h = new PowerSchemeChangeHandler(new ReadOnlyPowerApi());
        // Would throw "must not change" if it reached SetActive; validation must stop it first.
        var ex = Assert.Throws<InvalidOperationException>(() => h.Apply("active", Guid.NewGuid().ToString()));
        Assert.Contains("not installed", ex.Message);
    }

    [Fact]
    public async Task Sampler_measures_in_range()
    {
        var s = await new WindowsPerformanceSampler().SampleAsync(TimeSpan.FromMilliseconds(500), "test");
        Assert.InRange(s.CpuPercent, 0, 100);
        Assert.InRange(s.MemoryLoadPercent, 1u, 100u);
        Assert.True(s.DurationMs >= 450);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new WindowsPerformanceSampler().SampleAsync(TimeSpan.FromHours(1), "x"));
    }

    [Theory]
    [InlineData("Microsoft Corporation Virtual Machine", true)]
    [InlineData("VMware, Inc. VMware7,1", true)]
    [InlineData("innotek GmbH VirtualBox", true)]
    [InlineData("ASUSTeK COMPUTER INC. ROG Strix", false)]
    [InlineData("Dell Inc. XPS 15 9530", false)]
    public void Vm_detection_markers(string text, bool expected) =>
        Assert.Equal(expected, WindowsSystemProbe.LooksVirtual(text));
}
