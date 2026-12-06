using SafeFrame.Core.Analysis;
using SafeFrame.Core.Changes;

namespace SafeFrame.Core.Recommendations;

public interface IRecommendationRule
{
    IEnumerable<Recommendation> Evaluate(SystemSnapshot snapshot);
}

public sealed class RecommendationEngine
{
    private readonly IReadOnlyList<IRecommendationRule> _rules;

    public RecommendationEngine(IEnumerable<IRecommendationRule>? rules = null)
    {
        _rules = (rules ?? DefaultRules()).ToList();
    }

    public static IEnumerable<IRecommendationRule> DefaultRules() => new IRecommendationRule[]
    {
        new EnvironmentRule(),
        new PowerPlanRule(),
        new MemoryRule(),
        new StorageRule(),
        new StartupRule(),
        new GpuDriverAgeRule(),
    };

    /// <summary>Evaluates all rules; a failing rule is reported, never fatal.</summary>
    public IReadOnlyList<Recommendation> Evaluate(SystemSnapshot snapshot)
    {
        var list = new List<Recommendation>();
        foreach (var rule in _rules)
        {
            try { list.AddRange(rule.Evaluate(snapshot)); }
            catch (Exception ex)
            {
                list.Add(new Recommendation
                {
                    Id = "rule-error." + rule.GetType().Name,
                    Title = "One check could not be completed",
                    Category = RecommendationCategory.Environment,
                    EstimatedImpact = ImpactLevel.None,
                    Risk = RiskLevel.Low,
                    Explanation = $"The {rule.GetType().Name} check failed: {ex.Message}",
                    AffectedAreas = "None.",
                    ReversalMethod = "Nothing was changed.",
                });
            }
        }
        return list
            .OrderByDescending(r => r.IsActionable)
            .ThenByDescending(r => r.EstimatedImpact)
            .ThenBy(r => r.Risk)
            .ToList();
    }
}

/// <summary>Explains environment conditions that make SafeFrame more conservative.</summary>
public sealed class EnvironmentRule : IRecommendationRule
{
    public IEnumerable<Recommendation> Evaluate(SystemSnapshot s)
    {
        var e = s.Environment;
        if (!e.IsSupportedOs)
            yield return Info("env.unsupported-os", "Analysis-only: this Windows version is not supported for changes",
                $"Detected {s.Os.ProductName} build {s.Os.Build}. SafeFrame supports Windows 10 22H2 and Windows 11 22H2 or newer. You can still view the analysis.");
        if (e.IsManagedDevice)
            yield return Info("env.managed", "This PC appears to be managed by an organization",
                "Work or school management was detected (domain join or device management enrollment). SafeFrame will not change settings that your administrator may control.");
        if (e.IsVirtualMachine)
            yield return Info("env.vm", "Running inside a virtual machine",
                "Power and hardware settings inside a virtual machine are usually controlled by the host, so SafeFrame won't change them.");
        if (e.OnBattery)
            yield return Info("env.battery", "Running on battery",
                "Performance-oriented power changes are disabled on battery because they shorten battery life and increase heat. Plug in for gaming sessions.");
    }

    private static Recommendation Info(string id, string title, string text) => new()
    {
        Id = id, Title = title, Category = RecommendationCategory.Environment,
        EstimatedImpact = ImpactLevel.None, Risk = RiskLevel.Low,
        Explanation = text, AffectedAreas = "Nothing is changed.", ReversalMethod = "Not applicable.",
    };
}

/// <summary>
/// The prototype's one actionable optimization: switch to the documented High performance plan
/// while plugged in. Reversible by restoring the previous plan GUID.
/// </summary>
public sealed class PowerPlanRule : IRecommendationRule
{
    public const string Id = "power.high-performance";

