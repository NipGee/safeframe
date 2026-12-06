using SafeFrame.Core.Changes;
using SafeFrame.Core.Recommendations;

namespace SafeFrame.Core.Startup;

/// <summary>Where a startup entry lives. The *LocalMachine* ones need administrator approval to change.</summary>
public enum StartupLocation { CurrentUserRun, CurrentUserStartupFolder, LocalMachineRun, LocalMachineRun32, CommonStartupFolder }

public sealed record StartupEntry
{
    public required StartupLocation Location { get; init; }
    /// <summary>Run value name, or file name (with extension) for Startup-folder items.</summary>
    public required string Name { get; init; }
    public required string Command { get; init; }
    /// <summary>Exact StartupApproved value: "absent" or 24 hex chars.</summary>
    public required string ApprovalRaw { get; init; }
    public bool Enabled => StartupApproval.IsEnabled(ApprovalRaw);
    public bool NeedsAdmin => Location is StartupLocation.LocalMachineRun or StartupLocation.LocalMachineRun32 or StartupLocation.CommonStartupFolder;
    public string Target => StartupApproval.FormatTarget(Location, Name);
}

/// <summary>
/// Windows' own enable/disable mechanism for startup apps (the one used by Task Manager and
/// Settings › Apps › Startup): a 12-byte value under Explorer\StartupApproved. Byte 0 = 0x02/0x06
/// enabled, 0x03/0x07 disabled; bytes 4–11 = FILETIME of the change. SafeFrame stores and restores
/// the exact original bytes, or deletes the value if there was none.
/// </summary>
public static class StartupApproval
{
    public const string Absent = "absent";

    public static bool IsValidRaw(string raw)
    {
        if (raw == Absent) return true;
        if (raw.Length != 24 || !raw.All(Uri.IsHexDigit)) return false;
        // Windows/Task Manager write 02/06 (on) and 03/07 (off); some apps write 00/01. Any of
        // these must be storable so the original can be restored byte-for-byte. Low bit = off.
        var first = Convert.ToByte(raw[..2], 16);
        return first <= 0x07;
    }

    public static bool IsEnabled(string raw) =>
        raw == Absent || !IsValidRaw(raw) || (Convert.ToByte(raw[..2], 16) & 0x01) == 0;

    public static string Disabled(DateTime utcNow)
    {
        var bytes = new byte[12];
        bytes[0] = 0x03;
        BitConverter.GetBytes(utcNow.ToFileTimeUtc()).CopyTo(bytes, 4);
        return Convert.ToHexString(bytes);
    }

    public static string Enabled() => "020000000000000000000000";

    public static string FromBytes(byte[]? bytes) =>
        bytes is { Length: 12 } ? Convert.ToHexString(bytes) : Absent;

    public static byte[] ToBytes(string raw) => Convert.FromHexString(raw);

    public static string FormatTarget(StartupLocation loc, string name) => $"{loc}|{name}";

    public static bool TryParseTarget(string target, out StartupLocation loc, out string name)
    {
        loc = default; name = "";
        var i = target.IndexOf('|');
        if (i <= 0 || !Enum.TryParse(target[..i], out loc) || !Enum.IsDefined(loc)) return false;
        name = target[(i + 1)..];
        return IsValidName(name);
    }

    public static bool IsValidName(string name) =>
        name.Length is > 0 and <= 260 && !name.Any(char.IsControl) && !name.Contains('|') &&
        !name.Contains('\\') && !name.Contains('/');
}

public enum StartupRisk { Locked, Medium, Low }

public sealed record StartupClassification(StartupRisk Risk, string Note);

public static class StartupClassifier
{
    private static readonly string[] Security =
    {
        "securityhealth", "windows defender", "msmpeng", "defender", "antivirus", "avast", "avg", "norton", "mcafee",
        "kaspersky", "bitdefender", "eset", "malwarebytes", "sophos", "trend micro", "webroot", "crowdstrike", "sentinel",
        "easyanticheat", "battleye", "vanguard", "vgtray", "faceit",
    };
    private static readonly string[] Hardware =
    {
        "realtek", "rtkaud", "synaptics", "elan", "wacom", "logitech", "razer", "corsair", "steelseries", "nahimic",
        "igfx", "nvidia", "amd", "radeon", "intel", "dolby", "waves", "maxxaudio", "touchpad", "bluetooth", "hotkey",
        "asus", "armoury", "msi", "lenovo", "dell", "hp ", "alienware", "acer",
    };
    private static readonly string[] SyncOrComms = { "onedrive", "dropbox", "google drive", "icloud", "teams", "outlook" };

