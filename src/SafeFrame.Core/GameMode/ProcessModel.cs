namespace SafeFrame.Core.GameMode;

/// <summary>Identity of one running process instance. PID + start time guards against PID reuse.</summary>
public sealed record ProcessInfo(int Pid, DateTime StartTimeUtc, string Path, string Name, int SessionId)
{
    public string Target => ProcessTarget.Format(Pid, StartTimeUtc, Path);
}

public static class ProcessTarget
{
    public static string Format(int pid, DateTime startUtc, string path) => $"{pid}|{startUtc.Ticks}|{path}";

    public static bool TryParse(string target, out int pid, out DateTime startUtc, out string path)
    {
        pid = 0; startUtc = default; path = "";
        var parts = target.Split('|');
        if (parts.Length != 3 || !int.TryParse(parts[0], out pid) || pid <= 4 || !long.TryParse(parts[1], out var ticks)) return false;
        if (ticks <= 0 || ticks > DateTime.MaxValue.Ticks) return false;
        startUtc = new DateTime(ticks, DateTimeKind.Utc);
        path = parts[2];
        return path.Length > 3;
    }
}

public interface IProcessSource
{
    int CurrentSessionId { get; }
    /// <summary>Processes in the current user's session whose identity could be read. Never throws.</summary>
    IReadOnlyList<ProcessInfo> Snapshot();
}

/// <summary>Priority classes SafeFrame understands. Realtime is deliberately absent.</summary>
public static class PriorityValues
{
    public const string Idle = "Idle";
    public const string BelowNormal = "BelowNormal";
    public const string Normal = "Normal";
    public const string AboveNormal = "AboveNormal";
    public const string High = "High";

    /// <summary>Values that may be written (High only ever as a restore of an original value).</summary>
    public static readonly IReadOnlySet<string> Writable = new HashSet<string>(StringComparer.Ordinal)
        { Idle, BelowNormal, Normal, AboveNormal, High };
}

/// <summary>
/// Processes SafeFrame must never touch: core Windows, security, audio/input/display helpers,
/// anti-cheat, and itself. Matching is by image name without ".exe", case-insensitive.
/// The Windows handler additionally refuses anything under %WINDIR% or in another session.
/// </summary>
public static class ProcessSafety
{
    private static readonly HashSet<string> Denied = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows core
        "system", "idle", "registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso", "lsm",
        "svchost", "dwm", "explorer", "fontdrvhost", "sihost", "ctfmon", "conhost", "memory compression", "memcompression",
        "spoolsv", "taskhostw", "runtimebroker", "searchhost", "searchindexer", "startmenuexperiencehost",
        "shellexperiencehost", "textinputhost", "dllhost", "wmiprvse", "wudfhost", "audiodg", "trustedinstaller",
        "tiworker", "sgrmbroker", "userinit", "logonui", "consent", "lockapp", "applicationframehost", "systemsettings",
        // Security
        "msmpeng", "nissrv", "mpdefendercoreservice", "securityhealthservice", "securityhealthsystray", "smartscreen",
        "mssense", "sensendr",
        // Anti-cheat (never touch, never adjust)
        "easyanticheat", "easyanticheat_eos", "eaanticheat.gameservice", "beservice", "beservice_x64", "battleye",
        "vgc", "vgk", "vgtray", "faceit", "faceitclient", "faceitservice", "esportal", "xigncode", "x3", "gameguard",
        "npggsvc", "pnkbstra", "pnkbstrb", "ricochet", "eac_launcher", "mhyprot", "acesvc", "tencentace",
        // Display / audio / input driver helpers
        "nvcontainer", "nvdisplay.container", "nvidia share", "amdrsserv", "atiesrxx", "atieclxx", "radeonsoftware",
        "igfxem", "igfxcuiservice", "intelcphdcpsvc", "rtkaudiouniversalservice", "rtkaudservice", "nahimicsvc64",
        "wacomhost", "tabtip",
        // Ourselves
        "safeframe",
    };

    public static bool IsProtectedName(string imageNameWithoutExtension) =>
        string.IsNullOrWhiteSpace(imageNameWithoutExtension) || Denied.Contains(imageNameWithoutExtension.Trim());
}
