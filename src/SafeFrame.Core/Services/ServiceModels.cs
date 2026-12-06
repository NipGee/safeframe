namespace SafeFrame.Core.Services;

public enum ServiceStartType { Boot, System, Automatic, AutomaticDelayed, Manual, Disabled, Unknown }

public enum ServiceKind { Win32OwnProcess, Win32SharedProcess, KernelDriver, FileSystemDriver, PerUserService, Other }

public enum ServiceRunState { Stopped, Running, Pending, Paused, Unknown }

/// <summary>Read-only facts about one service, as reported by the Service Control Manager.</summary>
public sealed record ServiceInfo
{
    public required string Name { get; init; }
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public ServiceRunState State { get; init; } = ServiceRunState.Unknown;
    public ServiceStartType StartType { get; init; } = ServiceStartType.Unknown;
    public ServiceKind Kind { get; init; } = ServiceKind.Other;
    public string ImagePath { get; init; } = "";
    /// <summary>Services this one needs.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = Array.Empty<string>();
    /// <summary>Services that need this one.</summary>
    public IReadOnlyList<string> Dependents { get; init; } = Array.Empty<string>();
    /// <summary>Started on demand by a trigger (device arrival, network, ETW…).</summary>
    public bool HasTriggers { get; init; }
}

public enum ServiceRisk
{
    /// <summary>Required by Windows/security/hardware/anti-cheat: never changed.</summary>
    Locked,
    /// <summary>Not in SafeFrame's catalog: no recommendation, never changed.</summary>
    Unknown,
    Medium,
    Low,
}

public sealed record ServiceClassification
{
    public required ServiceRisk Risk { get; init; }
    public required string Purpose { get; init; }
    public required string Recommendation { get; init; }
    /// <summary>Start types SafeFrame will set. Empty for Locked/Unknown.</summary>
    public IReadOnlySet<ServiceStartType> AllowedTargets { get; init; } = new HashSet<ServiceStartType>();
    public ServiceStartType? SuggestedTarget { get; init; }
    /// <summary>What may stop working if changed.</summary>
    public string Impact { get; init; } = "";
    /// <summary>Optional machine condition for the suggestion (e.g. SSD + 16 GB).</summary>
    public ServiceCondition Condition { get; init; } = ServiceCondition.None;

    public bool IsChangeable => AllowedTargets.Count > 0;
}

public enum ServiceCondition { None, SsdAndAtLeast16GB }

/// <summary>Machine facts the planner uses for conditional suggestions.</summary>
public sealed record ServiceContext(bool SystemDriveIsSsd, double RamGiB);

public static class ServiceText
{
    public static string Pretty(ServiceStartType t) => t switch
    {
        ServiceStartType.AutomaticDelayed => "Automatic (Delayed Start)",
        _ => t.ToString(),
    };
}
