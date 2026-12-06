using SafeFrame.Core.Analysis;
using SafeFrame.Core.Changes;

namespace SafeFrame.Windows.Power;

/// <summary>
/// Reversible change: active power plan. Only the documented built-in plans that actually exist
/// on this PC (plus any plan that was active before SafeFrame touched it, for reverts) are allowed.
/// </summary>
public sealed class PowerSchemeChangeHandler : IChangeHandler
{
    private static readonly HashSet<Guid> BuiltIn = new()
    {
        KnownPowerSchemes.Balanced, KnownPowerSchemes.HighPerformance,
        KnownPowerSchemes.PowerSaver, KnownPowerSchemes.UltimatePerformance,
    };

    private readonly IPowerSchemeApi _api;

    public PowerSchemeChangeHandler(IPowerSchemeApi api) => _api = api;

    public string Kind => ChangeKinds.PowerScheme;

    public string ReadCurrent(string target)
    {
        EnsureTarget(target);
        return _api.GetActive().ToString();
    }

    public string Describe(string target, string value)
    {
        if (!Guid.TryParse(value, out var g)) return value;
        return _api.Enumerate().FirstOrDefault(s => s.Id == g)?.Name ?? value;
    }

    public bool IsAllowed(string target, string value, out string reason)
    {
        if (target != "active") { reason = "Unknown power target."; return false; }
        if (!Guid.TryParse(value, out var g)) { reason = "Not a valid power plan identifier."; return false; }
        var installed = _api.Enumerate();
        if (installed.All(s => s.Id != g)) { reason = "That power plan is not installed on this PC."; return false; }
        // Custom (OEM/user) plans are allowed only as restore targets: they already existed on the PC.
        // Applying a *new* plan is limited to built-in plans by the recommendation rules.
        reason = BuiltIn.Contains(g) ? "Built-in Windows power plan." : "Existing power plan on this PC.";
        return true;
    }

    public void Apply(string target, string value)
    {
        EnsureTarget(target);
        if (!IsAllowed(target, value, out var why)) throw new InvalidOperationException(why);
        _api.SetActive(Guid.Parse(value));
    }

    private static void EnsureTarget(string target)
    {
        if (target != "active") throw new ArgumentException("Unknown power target.", nameof(target));
    }
}
