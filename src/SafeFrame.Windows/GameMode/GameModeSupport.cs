using Microsoft.Win32;
using SafeFrame.Core.Analysis;
using SafeFrame.Core.GameMode;
using SafeFrame.Windows.Power;

namespace SafeFrame.Windows.GameMode;

/// <summary>
/// Per-user sign-in recovery: while temporary Game Mode changes are in effect, a value under
/// HKCU\...\Run starts "safeframe-cli.exe recover" at the next sign-in, so a crash or restart can't
/// leave changes behind. It is removed as soon as nothing temporary remains. No admin needed.
/// </summary>
public sealed class RunKeyRecoveryRegistration : IRecoveryRegistration
{
    public const string ValueName = "SafeFrameRecovery";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _cliPath;
    private readonly string? _dataDir;

    public RunKeyRecoveryRegistration(string cliPath, string? dataDir = null)
    {
        var full = Path.GetFullPath(cliPath);
        if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || full.Contains('"'))
            throw new ArgumentException("Invalid recovery executable path.", nameof(cliPath));
        _cliPath = full;
        if (dataDir is not null)
        {
            var d = Path.GetFullPath(dataDir).TrimEnd('\\');
            if (d.Contains('"')) throw new ArgumentException("Invalid data directory.", nameof(dataDir));
            _dataDir = d;
        }
    }

    /// <summary>Exact command written to the Run key; both paths are quoted.</summary>
    public string Command => _dataDir is null
        ? $"\"{_cliPath}\" recover"
        : $"\"{_cliPath}\" recover --data-dir \"{_dataDir}\"";

    public bool IsRegistered
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) is string;
        }
    }

    public void Register()
    {
        if (!File.Exists(_cliPath)) return; // recovery tool not installed alongside: app startup recovery still applies
        using var k = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        k.SetValue(ValueName, Command, RegistryValueKind.String);
    }

    public void Unregister()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        k?.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

/// <summary>Live environment facts for Game Mode, refreshed from the latest scan.</summary>
public sealed class WindowsGameModeHost : IGameModeHost
{
    private readonly IPowerSchemeApi _power;
    private readonly Func<EnvironmentFlags> _env;

    public WindowsGameModeHost(IPowerSchemeApi power, Func<EnvironmentFlags> env)
    {
        _power = power;
        _env = env;
    }

    public EnvironmentFlags Environment
    {
        get
        {
            var e = _env();
            // Battery state can change between scans; re-read it live.
            if (Native.NativeMethods.GetSystemPowerStatus(out var ps))
            {
                var hasBattery = ps.BatteryFlag != 128 && ps.BatteryFlag != 255;
                e = e with { HasBattery = hasBattery, OnBattery = hasBattery && ps.ACLineStatus == 0 };
            }
            return e;
        }
    }

    public bool IsHighPerformancePlanAvailable()
    {
        try { return _power.Enumerate().Any(s => s.Id == KnownPowerSchemes.HighPerformance); }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