    public IEnumerable<Recommendation> Evaluate(SystemSnapshot s)
    {
        var active = s.Power.ActiveScheme;
        if (active is null)
        {
            yield return new Recommendation
            {
                Id = "power.unknown", Title = "Power plan could not be read", Category = RecommendationCategory.Power,
                EstimatedImpact = ImpactLevel.None, Risk = RiskLevel.Low,
                Explanation = "Windows did not report the active power plan, so SafeFrame will not change it.",
                AffectedAreas = "Nothing is changed.", ReversalMethod = "Not applicable.",
            };
            yield break;
        }

        if (active.Id == KnownPowerSchemes.HighPerformance || active.Id == KnownPowerSchemes.UltimatePerformance)
            yield break; // already performance-oriented: no recommendation (avoid placebo)

        var high = s.Power.AvailableSchemes.FirstOrDefault(p => p.Id == KnownPowerSchemes.HighPerformance);
        if (high is null)
        {
            yield return new Recommendation
            {
                Id = "power.use-power-mode", Title = "Use the \"Best performance\" power mode while gaming",
                Category = RecommendationCategory.Power, EstimatedImpact = ImpactLevel.Low, Risk = RiskLevel.Low,
                Explanation = "This PC only exposes the Balanced power plan (common on modern laptops and Windows 11). " +
                              "Windows' own power-mode setting is the supported way to favour performance here. SafeFrame does not create hidden plans.",
                AffectedAreas = "Higher power use, fan noise and heat while the mode is active.",
                ReversalMethod = "Switch the power mode back to Balanced in Settings.",
                SettingsUri = "ms-settings:powersleep",
                TechnicalDetail = $"Active scheme {active.Id}; High performance scheme {KnownPowerSchemes.HighPerformance} not present.",
            };
            yield break;
        }

        string? blocked = null;
        var env = s.Environment;
        if (env.OnBattery) blocked = "The PC is running on battery.";
        else if (env.IsVirtualMachine) blocked = "Power plans in a virtual machine are controlled by the host.";
        else if (env.PowerSchemePolicyControlled) blocked = "The power plan is set by Group Policy on this PC.";

        var laptopNote = env.HasBattery
            ? " On laptops this mainly helps while plugged in; SafeFrame won't apply it on battery."
            : "";

        yield return new Recommendation
        {
            Id = Id,
            Title = "Switch to the High performance power plan",
            Category = RecommendationCategory.Power,
            EstimatedImpact = ImpactLevel.Low,
            Risk = RiskLevel.Low,
            Explanation = $"Your PC is using \"{active.Name}\". High performance keeps the processor from dropping to its lowest " +
                          "power states as aggressively, which can reduce frame-time spikes in CPU-limited games. " +
                          "Many games will show little or no FPS change, especially if the graphics card is the bottleneck — measure before and after." + laptopNote,
            AffectedAreas = "Higher idle power use and heat; fans may run more often. Sleep and display-off timers follow the High performance plan's settings.",
            ReversalMethod = $"Undo in History restores \"{active.Name}\" exactly. You can also pick it in Control Panel > Power Options.",
            TechnicalDetail = $"PowerSetActiveScheme {active.Id} → {high.Id} (powrprof.dll, no administrator rights needed).",
            BlockedReason = blocked,
            ProposedChanges = new[]
            {
                new ProposedChange
                {
                    Kind = ChangeKinds.PowerScheme,
                    Target = "active",
                    DisplayName = "Active power plan",
                    CurrentValue = active.Id.ToString(),
                    CurrentDisplay = active.Name,
                    NewValue = high.Id.ToString(),
                    NewDisplay = high.Name,
                },
            },
        };
    }
}

public sealed class MemoryRule : IRecommendationRule
{
    public IEnumerable<Recommendation> Evaluate(SystemSnapshot s)
    {
        var gib = s.Memory.TotalGiB;
        if (gib <= 0) yield break;
        if (gib < 7.5)
            yield return Advice("memory.low", $"Only {gib:0.#} GB of memory installed", ImpactLevel.High,
                "Many current games need 8–16 GB. With less, Windows pages to disk, which causes stutter that software settings cannot fix. Closing browsers and chat apps before playing helps; adding memory helps most.");
        else if (s.Memory.LoadPercent >= 80)
            yield return Advice("memory.pressure", $"Memory is {s.Memory.LoadPercent}% in use right now", ImpactLevel.Medium,
                "High memory use before a game starts can cause stutter. Close apps you don't need while gaming (browsers with many tabs are common culprits).");
    }

    private static Recommendation Advice(string id, string title, ImpactLevel impact, string text) => new()
    {
        Id = id, Title = title, Category = RecommendationCategory.Memory, EstimatedImpact = impact, Risk = RiskLevel.Low,
        Explanation = text, AffectedAreas = "Nothing is changed automatically.", ReversalMethod = "Not applicable.",
    };
}

