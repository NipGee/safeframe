using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using SafeFrame.Core.Games;
using SafeFrame.Core.Privileged;
using SafeFrame.Core.Services;
using SafeFrame.Core.Startup;
using SafeFrame.Windows.Services;
using SafeFrame.Windows.Startup;
using static SafeFrame.Windows.Native.ProcessNative;
using static SafeFrame.Windows.Native.ServiceNative;

namespace SafeFrame.Windows.Privileged;

/// <summary>
/// Runs inside the elevated helper only. Every method re-reads live state and re-applies the same
/// rules the app used for its preview, then writes, then verifies the write.
/// </summary>
public sealed class WindowsPrivilegedOperations : IPrivilegedOperations
{
    private readonly IServiceInventory _services;
    private readonly IStartupStore _startup;

    public WindowsPrivilegedOperations(IServiceInventory services, IStartupStore startup)
    {
        _services = services;
        _startup = startup;
    }

    public void SetServiceStartType(string service, ServiceStartType startType)
    {
        var all = _services.List();
        var live = all.FirstOrDefault(s => string.Equals(s.Name, service, StringComparison.OrdinalIgnoreCase))
                   ?? throw new InvalidOperationException("Service not found.");
        if (live.StartType == startType) return; // already in the requested state
        var plan = ServicePlanner.Plan(live, startType, all, context: null, enforceConditions: false);
        if (!plan.Allowed) throw new InvalidOperationException(plan.Reason);

        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var h = OpenServiceW(scm, live.Name, SERVICE_QUERY_CONFIG | SERVICE_CHANGE_CONFIG);
            if (h == IntPtr.Zero) throw new Win32Exception();
            try
            {
                uint raw = startType switch
                {
                    ServiceStartType.Automatic or ServiceStartType.AutomaticDelayed => SERVICE_AUTO_START,
                    ServiceStartType.Manual => SERVICE_DEMAND_START,
                    ServiceStartType.Disabled => SERVICE_DISABLED,
                    _ => throw new InvalidOperationException("Start type not allowed."),
                };
                if (!ChangeServiceConfigW(h, SERVICE_NO_CHANGE, raw, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null))
                    throw new Win32Exception();
                if (raw == SERVICE_AUTO_START)
                {
                    var info = new SERVICE_DELAYED_AUTO_START_INFO { fDelayedAutostart = startType == ServiceStartType.AutomaticDelayed ? 1 : 0 };
                    if (!ChangeServiceConfig2W(h, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, ref info)) throw new Win32Exception();
                }
            }
            finally { CloseServiceHandle(h); }
        }
        finally { CloseServiceHandle(scm); }

