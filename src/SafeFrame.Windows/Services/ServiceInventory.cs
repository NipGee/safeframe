using System.Runtime.InteropServices;
using System.ServiceProcess;
using SafeFrame.Core.Services;
using static SafeFrame.Windows.Native.ServiceNative;

namespace SafeFrame.Windows.Services;

public interface IServiceInventory
{
    IReadOnlyList<ServiceInfo> List();
    ServiceInfo? Read(string name);
}

/// <summary>Read-only service inventory via ServiceController + QueryServiceConfig(2). Needs no admin.</summary>
public sealed class ServiceInventory : IServiceInventory
{
    public IReadOnlyList<ServiceInfo> List()
    {
        var all = ServiceController.GetServices();
        try
        {
            var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            try
            {
                var infos = new List<ServiceInfo>(all.Length);
                foreach (var sc in all)
                {
                    try { infos.Add(Describe(sc, scm)); }
                    catch (InvalidOperationException) { /* service vanished or access denied: skip */ }
                }
                // Dependents computed from DependsOn so it's consistent and needs no extra access rights.
                var dependents = infos.SelectMany(i => i.DependsOn.Select(d => (Dep: d, On: i.Name)))
                    .GroupBy(x => x.Dep, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.On).ToList(), StringComparer.OrdinalIgnoreCase);
                return infos.Select(i => i with { Dependents = dependents.TryGetValue(i.Name, out var d) ? d : Array.Empty<string>() })
                            .OrderBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
            finally { if (scm != IntPtr.Zero) CloseServiceHandle(scm); }
        }
        finally { foreach (var s in all) s.Dispose(); }
    }

    public ServiceInfo? Read(string name) =>
        List().FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    private static ServiceInfo Describe(ServiceController sc, IntPtr scm)
    {
        var info = new ServiceInfo
        {
            Name = sc.ServiceName,
            DisplayName = sc.DisplayName,
            State = sc.Status switch
            {
                ServiceControllerStatus.Running => ServiceRunState.Running,
                ServiceControllerStatus.Stopped => ServiceRunState.Stopped,
                ServiceControllerStatus.Paused => ServiceRunState.Paused,
                _ => ServiceRunState.Pending,
            },
        };
        if (scm == IntPtr.Zero) return info;
        var h = OpenServiceW(scm, sc.ServiceName, SERVICE_QUERY_CONFIG);
        if (h == IntPtr.Zero) return info;
        try
        {
            var cfg = QueryConfig(h, out var deps, out var image);
            if (cfg is null) return info;
            var c = cfg.Value;
            bool delayed = QueryDelayed(h);
            return info with
            {
                Kind = KindOf(c.dwServiceType),
                StartType = c.dwStartType switch
                {
                    SERVICE_BOOT_START => ServiceStartType.Boot,
                    SERVICE_SYSTEM_START => ServiceStartType.System,
                    SERVICE_AUTO_START => delayed ? ServiceStartType.AutomaticDelayed : ServiceStartType.Automatic,
                    SERVICE_DEMAND_START => ServiceStartType.Manual,
                    SERVICE_DISABLED => ServiceStartType.Disabled,
                    _ => ServiceStartType.Unknown,
                },
                ImagePath = image,
                DependsOn = deps,
                Description = QueryDescription(h),
                HasTriggers = QueryTriggerCount(h) > 0,
            };
        }
        finally { CloseServiceHandle(h); }
    }

    internal static ServiceKind KindOf(uint type)
    {
        if ((type & (SERVICE_USER_SERVICE | SERVICE_USERSERVICE_INSTANCE)) != 0) return ServiceKind.PerUserService;
        if ((type & SERVICE_KERNEL_DRIVER) != 0) return ServiceKind.KernelDriver;
        if ((type & SERVICE_FILE_SYSTEM_DRIVER) != 0) return ServiceKind.FileSystemDriver;
        if ((type & SERVICE_WIN32_OWN_PROCESS) != 0) return ServiceKind.Win32OwnProcess;
        if ((type & SERVICE_WIN32_SHARE_PROCESS) != 0) return ServiceKind.Win32SharedProcess;
        return ServiceKind.Other;
    }

    private static QUERY_SERVICE_CONFIG? QueryConfig(IntPtr h, out IReadOnlyList<string> deps, out string image)
    {
        deps = Array.Empty<string>();
        image = "";
        QueryServiceConfigW(h, IntPtr.Zero, 0, out var needed);
        if (needed <= 0) return null;
        var buf = Marshal.AllocHGlobal(needed);
        try
        {
            if (!QueryServiceConfigW(h, buf, needed, out _)) return null;
            var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(buf);
            image = cfg.lpBinaryPathName == IntPtr.Zero ? "" : Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? "";
            deps = ReadMultiSz(cfg.lpDependencies).Where(d => !d.StartsWith('+')).ToList(); // '+' = load-order group
            return cfg;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static IEnumerable<string> ReadMultiSz(IntPtr p)
    {
        if (p == IntPtr.Zero) yield break;
        while (true)
        {
            var s = Marshal.PtrToStringUni(p);
            if (string.IsNullOrEmpty(s)) yield break;
            yield return s;
            p += (s.Length + 1) * 2;
        }
    }

    private static T WithConfig2<T>(IntPtr h, uint level, Func<IntPtr, T> read, T fallback)
    {
        QueryServiceConfig2W(h, level, IntPtr.Zero, 0, out var needed);
        if (needed <= 0) return fallback;
        var buf = Marshal.AllocHGlobal(needed);
        try { return QueryServiceConfig2W(h, level, buf, needed, out _) ? read(buf) : fallback; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static bool QueryDelayed(IntPtr h) =>
        WithConfig2(h, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, b => Marshal.ReadInt32(b) != 0, false);

    private static string QueryDescription(IntPtr h) =>
        WithConfig2(h, SERVICE_CONFIG_DESCRIPTION, b =>
        {
            var p = Marshal.ReadIntPtr(b);
            var s = p == IntPtr.Zero ? "" : Marshal.PtrToStringUni(p) ?? "";
            return s.StartsWith('@') ? "" : s; // unresolved resource reference
        }, "");

    private static int QueryTriggerCount(IntPtr h) =>
        WithConfig2(h, SERVICE_CONFIG_TRIGGER_INFO, b => Marshal.ReadInt32(b), 0);
}
