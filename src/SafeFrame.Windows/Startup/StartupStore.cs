using Microsoft.Win32;
using SafeFrame.Core.Changes;
using SafeFrame.Core.Privileged;
using SafeFrame.Core.Startup;

namespace SafeFrame.Windows.Startup;

public interface IStartupStore
{
    IReadOnlyList<StartupEntry> List();
    /// <summary>True if the Run value / Startup-folder file exists (approval values for missing items are never written).</summary>
    bool Exists(StartupLocation location, string name);
    string ReadApproval(StartupLocation location, string name);
    /// <summary>Writes a per-user approval (HKCU). All-users locations must go through the broker.</summary>
    void WriteUserApproval(StartupLocation location, string name, string raw);
}

/// <summary>Reads Run keys, Startup folders and Explorer\StartupApproved. Writes only HKCU approvals.</summary>
public sealed class RegistryStartupStore : IStartupStore
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32Path = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    public static (RegistryKey Hive, string Path) ApprovalKey(StartupLocation loc) => loc switch
    {
        StartupLocation.CurrentUserRun => (Registry.CurrentUser, Approved + "Run"),
        StartupLocation.CurrentUserStartupFolder => (Registry.CurrentUser, Approved + "StartupFolder"),
        StartupLocation.LocalMachineRun => (Registry.LocalMachine, Approved + "Run"),
        StartupLocation.LocalMachineRun32 => (Registry.LocalMachine, Approved + "Run32"),
        StartupLocation.CommonStartupFolder => (Registry.LocalMachine, Approved + "StartupFolder"),
        _ => throw new ArgumentOutOfRangeException(nameof(loc)),
    };

    public IReadOnlyList<StartupEntry> List()
    {
        var list = new List<StartupEntry>();
        AddRun(list, Registry.CurrentUser, RunPath, StartupLocation.CurrentUserRun);
        AddRun(list, Registry.LocalMachine, RunPath, StartupLocation.LocalMachineRun);
        AddRun(list, Registry.LocalMachine, Run32Path, StartupLocation.LocalMachineRun32);
        AddFolder(list, Environment.SpecialFolder.Startup, StartupLocation.CurrentUserStartupFolder);
        AddFolder(list, Environment.SpecialFolder.CommonStartup, StartupLocation.CommonStartupFolder);
        return list.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public bool Exists(StartupLocation location, string name)
    {
        if (!StartupApproval.IsValidName(name)) return false;
        return location switch
        {
            StartupLocation.CurrentUserRun => RunHas(Registry.CurrentUser, RunPath, name),
            StartupLocation.LocalMachineRun => RunHas(Registry.LocalMachine, RunPath, name),
            StartupLocation.LocalMachineRun32 => RunHas(Registry.LocalMachine, Run32Path, name),
            StartupLocation.CurrentUserStartupFolder => File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), name)),
            StartupLocation.CommonStartupFolder => File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), name)),
            _ => false,
        };
    }

    public string ReadApproval(StartupLocation location, string name)
    {
        var (hive, path) = ApprovalKey(location);
        using var k = hive.OpenSubKey(path);
        return StartupApproval.FromBytes(k?.GetValue(name) as byte[]);
    }

    public void WriteUserApproval(StartupLocation location, string name, string raw)
    {
        if (location is not (StartupLocation.CurrentUserRun or StartupLocation.CurrentUserStartupFolder))
            throw new InvalidOperationException("All-users startup entries require the elevated helper.");
        WriteApproval(location, name, raw);
    }

    /// <summary>Shared by the per-user path and the broker. Callers validate first.</summary>
    public static void WriteApproval(StartupLocation location, string name, string raw)
    {
        if (!StartupApproval.IsValidName(name) || !StartupApproval.IsValidRaw(raw)) throw new ArgumentException("Invalid startup approval.");
        var (hive, path) = ApprovalKey(location);
        if (raw == StartupApproval.Absent)
        {
            using var k = hive.OpenSubKey(path, writable: true);
            k?.DeleteValue(name, throwOnMissingValue: false);
        }
        else
        {
            using var k = hive.CreateSubKey(path, writable: true);
            k.SetValue(name, StartupApproval.ToBytes(raw), RegistryValueKind.Binary);
        }
    }

    private void AddRun(List<StartupEntry> list, RegistryKey hive, string path, StartupLocation loc)
    {
        using var k = hive.OpenSubKey(path);
        if (k is null) return;
        foreach (var name in k.GetValueNames())
        {
            if (!StartupApproval.IsValidName(name)) continue;
            list.Add(new StartupEntry { Location = loc, Name = name, Command = k.GetValue(name)?.ToString() ?? "", ApprovalRaw = ReadApproval(loc, name) });
        }
    }

    private void AddFolder(List<StartupEntry> list, Environment.SpecialFolder folder, StartupLocation loc)
    {
        var dir = Environment.GetFolderPath(folder);
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir))
        {
            var name = Path.GetFileName(f);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || !StartupApproval.IsValidName(name)) continue;
            list.Add(new StartupEntry { Location = loc, Name = name, Command = f, ApprovalRaw = ReadApproval(loc, name) });
        }
    }

    private static bool RunHas(RegistryKey hive, string path, string name)
    {
        using var k = hive.OpenSubKey(path);
        return k?.GetValue(name) is not null;
    }
}

/// <summary>StartupApproved change: per-user entries written directly, all-users entries via the broker.</summary>
public sealed class StartupApprovalHandler : IChangeHandler
{
    private readonly IStartupStore _store;
    private readonly Func<IPrivilegedBroker> _broker;

    public StartupApprovalHandler(IStartupStore store, Func<IPrivilegedBroker> broker)
    {
        _store = store;
        _broker = broker;
    }

    public string Kind => ChangeKinds.StartupApproval;

    public string ReadCurrent(string target)
    {
        if (!StartupApproval.TryParseTarget(target, out var loc, out var name)) throw new ArgumentException("Invalid startup target.");
        return _store.ReadApproval(loc, name);
    }

    public string Describe(string target, string value) => StartupApproval.IsEnabled(value) ? "On" : "Off";

    public bool IsAllowed(string target, string value, out string reason)
    {
        if (!StartupApproval.TryParseTarget(target, out var loc, out var name)) { reason = "Invalid startup target."; return false; }
        if (!StartupApproval.IsValidRaw(value)) { reason = "Invalid startup setting."; return false; }
        if (value != StartupApproval.Absent && !_store.Exists(loc, name)) { reason = "That startup entry no longer exists."; return false; }
        if (!StartupApproval.IsEnabled(value))
        {
            var entry = new StartupEntry { Location = loc, Name = name, Command = "", ApprovalRaw = value };
            var full = _store.List().FirstOrDefault(e => e.Location == loc && e.Name == name) ?? entry;
            if (StartupClassifier.Classify(full).Risk == StartupRisk.Locked) { reason = "Security or anti-cheat startup items are never turned off."; return false; }
        }
        reason = "ok";
        return true;
    }

    public void Apply(string target, string value)
    {
        if (!IsAllowed(target, value, out var why)) throw new InvalidOperationException(why);
        StartupApproval.TryParseTarget(target, out var loc, out var name);
        if (loc is StartupLocation.CurrentUserRun or StartupLocation.CurrentUserStartupFolder)
            _store.WriteUserApproval(loc, name, value);
        else
            _broker().SetStartupApproval(loc, name, value);
    }
}
