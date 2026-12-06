namespace SafeFrame.Core.Services;

/// <summary>
/// Conservative service classification. Only services on the allowlist can ever be changed; the
/// denylist exists so the UI can explain *why* a service is locked. Everything else is "Unknown —
/// leave as is". The broker re-runs this same classification before every privileged write.
/// </summary>
public static class ServiceCatalog
{
    private sealed record Entry(
        string Purpose, string Impact, ServiceRisk Risk, ServiceStartType Suggested,
        ServiceStartType[] Allowed, ServiceCondition Condition = ServiceCondition.None);

    private static readonly ServiceStartType[] NoDisable =
        { ServiceStartType.Automatic, ServiceStartType.AutomaticDelayed, ServiceStartType.Manual };
    private static readonly ServiceStartType[] All =
        { ServiceStartType.Automatic, ServiceStartType.AutomaticDelayed, ServiceStartType.Manual, ServiceStartType.Disabled };

    /// <summary>Curated, reversible, documented services. Suggestions prefer Manual over Disabled.</summary>
    private static readonly Dictionary<string, Entry> Allow = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SysMain"] = new("Preloads frequently used apps into memory (formerly Superfetch).",
            "Apps may start slightly slower the first time. On fast SSDs with plenty of memory the difference is usually small; on hard disks keep it on.",
            ServiceRisk.Medium, ServiceStartType.Manual, NoDisable, ServiceCondition.SsdAndAtLeast16GB),
        ["DiagTrack"] = new("Connected User Experiences and Telemetry: sends diagnostic data to Microsoft.",
            "Diagnostic data uploads are reduced. Some Windows Insider and feedback features may not work.",
            ServiceRisk.Medium, ServiceStartType.Manual, All),
        ["WSearch"] = new("Windows Search indexing: makes Start menu, Explorer and Outlook search fast.",
            "Delayed start keeps search working but lets it start after sign-in. Setting Manual makes searches slow and Outlook search may break.",
            ServiceRisk.Medium, ServiceStartType.AutomaticDelayed, NoDisable),
        ["MapsBroker"] = new("Downloaded Maps Manager: updates offline maps for the Maps app.",
            "Offline maps in the Maps app update only when it's opened.",
            ServiceRisk.Low, ServiceStartType.Manual, NoDisable),
        ["Fax"] = new("Sends and receives faxes using a fax modem.",
            "Fax sending/receiving stops working.",
            ServiceRisk.Low, ServiceStartType.Manual, All),
        ["RetailDemo"] = new("Retail Demo mode for computers in shops.",
            "Retail demo mode can't be used.",
            ServiceRisk.Low, ServiceStartType.Disabled, All),
        ["WMPNetworkSvc"] = new("Windows Media Player network sharing.",
            "Media sharing from Windows Media Player to other devices stops.",
            ServiceRisk.Low, ServiceStartType.Manual, All),
        ["RemoteRegistry"] = new("Lets other computers edit this PC's registry over the network.",
            "Remote administration tools that edit the registry stop working. Most home PCs don't use this.",
            ServiceRisk.Low, ServiceStartType.Disabled, All),
        ["Spooler"] = new("Print Spooler: required for printing and for 'Print to PDF'.",
            "All printing — including Microsoft Print to PDF — stops working.",
            ServiceRisk.Medium, ServiceStartType.Automatic, All),
        ["PhoneSvc"] = new("Telephony state for phone-related apps.",
            "Phone Link calling features may not work.",
            ServiceRisk.Low, ServiceStartType.Manual, NoDisable),
    };

    private static readonly HashSet<string> DenyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Security
        "WinDefend", "WdNisSvc", "WdNisDrv", "WdFilter", "WdBoot", "Sense", "SecurityHealthService", "wscsvc", "mpssvc",
        "BFE", "SgrmBroker", "SamSs", "KeyIso", "VaultSvc", "Netlogon", "NgcSvc", "NgcCtnrSvc", "CryptSvc", "EFS",
        "BDESVC", "TPM", "TBS", "webthreatdefsvc", "webthreatdefusersvc", "MDCoreSvc", "AppIDSvc", "SCardSvr",
        // Updates & servicing
        "wuauserv", "UsoSvc", "BITS", "TrustedInstaller", "DoSvc", "WaaSMedicSvc", "InstallService", "msiserver", "uhssvc",
        // Core
        "RpcSs", "RpcEptMapper", "DcomLaunch", "PlugPlay", "Power", "ProfSvc", "Schedule", "EventLog", "Winmgmt",
        "SystemEventsBroker", "BrokerInfrastructure", "StateRepository", "CoreMessagingRegistrar", "LSM", "gpsvc",
        "UserManager", "Themes", "FontCache", "ShellHWDetection", "AppXSvc", "ClipSVC", "TimeBrokerSvc", "camsvc",
        "TokenBroker", "DeviceInstall", "DsmSvc", "EventSystem", "SENS", "sppsvc", "W32Time", "TextInputManagementService",
        // Networking
        "Dhcp", "Dnscache", "NlaSvc", "nsi", "netprofm", "WlanSvc", "Wcmsvc", "WinHttpAutoProxySvc", "iphlpsvc",
        "LanmanWorkstation", "LanmanServer", "Netman", "NcbService", "dot3svc", "WwanSvc", "mpsdrv", "RasMan",
        // Audio / input / display / devices
        "Audiosrv", "AudioEndpointBuilder", "hidserv", "TabletInputService", "DispBrokerDesktopSvc", "DisplayEnhancementService",
        "GraphicsPerfSvc", "bthserv", "BthAvctpSvc", "BTAGService", "DeviceAssociationService", "WiaRpc", "stisvc", "FrameServer",
        // Storage / backup / recovery
        "StorSvc", "VSS", "swprv", "vds", "SDRSVC", "wbengine", "defragsvc", "smphost", "TrkWks",
        // Accessibility
        "AssignedAccessManagerSvc",
        // Gaming services games depend on
        "XblAuthManager", "XblGameSave", "XboxNetApiSvc", "XboxGipSvc", "GamingServices", "GamingServicesNet",
        // Anti-cheat
        "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "vgc", "vgk", "FACEIT", "FACEITService", "PnkBstrA", "PnkBstrB",
        "EAAntiCheatService", "ACE-BASE", "AntiCheatExpert",
    };

    /// <summary>Keywords in name/display name that lock a service even if not listed above.</summary>
    private static readonly string[] DenyKeywords =
    {
        "defender", "security", "firewall", "antivirus", "anti-virus", "malware", "update", "crypt", "credential",
        "authentication", "biometric", "audio", "bluetooth", "network", "wireless", "wi-fi", "wlan", "dhcp", "dns",
        "input", "touch", "keyboard", "mouse", "pen ", "display", "graphics", "nvidia", "radeon", " amd ", "intel(r)",
        "realtek", "storage", "disk", "volume", "backup", "restore", "recovery", "accessibility", "narrator", "magnifier",
        "anticheat", "anti-cheat", "easyanticheat", "battleye", "vanguard", "punkbuster", "faceit", "xbox", "gaming",
        "vpn", "encryption", "bitlocker", "tpm", "smart card", "license", "activation",
    };

    public static ServiceClassification Classify(ServiceInfo s)
    {
        if (s.Kind is ServiceKind.KernelDriver or ServiceKind.FileSystemDriver || s.StartType is ServiceStartType.Boot or ServiceStartType.System)
            return Locked("Device driver loaded by Windows.", "Drivers are never changed by SafeFrame.");
        if (s.Kind == ServiceKind.PerUserService || IsPerUserInstance(s.Name))
            return Locked("Per-user service created by Windows for your account.", "Per-user services are managed by Windows and never changed by SafeFrame.");

        if (Allow.TryGetValue(s.Name, out var e))
        {
            return new ServiceClassification
            {
                Risk = e.Risk,
                Purpose = e.Purpose,
                Impact = e.Impact,
                SuggestedTarget = e.Suggested,
                AllowedTargets = new HashSet<ServiceStartType>(e.Allowed),
                Condition = e.Condition,
                Recommendation = e.Suggested == s.StartType
                    ? "Already set to SafeFrame's suggestion."
                    : $"Optional: {ServiceText.Pretty(e.Suggested)}." + (e.Condition == ServiceCondition.SsdAndAtLeast16GB ? " Only suggested on SSD systems with 16 GB+ memory." : ""),
            };
        }

        if (DenyNames.Contains(s.Name))
            return Locked(Describe(s), "Required by Windows, security, hardware, updates or games. SafeFrame never changes it.");
        var text = " " + s.Name + " " + s.DisplayName + " ";
        if (DenyKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return Locked(Describe(s), "Looks related to security, updates, networking, hardware, accessibility or anti-cheat. SafeFrame never changes it.");

        return new ServiceClassification
        {
            Risk = ServiceRisk.Unknown,
            Purpose = Describe(s),
            Recommendation = "Leave as is. SafeFrame doesn't change services it doesn't know — some start on demand or are needed indirectly.",
        };
    }

    /// <summary>Names of services SafeFrame can ever change (for the broker's allowlist and docs).</summary>
    public static IReadOnlyCollection<string> AllowlistedNames => Allow.Keys;

    /// <summary>Per-user instances look like "CDPUserSvc_4a1b2" (template name + '_' + LUID hex).</summary>
    internal static bool IsPerUserInstance(string name)
    {
        var i = name.LastIndexOf('_');
        if (i <= 0 || i >= name.Length - 4) return false;
        var suffix = name[(i + 1)..];
        return suffix.All(Uri.IsHexDigit) && suffix.Length is >= 4 and <= 8;
    }

    private static string Describe(ServiceInfo s) =>
        string.IsNullOrWhiteSpace(s.Description) ? (string.IsNullOrWhiteSpace(s.DisplayName) ? s.Name : s.DisplayName) : s.Description;

    private static ServiceClassification Locked(string purpose, string why) => new()
    {
        Risk = ServiceRisk.Locked, Purpose = purpose, Recommendation = why,
    };
}
