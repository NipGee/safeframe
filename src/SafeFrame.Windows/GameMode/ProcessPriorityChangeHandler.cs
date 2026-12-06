using System.ComponentModel;
using System.Runtime.InteropServices;
using SafeFrame.Core.Changes;
using SafeFrame.Core.GameMode;
using static SafeFrame.Windows.Native.ProcessNative;

namespace SafeFrame.Windows.GameMode;

/// <summary>
/// Temporary change: priority class of one specific process instance (PID + start time + path).
/// Refuses protected, system, other-session and Windows-folder processes, and never writes Realtime.
/// Uses SetPriorityClass with PROCESS_SET_INFORMATION; protected processes simply deny access.
/// </summary>
public sealed class ProcessPriorityChangeHandler : IChangeHandler, IEphemeralTargetHandler
{
    private readonly int _sessionId;
    private readonly string _windowsDir;

    public ProcessPriorityChangeHandler(int? sessionId = null)
    {
        _sessionId = sessionId ?? (ProcessIdToSessionId(GetCurrentProcessId(), out var s) ? s : -1);
        _windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
    }

    public string Kind => ChangeKinds.ProcessPriority;

    public bool TargetExists(string target) => Resolve(target, out _) is not null;

    public string ReadCurrent(string target)
    {
        var info = Resolve(target, out var why) ?? throw new InvalidOperationException(why);
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, info.Pid);
        if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var cls = GetPriorityClass(h);
        if (cls == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        return FromClass(cls);
    }

    public string Describe(string target, string value) => GameModeController.Pretty(value);

    public bool IsAllowed(string target, string value, out string reason)
    {
        if (!PriorityValues.Writable.Contains(value)) { reason = "That priority level is not allowed."; return false; }
        if (!ProcessTarget.TryParse(target, out _, out _, out var path)) { reason = "Invalid process identity."; return false; }
        var name = Path.GetFileNameWithoutExtension(path);
        if (ProcessSafety.IsProtectedName(name)) { reason = $"{name} is a protected process."; return false; }
        if (path.StartsWith(_windowsDir, StringComparison.OrdinalIgnoreCase)) { reason = "Windows components are never adjusted."; return false; }
        reason = "ok";
        return true;
    }

    public void Apply(string target, string value)
    {
        if (!IsAllowed(target, value, out var why)) throw new InvalidOperationException(why);
        var info = Resolve(target, out var gone) ?? throw new InvalidOperationException(gone);
        using var h = OpenProcess(PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, info.Pid);
        if (h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows denied access to this process (it may be elevated or protected).");
        // Re-check identity on the handle we are about to use, closing the PID-reuse race.
        var path = WindowsProcessSource.ImagePath(h);
        if (!GetProcessTimes(h, out var creation, out _, out _, out _) ||
            DateTime.FromFileTimeUtc(creation) != info.StartTimeUtc ||
            !string.Equals(path, info.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The process changed identity; not touching it.");
        if (!SetPriorityClass(h, ToClass(value))) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private ProcessInfo? Resolve(string target, out string reason)
    {
        if (!ProcessTarget.TryParse(target, out var pid, out var start, out var path)) { reason = "Invalid process identity."; return null; }
        var info = WindowsProcessSource.TryDescribe(pid);
        if (info is null || info.StartTimeUtc != start || !string.Equals(info.Path, path, StringComparison.OrdinalIgnoreCase))
        { reason = "The process is no longer running."; return null; }
        if (info.SessionId != _sessionId) { reason = "The process belongs to another user session."; return null; }
        reason = "ok";
        return info;
    }

    internal static string FromClass(uint cls) => cls switch
    {
        IDLE_PRIORITY_CLASS => PriorityValues.Idle,
        BELOW_NORMAL_PRIORITY_CLASS => PriorityValues.BelowNormal,
        NORMAL_PRIORITY_CLASS => PriorityValues.Normal,
        ABOVE_NORMAL_PRIORITY_CLASS => PriorityValues.AboveNormal,
        HIGH_PRIORITY_CLASS => PriorityValues.High,
        REALTIME_PRIORITY_CLASS => "Realtime",
        _ => "Unknown",
    };

    internal static uint ToClass(string value) => value switch
    {
        PriorityValues.Idle => IDLE_PRIORITY_CLASS,
        PriorityValues.BelowNormal => BELOW_NORMAL_PRIORITY_CLASS,
        PriorityValues.Normal => NORMAL_PRIORITY_CLASS,
        PriorityValues.AboveNormal => ABOVE_NORMAL_PRIORITY_CLASS,
        PriorityValues.High => HIGH_PRIORITY_CLASS,
        _ => throw new ArgumentOutOfRangeException(nameof(value), "Priority not allowed."),
    };
}
