using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SafeFrame.Core.GameMode;
using static SafeFrame.Windows.Native.ProcessNative;

namespace SafeFrame.Windows.GameMode;

/// <summary>Enumerates processes in the current session using query-limited access only.</summary>
public sealed class WindowsProcessSource : IProcessSource
{
    public WindowsProcessSource()
    {
        CurrentSessionId = ProcessIdToSessionId(GetCurrentProcessId(), out var s) ? s : -1;
    }

    public int CurrentSessionId { get; }

    public IReadOnlyList<ProcessInfo> Snapshot()
    {
        var list = new List<ProcessInfo>();
        var procs = Process.GetProcesses();
        try
        {
            foreach (var p in procs)
            {
                var info = TryDescribe(p.Id);
                if (info is not null && info.SessionId == CurrentSessionId) list.Add(info);
            }
        }
        finally { foreach (var p in procs) p.Dispose(); }
        return list;
    }

    /// <summary>Reads identity of one PID; null when exited or access is denied (e.g. elevated/protected).</summary>
    internal static ProcessInfo? TryDescribe(int pid)
    {
        if (pid <= 4) return null;
        if (!ProcessIdToSessionId(pid, out var session)) return null;
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        var path = ImagePath(h);
        if (path is null) return null;
        if (!GetProcessTimes(h, out var creation, out var exit, out _, out _)) return null;
        if (exit != 0) return null;
        var start = DateTime.FromFileTimeUtc(creation);
        return new ProcessInfo(pid, start, path, Path.GetFileNameWithoutExtension(path), session);
    }

    internal static string? ImagePath(SafeProcessHandle h)
    {
        var sb = new StringBuilder(1024);
        int size = sb.Capacity;
        return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
    }
}
