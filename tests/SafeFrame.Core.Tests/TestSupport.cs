using SafeFrame.Core.Analysis;
using SafeFrame.Core.Changes;
using SafeFrame.Core.Recommendations;
using SafeFrame.Core.Safety;

namespace SafeFrame.Core.Tests;

/// <summary>In-memory settings store with fault injection. Never touches the OS.</summary>
internal sealed class FakeHandler : IChangeHandler
{
    public const string FakeKind = "Fake";
    public Dictionary<string, string> State { get; } = new();
    public HashSet<string> AllowedValues { get; } = new() { "a", "b", "c", "orig1", "orig2", "new1", "new2" };
    public string? FailApplyOnTarget { get; set; }
    public string? IgnoreApplyOnTarget { get; set; } // simulates "Windows silently refused"
    public string? FailRevertOnTarget { get; set; }
    public List<(string Target, string Value)> Applied { get; } = new();

    public string Kind => FakeKind;
    public string ReadCurrent(string target) => State.TryGetValue(target, out var v) ? v : "";
    public string Describe(string target, string value) => value.ToUpperInvariant();

    public bool IsAllowed(string target, string value, out string reason)
    {
        var ok = AllowedValues.Contains(value);
        reason = ok ? "ok" : "not in allowlist";
        return ok;
    }

    public void Apply(string target, string value)
    {
        if (FailApplyOnTarget == target && Applied.All(a => a.Target != target))
            throw new InvalidOperationException("injected apply failure");
        if (FailRevertOnTarget == target && Applied.Any(a => a.Target == target))
            throw new InvalidOperationException("injected revert failure");
        Applied.Add((target, value));
        if (IgnoreApplyOnTarget == target) return;
        State[target] = value;
    }
}

internal sealed class MemoryJournal : IJournalStore
{
    private readonly List<ChangeSession> _sessions = new();
    public int SaveCount { get; private set; }

    // Deep copy via JSON so tests observe exactly what would be on disk.
    public IReadOnlyList<ChangeSession> LoadAll() =>
        _sessions.Select(Clone).ToList();

    public void Save(ChangeSession session)
    {
        SaveCount++;
        var i = _sessions.FindIndex(s => s.Id == session.Id);
        if (i >= 0) _sessions[i] = Clone(session); else _sessions.Add(Clone(session));
    }

    private static ChangeSession Clone(ChangeSession s) =>
        System.Text.Json.JsonSerializer.Deserialize<ChangeSession>(System.Text.Json.JsonSerializer.Serialize(s))!;
}

internal static class Build
{
    public static readonly PowerScheme Balanced = new(KnownPowerSchemes.Balanced, "Balanced");
    public static readonly PowerScheme High = new(KnownPowerSchemes.HighPerformance, "High performance");
    public static readonly PowerScheme Saver = new(KnownPowerSchemes.PowerSaver, "Power saver");

    public static EnvironmentFlags GoodEnv => new() { IsSupportedOs = true };

    public static SystemSnapshot Snapshot(
        PowerScheme? active = null,
        IEnumerable<PowerScheme>? available = null,
        EnvironmentFlags? env = null) => new()
    {
        Os = new OsInfo { ProductName = "Windows 11 Pro", Build = 22631, Is64Bit = true },
        Memory = new MemoryInfo { TotalBytes = 16UL << 30, AvailableBytes = 8UL << 30, LoadPercent = 50 },
        Power = new PowerInfo
        {
            ActiveScheme = active ?? Balanced,
            AvailableSchemes = (available ?? new[] { Balanced, High, Saver }).ToList(),
        },
        Environment = env ?? GoodEnv,
    };

    public static SafetyContext Allowed => new(GoodEnv, ChangesAllowed: true);

    public static ProposedChange Change(string target, string current, string next, bool temporary = false) => new()
    {
        Kind = FakeHandler.FakeKind, Target = target, DisplayName = target,
        CurrentValue = current, CurrentDisplay = current, NewValue = next, NewDisplay = next, IsTemporary = temporary,
    };

    public static Recommendation Rec(RiskLevel risk = RiskLevel.Low, params ProposedChange[] changes) => new()
    {
        Id = "test", Title = "Test recommendation", Category = RecommendationCategory.Power,
        EstimatedImpact = ImpactLevel.Low, Risk = risk, Explanation = "x", AffectedAreas = "x", ReversalMethod = "x",
        ProposedChanges = changes,
    };
}