public sealed class StorageRule : IRecommendationRule
{
    public IEnumerable<Recommendation> Evaluate(SystemSnapshot s)
    {
        var sys = s.Drives.FirstOrDefault(d => d.IsSystemDrive);
        if (sys is null) yield break;
        if (sys.TotalBytes > 0 && sys.FreePercent < 10)
            yield return new Recommendation
            {
                Id = "storage.low-space", Title = $"System drive {sys.Name} is {100 - sys.FreePercent:0}% full",
                Category = RecommendationCategory.Storage, EstimatedImpact = ImpactLevel.Medium, Risk = RiskLevel.Low,
                Explanation = "Very low free space slows updates, shader caches and the page file. Use Windows Storage Sense or uninstall games you no longer play. SafeFrame never deletes files itself.",
                AffectedAreas = "Nothing is changed automatically.", ReversalMethod = "Not applicable.",
                SettingsUri = "ms-settings:storagesense",
            };
        if (sys.Media == MediaKind.Hdd)
            yield return new Recommendation
            {
                Id = "storage.hdd", Title = "Windows is installed on a hard disk (HDD)",
                Category = RecommendationCategory.Storage, EstimatedImpact = ImpactLevel.High, Risk = RiskLevel.Low,
                Explanation = "Spinning hard disks cause long load times and texture-streaming stutter. Moving Windows and games to an SSD is the single biggest responsiveness upgrade for this PC.",
                AffectedAreas = "Nothing is changed automatically.", ReversalMethod = "Not applicable.",
            };
    }
}

public sealed class StartupRule : IRecommendationRule
{
    public const int Threshold = 12;

    public IEnumerable<Recommendation> Evaluate(SystemSnapshot s)
    {
        if (s.StartupItems.Count < Threshold) yield break;
        yield return new Recommendation
        {
            Id = "startup.many", Title = $"{s.StartupItems.Count} programs start with Windows",
            Category = RecommendationCategory.Startup, EstimatedImpact = ImpactLevel.Low, Risk = RiskLevel.Low,
            Explanation = "Each startup program uses memory and CPU in the background. Review the list and turn off ones you don't need at startup (Settings > Apps > Startup). A guided startup manager is planned for a later SafeFrame version.",
            AffectedAreas = "Nothing is changed automatically.", ReversalMethod = "Re-enable items in Settings > Apps > Startup.",
            SettingsUri = "ms-settings:startupapps",
            TechnicalDetail = string.Join("; ", s.StartupItems.Select(i => $"{i.Name} ({i.Scope})")),
        };
    }
}

public sealed class GpuDriverAgeRule : IRecommendationRule
{
    private readonly Func<DateTime> _now;
    public GpuDriverAgeRule(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.Now);

    public IEnumerable<Recommendation> Evaluate(SystemSnapshot s)
    {
        foreach (var gpu in s.Gpus)
        {
            if (gpu.DriverDate is not { } date) continue;
            if (gpu.Name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) ||
                gpu.Name.Contains("Remote", StringComparison.OrdinalIgnoreCase)) continue;
            var ageDays = (_now() - date).TotalDays;
            if (ageDays < 365) continue;
            yield return new Recommendation
            {
                Id = "gpu.old-driver." + new string(gpu.Name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant(),
                Title = $"Graphics driver for {gpu.Name} is over a year old",
                Category = RecommendationCategory.Drivers, EstimatedImpact = ImpactLevel.Medium, Risk = RiskLevel.Low,
                Explanation = $"Driver {gpu.DriverVersion} is dated {date:d}. GPU makers regularly ship fixes and game-specific optimizations. Update from the GPU maker's official app/website or Windows Update. SafeFrame never installs or removes drivers itself.",
                AffectedAreas = "Nothing is changed automatically.", ReversalMethod = "Driver updates can be rolled back in Device Manager.",
            };
        }
    }
}

/// <summary>Builds the "Restore defaults" proposal for settings SafeFrame manages.</summary>
public static class DefaultsProvider
{
    public const string Id = "defaults.power";

    public static Recommendation? RestorePowerDefault(SystemSnapshot s)
    {
        var active = s.Power.ActiveScheme;
        var balanced = s.Power.AvailableSchemes.FirstOrDefault(p => p.Id == KnownPowerSchemes.Balanced);
        if (active is null || balanced is null || active.Id == balanced.Id) return null;
        return new Recommendation
        {
            Id = Id, Title = "Restore the Windows default power plan (Balanced)",
            Category = RecommendationCategory.Power, EstimatedImpact = ImpactLevel.None, Risk = RiskLevel.Low,
            Explanation = "Balanced is Windows' default plan and adjusts performance to demand.",
            AffectedAreas = "Lower power use; the processor may clock down more when idle.",
            ReversalMethod = "Undo in History restores the plan you had before.",
            ProposedChanges = new[]
            {
                new ProposedChange
                {
                    Kind = ChangeKinds.PowerScheme, Target = "active", DisplayName = "Active power plan",
                    CurrentValue = active.Id.ToString(), CurrentDisplay = active.Name,
                    NewValue = balanced.Id.ToString(), NewDisplay = balanced.Name,
                },
            },
        };
    }
}
