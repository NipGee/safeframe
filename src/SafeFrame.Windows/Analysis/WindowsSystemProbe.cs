using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using SafeFrame.Core.Analysis;
using SafeFrame.Core.Safety;
using SafeFrame.Windows.Power;
using static SafeFrame.Windows.Native.NativeMethods;

namespace SafeFrame.Windows.Analysis;

/// <summary>
/// Read-only probe. Uses WMI/CIM, the registry (read access only) and documented Win32 calls.
/// Every section is isolated: a failure becomes a warning instead of aborting the scan.
/// Nothing collected here leaves the machine.
/// </summary>
public sealed class WindowsSystemProbe : ISystemProbe
{
    private readonly IPowerSchemeApi _power;
    private readonly List<string> _warnings = new();

    public WindowsSystemProbe(IPowerSchemeApi? power = null) => _power = power ?? new PowerSchemeApi();

    public Task<SystemSnapshot> CaptureAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Capture(cancellationToken), cancellationToken);

    private SystemSnapshot Capture(CancellationToken ct)
    {
        _warnings.Clear();
        var os = Try("Windows version", ReadOs, new OsInfo());
        ct.ThrowIfCancellationRequested();
        var cpu = Try("Processor", ReadCpu, new CpuInfo());
        var gpus = Try("Graphics", ReadGpus, Array.Empty<GpuInfo>());
        ct.ThrowIfCancellationRequested();
        var mem = Try("Memory", ReadMemory, new MemoryInfo());
        var drives = Try("Storage", ReadDrives, Array.Empty<DriveInfoModel>());
        ct.ThrowIfCancellationRequested();
        var power = Try("Power plan", ReadPower, new PowerInfo());
        var env = Try("Environment", () => ReadEnvironment(os), new EnvironmentFlags { IsSupportedOs = false });
        ct.ThrowIfCancellationRequested();
        var startup = Try("Startup programs", ReadStartup, Array.Empty<StartupItem>());
        var services = Try("Services", ReadServices, new ServiceSummary());
        var procs = Try("Processes", CountProcesses, 0);

        return new SystemSnapshot
        {
            Os = os, Cpu = cpu, Gpus = gpus, Memory = mem, Drives = drives, Power = power,
            Environment = env, StartupItems = startup, Services = services, ProcessCount = procs,
            ProbeWarnings = _warnings.ToArray(),
        };
    }

    private T Try<T>(string section, Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException
                                   or System.ComponentModel.Win32Exception or InvalidOperationException
                                   or IOException or System.Security.SecurityException)
        {
            _warnings.Add($"{section}: could not be read ({ex.GetType().Name}).");
            return fallback;
        }
    }

    // ---------------- sections ----------------

    private static OsInfo ReadOs()
    {
        string caption = "Windows";
        int build = Environment.OSVersion.Version.Build;
        using (var s = new ManagementObjectSearcher("SELECT Caption, BuildNumber FROM Win32_OperatingSystem"))
        foreach (ManagementObject o in s.Get())
            using (o)
            {
                caption = (o["Caption"] as string)?.Trim() ?? caption;
                if (int.TryParse(o["BuildNumber"] as string, out var b)) build = b;
            }

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        return new OsInfo
        {
            ProductName = caption,
            DisplayVersion = key?.GetValue("DisplayVersion") as string ?? "",
            Edition = key?.GetValue("EditionID") as string ?? "",
            Build = build,
            Is64Bit = Environment.Is64BitOperatingSystem,
        };
    }

    private static CpuInfo ReadCpu()
    {
        using var s = new ManagementObjectSearcher("SELECT Name, NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor");
        string name = "Unknown"; int cores = 0, logical = 0;
        foreach (ManagementObject o in s.Get())
            using (o)
            {
                name = (o["Name"] as string)?.Trim() ?? name;
                cores += Convert.ToInt32(o["NumberOfCores"] ?? 0);
                logical += Convert.ToInt32(o["NumberOfLogicalProcessors"] ?? 0);
            }
        return new CpuInfo { Name = name, PhysicalCores = cores, LogicalProcessors = logical > 0 ? logical : Environment.ProcessorCount };
    }

    private static GpuInfo[] ReadGpus()
    {
        var list = new List<GpuInfo>();
        using var s = new ManagementObjectSearcher("SELECT Name, DriverVersion, DriverDate FROM Win32_VideoController");
        foreach (ManagementObject o in s.Get())
            using (o)
            {
                DateTime? date = null;
                if (o["DriverDate"] is string d && d.Length >= 8)
                {
                    try { date = ManagementDateTimeConverter.ToDateTime(d); } catch (ArgumentOutOfRangeException) { }
                }
                list.Add(new GpuInfo
                {
                    Name = (o["Name"] as string)?.Trim() ?? "Unknown",
                    DriverVersion = o["DriverVersion"] as string ?? "",
                    DriverDate = date,
                });
            }
        return list.ToArray();
    }

    private static MemoryInfo ReadMemory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return new MemoryInfo { TotalBytes = m.ullTotalPhys, AvailableBytes = m.ullAvailPhys, LoadPercent = m.dwMemoryLoad };
    }

    private DriveInfoModel[] ReadDrives()
    {
        var media = ReadMediaByLetter();
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        var list = new List<DriveInfoModel>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (!d.IsReady || d.DriveType is DriveType.CDRom or DriveType.NoRootDirectory or DriveType.Unknown) continue;
            var letter = char.ToUpperInvariant(d.Name[0]);
            var kind = d.DriveType switch
            {
                DriveType.Removable => MediaKind.Removable,
                DriveType.Network => MediaKind.Network,
                _ => media.TryGetValue(letter, out var k) ? k : MediaKind.Unknown,
            };
            list.Add(new DriveInfoModel
            {
                Name = d.Name, Format = d.DriveFormat, TotalBytes = d.TotalSize, FreeBytes = d.TotalFreeSpace,
                IsSystemDrive = string.Equals(d.Name, sysRoot, StringComparison.OrdinalIgnoreCase), Media = kind,
            });
        }
        return list.ToArray();
    }

    /// <summary>Maps drive letters to SSD/HDD/NVMe via the Storage Management CIM provider.</summary>
    private Dictionary<char, MediaKind> ReadMediaByLetter()
    {
        var result = new Dictionary<char, MediaKind>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            var diskKind = new Dictionary<string, MediaKind>();
            using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DeviceId, MediaType, BusType FROM MSFT_PhysicalDisk")))
            foreach (ManagementObject o in s.Get())
                using (o)
                {
                    var id = o["DeviceId"]?.ToString() ?? "";
                    var mediaType = Convert.ToInt32(o["MediaType"] ?? 0);
                    var bus = Convert.ToInt32(o["BusType"] ?? 0);
                    diskKind[id] = bus == 17 ? MediaKind.Nvme : mediaType switch { 3 => MediaKind.Hdd, 4 => MediaKind.Ssd, _ => MediaKind.Unknown };
                }
            using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT DriveLetter, DiskNumber FROM MSFT_Partition")))
            foreach (ManagementObject o in s.Get())
                using (o)
                {
                    var letter = Convert.ToChar(o["DriveLetter"] ?? '\0');
                    if (letter == '\0') continue;
                    if (diskKind.TryGetValue(o["DiskNumber"]?.ToString() ?? "", out var k))
                        result[char.ToUpperInvariant(letter)] = k;
                }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            _warnings.Add("Storage: drive type (SSD/HDD) could not be determined.");
        }
        return result;
    }

    private PowerInfo ReadPower()
    {
        var available = _power.Enumerate();
        var activeId = _power.GetActive();
        var active = available.FirstOrDefault(p => p.Id == activeId) ?? new PowerScheme(activeId, activeId.ToString());
        return new PowerInfo { ActiveScheme = active, AvailableSchemes = available };
    }

    private EnvironmentFlags ReadEnvironment(OsInfo os)
    {
        bool hasBattery = false, onBattery = false;
        if (GetSystemPowerStatus(out var ps))
        {
            hasBattery = ps.BatteryFlag != 128 && ps.BatteryFlag != 255;
            onBattery = hasBattery && ps.ACLineStatus == 0;
        }

        bool isVm = false, partOfDomain = false;
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Manufacturer, Model, PartOfDomain FROM Win32_ComputerSystem");
            foreach (ManagementObject o in s.Get())
                using (o)
                {
                    var text = $"{o["Manufacturer"]} {o["Model"]}";
                    isVm = LooksVirtual(text);
                    partOfDomain = o["PartOfDomain"] is bool b && b;
                }
        }
        catch (ManagementException) { _warnings.Add("Environment: virtual machine check unavailable."); }

        bool isAdmin;
        using (var id = WindowsIdentity.GetCurrent())
            isAdmin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);

        return new EnvironmentFlags
        {
            IsAdmin = isAdmin,
            HasBattery = hasBattery,
            OnBattery = onBattery,
            IsVirtualMachine = isVm,
            IsManagedDevice = partOfDomain || IsDomainJoined() || IsCloudJoined() || IsMdmEnrolled(),
            IsSupportedOs = SafetyPolicy.IsSupportedBuild(os.Build) && os.Is64Bit && !IsServer(os),
            IsSMode = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\CI\Policy", "SkuPolicyRequired") == 1,
            PowerSchemePolicyControlled =
                Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Power\PowerSettings")?.GetValue("ActivePowerScheme") is not null,
        };
    }

    internal static bool LooksVirtual(string manufacturerModel)
    {
        string[] markers = { "Virtual Machine", "VMware", "VirtualBox", "QEMU", "KVM", "Xen", "Parallels", "Bochs", "innotek" };
        return markers.Any(m => manufacturerModel.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsServer(OsInfo os) => os.ProductName.Contains("Server", StringComparison.OrdinalIgnoreCase);

    private static bool IsDomainJoined()
    {
        if (NetGetJoinInformation(null, out var buf, out var status) != 0) return false;
        NetApiBufferFree(buf);
        return status == NETSETUP_JOIN_STATUS.Domain;
    }

    private static bool IsCloudJoined()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo");
        return k is not null && k.SubKeyCount > 0;
    }

    private static bool IsMdmEnrolled()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Enrollments");
        if (root is null) return false;
        foreach (var name in root.GetSubKeyNames())
        {
            using var sub = root.OpenSubKey(name);
            if (sub?.GetValue("ProviderID") is string pid && !string.IsNullOrWhiteSpace(pid) &&
                sub.GetValue("UPN") is string upn && !string.IsNullOrWhiteSpace(upn))
                return true;
        }
        return false;
    }

    private static int? ReadDword(RegistryKey hive, string path, string name)
    {
        using var k = hive.OpenSubKey(path);
        return k?.GetValue(name) is int i ? i : null;
    }

    private static StartupItem[] ReadStartup()
    {
        var items = new List<StartupItem>();
        void FromRun(RegistryKey hive, string path, string approvedPath, StartupScope scope)
        {
            using var key = hive.OpenSubKey(path);
            if (key is null) return;
            using var approved = hive.OpenSubKey(approvedPath);
            foreach (var name in key.GetValueNames())
            {
                if (string.IsNullOrEmpty(name)) continue;
                // StartupApproved: first byte 0x02/0x06 = enabled, 0x03/0x07 = disabled by the user.
                if (approved?.GetValue(name) is byte[] b && b.Length > 0 && (b[0] & 0x01) == 1) continue;
                items.Add(new StartupItem(name, key.GetValue(name)?.ToString() ?? "", scope));
            }
        }
        const string approvedRun = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        FromRun(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", approvedRun, StartupScope.CurrentUser);
        FromRun(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", approvedRun, StartupScope.AllUsers);
        FromRun(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", StartupScope.AllUsers);

        foreach (var folder in new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup })
        {
            var dir = Environment.GetFolderPath(folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                items.Add(new StartupItem(Path.GetFileNameWithoutExtension(f), f, StartupScope.StartupFolder));
            }
        }
        return items.ToArray();
    }

    private static ServiceSummary ReadServices()
    {
        var all = ServiceController.GetServices();
        try
        {
            int running = 0, auto = 0, disabled = 0;
            foreach (var s in all)
            {
                try
                {
                    if (s.Status == ServiceControllerStatus.Running) running++;
                    if (s.StartType == ServiceStartMode.Automatic) auto++;
                    else if (s.StartType == ServiceStartMode.Disabled) disabled++;
                }
                catch (InvalidOperationException) { /* access denied for some services as standard user */ }
            }
            return new ServiceSummary { Total = all.Length, Running = running, Automatic = auto, Disabled = disabled };
        }
        finally { foreach (var s in all) s.Dispose(); }
    }

    private static int CountProcesses()
    {
        var procs = Process.GetProcesses();
        foreach (var p in procs) p.Dispose();
        return procs.Length;
    }
}