    public static StartupClassification Classify(StartupEntry e)
    {
        // Match on the entry name and the program's file name only. Folder names and arguments
        // cause false hits (e.g. "ProgramData" contains "amd", "OneDrive\Desktop\Tool.exe").
        var text = (e.Name + " " + ExecutableName(e.Command)).ToLowerInvariant();
        var tokens = text.Split(Separators, StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        bool Hit(string k) => k.Length <= 4 ? tokens.Contains(k.Trim()) : text.Contains(k);
        if (Security.Any(Hit))
            return new(StartupRisk.Locked, "Security or anti-cheat software. SafeFrame never turns this off.");
        if (Hardware.Any(Hit))
            return new(StartupRisk.Medium, "Looks like a hardware utility (audio, touchpad, keyboard, graphics or laptop controls). Turning it off can disable hotkeys, audio effects or device features.");
        if (SyncOrComms.Any(Hit))
            return new(StartupRisk.Medium, "File sync or communication app. If it doesn't start, files may not sync and you may miss messages until you open it.");
        return new(StartupRisk.Low, "The app won't open automatically at sign-in. You can still start it yourself any time.");
    }

    private static readonly char[] Separators = { ' ', '.', '_', '-', '(', ')', '[', ']', ',' };

    /// <summary>File name without extension of the program a Run command or shortcut starts.</summary>
    public static string ExecutableName(string command)
    {
        var c = command.Trim();
        string path;
        if (c.StartsWith('"'))
        {
            var end = c.IndexOf('"', 1);
            path = end > 0 ? c[1..end] : c.Trim('"');
        }
        else
        {
            var exe = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            path = exe > 0 ? c[..(exe + 4)] : c; // Startup-folder items: the whole value is the file path
        }
        var slash = path.LastIndexOfAny(new[] { '\\', '/' });
        var file = slash >= 0 ? path[(slash + 1)..] : path;
        var dot = file.LastIndexOf('.');
        return dot > 0 ? file[..dot] : file;
    }

    public static Recommendation? Plan(StartupEntry e, bool enable, DateTime utcNow)
    {
        if (e.Enabled == enable) return null;
        var c = Classify(e);
        if (!enable && c.Risk == StartupRisk.Locked) return null;
        var newRaw = enable ? StartupApproval.Enabled() : StartupApproval.Disabled(utcNow);
        return new Recommendation
        {
            Id = "startup:" + e.Target,
            Title = $"{(enable ? "Turn on" : "Turn off")} \"{e.Name}\" at startup",
            Category = RecommendationCategory.Startup,
            EstimatedImpact = ImpactLevel.Low,
            Risk = !enable ? (c.Risk == StartupRisk.Medium ? RiskLevel.Medium : RiskLevel.Low) : RiskLevel.Low,
            Explanation = enable
                ? "The app will start automatically again when you sign in."
                : "Fewer programs at sign-in means a faster start and less background activity. " + c.Note,
            AffectedAreas = enable ? "The app uses memory and CPU in the background after sign-in." : c.Note,
            ReversalMethod = "Undo in History restores the exact previous setting. You can also toggle it in Settings › Apps › Startup or Task Manager." +
                             (e.NeedsAdmin ? " This entry applies to all users, so administrator approval is needed." : ""),
            TechnicalDetail = $"StartupApproved value for {e.Location}\\{e.Name}. The program and its Run entry are not deleted.",
            ProposedChanges = new[]
            {
                new ProposedChange
                {
                    Kind = ChangeKinds.StartupApproval, Target = e.Target, DisplayName = e.Name + " at startup",
                    CurrentValue = e.ApprovalRaw, CurrentDisplay = e.Enabled ? "On" : "Off",
                    NewValue = newRaw, NewDisplay = enable ? "On" : "Off",
                },
            },
        };
    }
}
