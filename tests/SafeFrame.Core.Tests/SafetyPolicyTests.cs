using SafeFrame.Core.Recommendations;
using SafeFrame.Core.Safety;

namespace SafeFrame.Core.Tests;

public class SafetyPolicyTests
{
    private static readonly Recommendation Low = Build.Rec(RiskLevel.Low, Build.Change("x", "a", "b"));

    [Fact]
    public void Analysis_only_is_the_default_and_blocks()
    {
        var d = SafetyPolicy.Evaluate(Low, new SafetyContext(Build.GoodEnv, ChangesAllowed: false));
        Assert.Equal(SafetyVerdict.Blocked, d.Verdict);
        Assert.Contains("Analysis-only", d.Reason);
    }

    [Fact]
    public void Low_risk_allowed_when_changes_enabled() =>
        Assert.Equal(SafetyVerdict.Allowed, SafetyPolicy.Evaluate(Low, Build.Allowed).Verdict);

    [Fact]
    public void Medium_risk_requires_extra_confirmation() =>
        Assert.Equal(SafetyVerdict.RequiresExtraConfirmation,
            SafetyPolicy.Evaluate(Build.Rec(RiskLevel.Medium, Build.Change("x", "a", "b")), Build.Allowed).Verdict);

    [Fact]
    public void High_risk_always_blocked() =>
        Assert.Equal(SafetyVerdict.Blocked,
            SafetyPolicy.Evaluate(Build.Rec(RiskLevel.High, Build.Change("x", "a", "b")), Build.Allowed).Verdict);

    [Fact]
    public void Managed_unsupported_and_s_mode_block()
    {
        Assert.False(SafetyPolicy.Evaluate(Low, new(Build.GoodEnv with { IsManagedDevice = true }, true)).CanProceed);
        Assert.False(SafetyPolicy.Evaluate(Low, new(Build.GoodEnv with { IsSupportedOs = false }, true)).CanProceed);
        Assert.False(SafetyPolicy.Evaluate(Low, new(Build.GoodEnv with { IsSMode = true }, true)).CanProceed);
    }

    [Fact]
    public void Advice_and_rule_blocked_recommendations_cannot_apply()
    {
        Assert.False(SafetyPolicy.Evaluate(Build.Rec(RiskLevel.Low), Build.Allowed).CanProceed);
        var blocked = Low with { BlockedReason = "on battery" };
        var d = SafetyPolicy.Evaluate(blocked, Build.Allowed);
        Assert.Equal("on battery", d.Reason);
    }

    [Theory]
    [InlineData(19044, false)]
    [InlineData(19045, true)]
    [InlineData(22000, false)]
    [InlineData(22621, true)]
    [InlineData(26100, true)]
    [InlineData(9600, false)]
    public void Supported_builds(int build, bool expected) =>
        Assert.Equal(expected, SafetyPolicy.IsSupportedBuild(build));
}
