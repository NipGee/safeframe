using SafeFrame.Core.Changes;

namespace SafeFrame.Core.Recommendations;

public enum ImpactLevel { None, Low, Medium, High }
public enum RiskLevel { Low, Medium, High }
public enum RecommendationCategory { Power, Memory, Storage, Startup, Gaming, Drivers, Environment }

public sealed record Recommendation
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required RecommendationCategory Category { get; init; }
    /// <summary>Estimated, not measured. The UI labels it as an estimate.</summary>
    public required ImpactLevel EstimatedImpact { get; init; }
    public required RiskLevel Risk { get; init; }
    /// <summary>Plain-language reason this applies to this PC.</summary>
    public required string Explanation { get; init; }
    /// <summary>What could be affected / side effects.</summary>
    public required string AffectedAreas { get; init; }
    /// <summary>How the change is undone.</summary>
    public required string ReversalMethod { get; init; }
    /// <summary>Technical detail shown only in Advanced view.</summary>
    public string? TechnicalDetail { get; init; }
    /// <summary>Changes SafeFrame can make for the user. Empty = advice only.</summary>
    public IReadOnlyList<ProposedChange> ProposedChanges { get; init; } = Array.Empty<ProposedChange>();
    /// <summary>Why SafeFrame will not apply this automatically on this PC (battery, VM, policy…).</summary>
    public string? BlockedReason { get; init; }
    /// <summary>Optional ms-settings: link so the user can make the change themselves.</summary>
    public string? SettingsUri { get; init; }

    public bool IsActionable => ProposedChanges.Count > 0 && BlockedReason is null;
}
