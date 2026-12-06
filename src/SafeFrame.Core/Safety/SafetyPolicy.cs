using SafeFrame.Core.Analysis;
using SafeFrame.Core.Recommendations;

namespace SafeFrame.Core.Safety;

public enum SafetyVerdict { Allowed, RequiresExtraConfirmation, Blocked }

public sealed record SafetyDecision(SafetyVerdict Verdict, string Reason)
{
    public bool CanProceed => Verdict != SafetyVerdict.Blocked;
}

/// <summary>Session-level user settings that affect what SafeFrame may do.</summary>
public sealed record SafetyContext(EnvironmentFlags Environment, bool ChangesAllowed);

/// <summary>
/// Single place where "may we apply this?" is decided. The UI only renders the decision.
/// </summary>
public static class SafetyPolicy
{
    public static SafetyDecision Evaluate(Recommendation recommendation, SafetyContext context)
    {
        ArgumentNullException.ThrowIfNull(recommendation);
        ArgumentNullException.ThrowIfNull(context);

        if (recommendation.ProposedChanges.Count == 0)
            return new(SafetyVerdict.Blocked, "This is advice only; SafeFrame has nothing to change automatically.");
        if (recommendation.BlockedReason is { } blocked)
            return new(SafetyVerdict.Blocked, blocked);

        var env = context.Environment;
        if (!env.IsSupportedOs)
            return new(SafetyVerdict.Blocked, "This version or edition of Windows is not supported for changes. SafeFrame is running in analysis-only mode.");
        if (env.IsSMode)
            return new(SafetyVerdict.Blocked, "Windows in S mode is not supported for changes.");
        if (env.IsManagedDevice)
            return new(SafetyVerdict.Blocked, "This PC appears to be managed by an organization. Ask your IT administrator before changing system settings.");
        if (recommendation.Risk == RiskLevel.High)
            return new(SafetyVerdict.Blocked, "High-risk changes are never applied by SafeFrame.");
        if (!context.ChangesAllowed)
            return new(SafetyVerdict.Blocked, "Analysis-only mode is on. Turn on \"Allow changes\" to apply this after reviewing the preview.");

        return recommendation.Risk == RiskLevel.Medium
            ? new(SafetyVerdict.RequiresExtraConfirmation, "Medium risk: please read what could be affected before confirming.")
            : new(SafetyVerdict.Allowed, "Low risk and fully reversible.");
    }

    /// <summary>Minimum supported builds: Windows 10 22H2 (19045) and Windows 11 22H2 (22621)+.</summary>
    public static bool IsSupportedBuild(int build) =>
        build == 19045 || build >= 22621;
}
