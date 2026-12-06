namespace SafeFrame.Core.Analysis;

/// <summary>Immutable, read-only description of the machine at a point in time.</summary>
public sealed record SystemSnapshot
{
    public DateTimeOffset TakenAt { get; init; } = DateTimeOffset.Now;
    public OsInfo Os { get; init; } = new();
    public CpuInfo Cpu { get; init; } = new();
    public IReadOnlyList<GpuInfo> Gpus { get; init; } = Array.Empty<GpuInfo>();
    public MemoryInfo Memory { get; init; } = new();
    public IReadOnlyList<DriveInfoModel> Drives { get; init; } = Array.Empty<DriveInfoModel>();
    public PowerInfo Power { get; init; } = new();
    public EnvironmentFlags Environment { get; init; } = new();
    public IReadOnlyList<StartupItem> StartupItems { get; init; } = Array.Empty<StartupItem>();
    public ServiceSummary Services { get; init; } = new();
    public int ProcessCount { get; init; }
    /// <summary>Non-fatal problems hit while probing (e.g. WMI unavailable). Shown to the user.</summary>
    public IReadOnlyList<string> ProbeWarnings { get; init; } = Array.Empty<string>();
}

public sealed record OsInfo
{
    public string ProductName { get; init; } = "Unknown";
    public string DisplayVersion { get; init; } = "";
    public string Edition { get; init; } = "";
    public int Build { get; init; }
    public bool Is64Bit { get; init; }
}

public sealed record CpuInfo
{
    public string Name { get; init; } = "Unknown";
    public int LogicalProcessors { get; init; }
    public int PhysicalCores { get; init; }
}

public sealed record GpuInfo
{
    public string Name { get; init; } = "Unknown";
    public string DriverVersion { get; init; } = "";
    public DateTime? DriverDate { get; init; }
    public long? DedicatedMemoryBytes { get; init; }
}

public sealed record MemoryInfo
{
    public ulong TotalBytes { get; init; }
    public ulong AvailableBytes { get; init; }
    public uint LoadPercent { get; init; }
    public double TotalGiB => TotalBytes / 1024d / 1024d / 1024d;
}

public enum MediaKind { Unknown, Hdd, Ssd, Nvme, Removable, Network }

public sealed record DriveInfoModel
{
    public string Name { get; init; } = "";
    public string Format { get; init; } = "";
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public bool IsSystemDrive { get; init; }
    public MediaKind Media { get; init; } = MediaKind.Unknown;
    public double FreePercent => TotalBytes <= 0 ? 0 : FreeBytes * 100d / TotalBytes;
}

public sealed record PowerScheme(Guid Id, string Name);

public sealed record PowerInfo
{
    public PowerScheme? ActiveScheme { get; init; }
    public IReadOnlyList<PowerScheme> AvailableSchemes { get; init; } = Array.Empty<PowerScheme>();
}

public sealed record EnvironmentFlags
{
    public bool IsAdmin { get; init; }
    public bool HasBattery { get; init; }
    public bool OnBattery { get; init; }
    public bool IsVirtualMachine { get; init; }
    public bool IsManagedDevice { get; init; }
    public bool IsSupportedOs { get; init; }
    public bool IsSMode { get; init; }
    public bool PowerSchemePolicyControlled { get; init; }
}

public enum StartupScope { CurrentUser, AllUsers, StartupFolder }

public sealed record StartupItem(string Name, string Command, StartupScope Scope);

public sealed record ServiceSummary
{
    public int Total { get; init; }
    public int Running { get; init; }
    public int Automatic { get; init; }
    public int Disabled { get; init; }
}

/// <summary>Well-known power scheme GUIDs (documented in powrprof / powercfg).</summary>
public static class KnownPowerSchemes
{
    public static readonly Guid PowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    public static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid UltimatePerformance = new("e9a42b02-d5df-448d-aa00-03f14749eb61");
}