        var after = _services.Read(live.Name)?.StartType;
        if (after != startType) throw new InvalidOperationException($"Windows reports {after} after the change; it may be protected.");
    }

    public void SetStartupApproval(StartupLocation location, string entryName, string approvalRaw)
    {
        if (location is not (StartupLocation.LocalMachineRun or StartupLocation.LocalMachineRun32 or StartupLocation.CommonStartupFolder))
            throw new InvalidOperationException("Only all-users startup entries are handled here.");
        if (approvalRaw != StartupApproval.Absent && !_startup.Exists(location, entryName))
            throw new InvalidOperationException("That startup entry no longer exists.");
        if (!StartupApproval.IsEnabled(approvalRaw))
        {
            var entry = _startup.List().FirstOrDefault(e => e.Location == location && e.Name == entryName)
                        ?? new StartupEntry { Location = location, Name = entryName, Command = "", ApprovalRaw = approvalRaw };
            if (StartupClassifier.Classify(entry).Risk == StartupRisk.Locked)
                throw new InvalidOperationException("Security or anti-cheat startup items are never turned off.");
        }
        RegistryStartupStore.WriteApproval(location, entryName, approvalRaw);
        if (_startup.ReadApproval(location, entryName) != approvalRaw)
            throw new InvalidOperationException("The startup setting didn't stick.");
    }

    public RestorePointResult CreateRestorePoint(string description)
    {
        int before = CountRestorePoints();
        var info = new RESTOREPOINTINFOW { dwEventType = BEGIN_SYSTEM_CHANGE, dwRestorePtType = MODIFY_SETTINGS, szDescription = description };
        if (!SRSetRestorePointW(ref info, out var status))
        {
            return status.nStatus == ERROR_SERVICE_DISABLED
                ? new RestorePointResult(RestorePointOutcome.Disabled, "System Protection is turned off for the system drive.")
                : new RestorePointResult(RestorePointOutcome.Failed, $"System Restore returned error {status.nStatus}.");
        }
        var end = new RESTOREPOINTINFOW { dwEventType = END_SYSTEM_CHANGE, dwRestorePtType = MODIFY_SETTINGS, llSequenceNumber = status.llSequenceNumber, szDescription = "" };
        SRSetRestorePointW(ref end, out _);
        int after = CountRestorePoints();
        if (before >= 0 && after >= 0 && after <= before)
            return new RestorePointResult(RestorePointOutcome.SkippedRecent, "Windows skipped it because a restore point was created in the last 24 hours.");
        return new RestorePointResult(RestorePointOutcome.Created, "Restore point created.");
    }

    private static int CountRestorePoints()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\default", "SELECT SequenceNumber FROM SystemRestore");
            using var results = searcher.Get();
            return results.Count;
        }
        catch (ManagementException) { return -1; }
        catch (COMException) { return -1; }
        catch (UnauthorizedAccessException) { return -1; }
    }

    private const uint SERVICE_CHANGE_CONFIG = 0x0002;
    private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    private const int BEGIN_SYSTEM_CHANGE = 100;
    private const int END_SYSTEM_CHANGE = 101;
    private const int MODIFY_SETTINGS = 12;
    private const int ERROR_SERVICE_DISABLED = 1058;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_DELAYED_AUTO_START_INFO { public int fDelayedAutostart; }

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct RESTOREPOINTINFOW
    {
        public int dwEventType;
        public int dwRestorePtType;
        public long llSequenceNumber;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szDescription;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct STATEMGRSTATUS
    {
        public int nStatus;
        public long llSequenceNumber;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint type, uint start, uint error, string? binary,
        string? group, IntPtr tag, string? deps, string? account, string? password, string? display);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(IntPtr service, uint level, ref SERVICE_DELAYED_AUTO_START_INFO info);

    [DllImport("srclient.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SRSetRestorePointW(ref RESTOREPOINTINFOW info, out STATEMGRSTATUS status);
}

/// <summary>
/// Accepts only SafeFrame.exe or safeframe-cli.exe from the helper's own folder. When the helper
/// is Authenticode-signed, the client must carry a valid signature from the same signer.
/// </summary>
public sealed class ImageClientVerifier : IClientVerifier
{
    private static readonly string[] Clients = { "SafeFrame.exe", "safeframe-cli.exe" };
    private readonly string _directory;
    private readonly IExecutableInspector _inspector;
    private readonly string _selfPath;

    public ImageClientVerifier(string helperPath, IExecutableInspector inspector)
    {
        _selfPath = Path.GetFullPath(helperPath);
        _directory = Path.GetDirectoryName(_selfPath)!;
        _inspector = inspector;
    }

    public bool Verify(int clientPid, out string reason)
    {
        var image = ImagePath(clientPid);
        if (image is null) { reason = "client image unreadable"; return false; }
        var dir = Path.GetDirectoryName(image);
        var name = Path.GetFileName(image);
        if (!string.Equals(dir, _directory, StringComparison.OrdinalIgnoreCase) ||
            !Clients.Contains(name, StringComparer.OrdinalIgnoreCase))
        { reason = "client is not a SafeFrame program from the helper's folder"; return false; }

        var self = _inspector.Inspect(_selfPath);
        if (self.SignatureValid)
        {
            var client = _inspector.Inspect(image);
            if (!client.SignatureValid || client.SignerSubject is null || !string.Equals(client.SignerSubject, self.SignerSubject, StringComparison.Ordinal))
            { reason = "client signature does not match the helper's"; return false; }
        }
        reason = "ok";
        return true;
    }

    private static string? ImagePath(int pid)
    {
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        var sb = new StringBuilder(1024);
        int size = sb.Capacity;
        return QueryFullProcessImageNameW(h, 0, sb, ref size) ? Path.GetFullPath(sb.ToString(0, size)) : null;
    }
}
