using SafeFrame.Core.Changes;
using SafeFrame.Core.Privileged;
using SafeFrame.Core.Recommendations;
using SafeFrame.Core.Services;
using SafeFrame.Core.Startup;
using Xunit;

namespace SafeFrame.Core.Tests;

public class ServiceCatalogTests
{
    private static ServiceInfo Svc(string name, ServiceStartType start = ServiceStartType.Automatic, ServiceKind kind = ServiceKind.Win32OwnProcess,
        string display = "", ServiceRunState state = ServiceRunState.Running, string[]? dependents = null, bool triggers = false) => new()
    {
        Name = name, DisplayName = display, StartType = start, Kind = kind, State = state,
        Dependents = dependents ?? Array.Empty<string>(), HasTriggers = triggers,
    };

    [Theory]
    [InlineData("WinDefend")]
    [InlineData("wuauserv")]
    [InlineData("mpssvc")]
    [InlineData("BFE")]
    [InlineData("Audiosrv")]
    [InlineData("EasyAntiCheat")]
    [InlineData("vgc")]
    [InlineData("TrustedInstaller")]
    [InlineData("VSS")]
    public void Security_update_and_anticheat_services_are_locked(string name)
    {
        var c = ServiceCatalog.Classify(Svc(name));
        Assert.Equal(ServiceRisk.Locked, c.Risk);
        Assert.False(c.IsChangeable);
    }

    [Theory]
    [InlineData("SomeVendor Security Agent")]
    [InlineData("Contoso Update Helper")]
    [InlineData("Fabrikam Bluetooth Support")]
    public void Keyword_matches_lock_unknown_services(string display)
    {
        Assert.Equal(ServiceRisk.Locked, ServiceCatalog.Classify(Svc("ContosoSvc", display: display)).Risk);
    }

    [Fact]
    public void Unknown_services_are_never_changeable()
    {
        var c = ServiceCatalog.Classify(Svc("ContosoWidgetSvc", display: "Contoso Widget"));
        Assert.Equal(ServiceRisk.Unknown, c.Risk);
        Assert.False(c.IsChangeable);
    }

    [Fact]
    public void Drivers_and_per_user_services_are_locked_even_if_named_like_allowlisted()
    {
        Assert.False(ServiceCatalog.Classify(Svc("Fax", kind: ServiceKind.KernelDriver)).IsChangeable);
        Assert.False(ServiceCatalog.Classify(Svc("Fax", start: ServiceStartType.Boot)).IsChangeable);
        Assert.False(ServiceCatalog.Classify(Svc("CDPUserSvc_4a1b2c")).IsChangeable);
        Assert.False(ServiceCatalog.Classify(Svc("Fax", kind: ServiceKind.PerUserService)).IsChangeable);
    }

    [Fact]
    public void SysMain_and_WSearch_can_never_be_disabled()
    {
        Assert.DoesNotContain(ServiceStartType.Disabled, ServiceCatalog.Classify(Svc("SysMain")).AllowedTargets);
        Assert.DoesNotContain(ServiceStartType.Disabled, ServiceCatalog.Classify(Svc("WSearch")).AllowedTargets);
    }

    [Fact]
    public void Allowlist_never_contains_denied_or_security_services()
    {
        foreach (var name in ServiceCatalog.AllowlistedNames)
        {
            Assert.DoesNotContain("defend", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("update", name, StringComparison.OrdinalIgnoreCase);
            Assert.True(ServiceCatalog.Classify(Svc(name)).IsChangeable, name);
        }
    }
}

public class ServicePlannerTests
{
    private static readonly ServiceContext FastPc = new(SystemDriveIsSsd: true, RamGiB: 32);

    private static ServiceInfo Svc(string name, ServiceStartType start = ServiceStartType.Automatic, string[]? dependents = null, bool triggers = false) => new()
    {
        Name = name, DisplayName = name, StartType = start, Kind = ServiceKind.Win32OwnProcess, State = ServiceRunState.Running,
        Dependents = dependents ?? Array.Empty<string>(), HasTriggers = triggers,
    };

    [Fact]
    public void Plan_produces_a_single_reversible_change()
    {
        var s = Svc("Fax");
        var p = ServicePlanner.Plan(s, ServiceStartType.Manual, new[] { s }, FastPc);
        Assert.True(p.Allowed);
        var c = Assert.Single(p.Recommendation!.ProposedChanges);
        Assert.Equal(ChangeKinds.ServiceStartType, c.Kind);
        Assert.Equal("Fax", c.Target);
        Assert.Equal("Automatic", c.CurrentValue);
        Assert.Equal("Manual", c.NewValue);
        Assert.False(c.IsTemporary);
    }

    [Fact]
    public void Locked_and_unknown_services_are_blocked()
    {
        var d = Svc("WinDefend");
        Assert.False(ServicePlanner.Plan(d, ServiceStartType.Manual, new[] { d }, FastPc).Allowed);
        var u = Svc("ContosoWidgetSvc");
        Assert.False(ServicePlanner.Plan(u, ServiceStartType.Manual, new[] { u }, FastPc).Allowed);
    }

    [Fact]
    public void Disallowed_target_is_blocked()
    {
        var s = Svc("SysMain");
        Assert.False(ServicePlanner.Plan(s, ServiceStartType.Disabled, new[] { s }, FastPc).Allowed);
    }

    [Fact]
    public void Same_or_unknown_current_type_is_blocked()
    {
        var s = Svc("Fax", ServiceStartType.Manual);
        Assert.False(ServicePlanner.Plan(s, ServiceStartType.Manual, new[] { s }, FastPc).Allowed);
        var u = Svc("Fax", ServiceStartType.Unknown);
        Assert.False(ServicePlanner.Plan(u, ServiceStartType.Manual, new[] { u }, FastPc).Allowed);
    }

    [Fact]
    public void Running_or_automatic_dependent_blocks_manual_and_disabled()
    {
        var spooler = Svc("Spooler", dependents: new[] { "PrintNotify" });
        var dep = Svc("PrintNotify", ServiceStartType.Manual) with { State = ServiceRunState.Running };
        Assert.False(ServicePlanner.Plan(spooler, ServiceStartType.Manual, new[] { spooler, dep }, FastPc).Allowed);
        var stoppedManual = dep with { State = ServiceRunState.Stopped };
        Assert.True(ServicePlanner.Plan(spooler, ServiceStartType.Manual, new[] { spooler, stoppedManual }, FastPc).Allowed);
    }

    [Fact]
    public void SysMain_condition_requires_ssd_and_16GB_unless_broker()
    {
        var s = Svc("SysMain");
        Assert.False(ServicePlanner.Plan(s, ServiceStartType.Manual, new[] { s }, new ServiceContext(false, 32)).Allowed);
        Assert.False(ServicePlanner.Plan(s, ServiceStartType.Manual, new[] { s }, new ServiceContext(true, 8)).Allowed);
        Assert.False(ServicePlanner.Plan(s, ServiceStartType.Manual, new[] { s }, null).Allowed);
        Assert.True(ServicePlanner.Plan(s, ServiceStartType.Manual, new[] { s }, FastPc).Allowed);
        Assert.True(ServicePlanner.Plan(s, ServiceStartType.Manual, new[] { s }, null, enforceConditions: false).Allowed);
    }

    [Fact]
    public void Disabled_and_triggered_services_are_medium_risk()
    {
        var fax = Svc("Fax");
        Assert.Equal(RiskLevel.Low, ServicePlanner.Plan(fax, ServiceStartType.Manual, new[] { fax }, FastPc).Recommendation!.Risk);
        Assert.Equal(RiskLevel.Medium, ServicePlanner.Plan(fax, ServiceStartType.Disabled, new[] { fax }, FastPc).Recommendation!.Risk);
        var trig = Svc("Fax", triggers: true);
        Assert.Equal(RiskLevel.Medium, ServicePlanner.Plan(trig, ServiceStartType.Manual, new[] { trig }, FastPc).Recommendation!.Risk);
    }
}

public class StartupApprovalTests
{
    [Theory]
    [InlineData("absent", true)]
    [InlineData("020000000000000000000000", true)]
    [InlineData("060000000000000000000000", true)]
    [InlineData("030000000000000000000000", true)]
    [InlineData("070000000000000000000000", true)]
    [InlineData("0100000021F8D0CC9E74DD01", true)] // seen in the wild (third-party app)
    [InlineData("080000000000000000000000", false)]
    [InlineData("FF0000000000000000000000", false)]
    [InlineData("0200000000000000000000", false)]
    [InlineData("02000000000000000000000Z", false)]
    [InlineData("", false)]
    public void Raw_validation(string raw, bool valid) => Assert.Equal(valid, StartupApproval.IsValidRaw(raw));

    [Fact]
    public void Enabled_and_disabled_detection()
    {
        Assert.True(StartupApproval.IsEnabled(StartupApproval.Absent));
        Assert.True(StartupApproval.IsEnabled(StartupApproval.Enabled()));
        var off = StartupApproval.Disabled(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.False(StartupApproval.IsEnabled(off));
        Assert.True(StartupApproval.IsValidRaw(off));
        Assert.Equal(off, StartupApproval.FromBytes(StartupApproval.ToBytes(off)));
        Assert.False(StartupApproval.IsEnabled("0100000021F8D0CC9E74DD01"));
    }

    [Fact]
    public void Wrong_length_bytes_read_as_absent() => Assert.Equal(StartupApproval.Absent, StartupApproval.FromBytes(new byte[5]));

    [Theory]
    [InlineData("CurrentUserRun|OneDrive", true)]
    [InlineData("LocalMachineRun|Contoso Agent", true)]
    [InlineData("Nope|x", false)]
    [InlineData("CurrentUserRun|", false)]
    [InlineData("CurrentUserRun|..\\evil", false)]
    [InlineData("42|x", false)]
    public void Target_parsing(string target, bool ok) => Assert.Equal(ok, StartupApproval.TryParseTarget(target, out _, out _));

    [Fact]
    public void Target_roundtrip()
    {
        var t = StartupApproval.FormatTarget(StartupLocation.CommonStartupFolder, "Tool.lnk");
        Assert.True(StartupApproval.TryParseTarget(t, out var loc, out var name));
        Assert.Equal(StartupLocation.CommonStartupFolder, loc);
        Assert.Equal("Tool.lnk", name);
    }
}

public class StartupClassifierTests
{
    private static StartupEntry Entry(string name, string cmd = "C:\\x.exe", string raw = "absent", StartupLocation loc = StartupLocation.CurrentUserRun) =>
        new() { Location = loc, Name = name, Command = cmd, ApprovalRaw = raw };

    [Theory]
    [InlineData("SecurityHealth")]
    [InlineData("EasyAntiCheat")]
    [InlineData("Malwarebytes Tray")]
    public void Security_items_are_locked_and_cannot_be_planned_off(string name)
    {
        var e = Entry(name);
        Assert.Equal(StartupRisk.Locked, StartupClassifier.Classify(e).Risk);
        Assert.Null(StartupClassifier.Plan(e, enable: false, DateTime.UtcNow));
    }

    [Fact]
    public void Hardware_and_sync_items_are_medium()
    {
        Assert.Equal(StartupRisk.Medium, StartupClassifier.Classify(Entry("RtkAudUService")).Risk);
        Assert.Equal(StartupRisk.Medium, StartupClassifier.Classify(Entry("OneDrive")).Risk);
        Assert.Equal(RiskLevel.Medium, StartupClassifier.Plan(Entry("OneDrive"), false, DateTime.UtcNow)!.Risk);
    }

    [Theory] // folder names and arguments must not drive classification
    [InlineData("Discord", "\"C:\\ProgramData\\user\\Discord\\Update.exe\" --processStart Discord.exe", StartupRisk.Low)]
    [InlineData("CrosshairX", "\"C:\\Users\\u\\OneDrive\\Desktop\\CrosshairX\\CrosshairX.exe\"", StartupRisk.Low)]
    [InlineData("Tool", "C:\\Program Files\\Steam\\steamapps\\common\\Tool\\tool.exe -x", StartupRisk.Low)]
    [InlineData("RtkAudUService", "\"C:\\Windows\\System32\\DriverStore\\FileRepository\\realtekservice.inf_amd64\\RtkAudUService64.exe\" -background", StartupRisk.Medium)]
    [InlineData("OneDrive", "\"C:\\Program Files\\Microsoft OneDrive\\OneDrive.exe\" /background", StartupRisk.Medium)]
    [InlineData("SecurityHealth", "C:\\Windows\\system32\\SecurityHealthSystray.exe", StartupRisk.Locked)]
    [InlineData("HP Hotkeys", "C:\\Program Files\\HP\\hk.exe", StartupRisk.Medium)]
    [InlineData("Shop", "C:\\Apps\\shop.exe", StartupRisk.Low)] // "hp" inside a word is not HP
    public void Classification_uses_name_and_program_file_only(string name, string cmd, StartupRisk expected)
        => Assert.Equal(expected, StartupClassifier.Classify(Entry(name, cmd)).Risk);

    [Theory]
    [InlineData("\"C:\\A B\\x.exe\" -y", "x")]
    [InlineData("C:\\A B\\x.exe -y", "x")]
    [InlineData("C:\\Users\\u\\Start Menu\\Programs\\Startup\\Thing.lnk", "Thing")]
    [InlineData("tool", "tool")]
    public void Executable_name_extraction(string cmd, string expected) => Assert.Equal(expected, StartupClassifier.ExecutableName(cmd));

    [Fact]
    public void Plan_turn_off_stores_original_raw_and_writes_disabled()
    {
        var rec = StartupClassifier.Plan(Entry("Spotify"), enable: false, DateTime.UtcNow)!;
        var c = Assert.Single(rec.ProposedChanges);
        Assert.Equal(ChangeKinds.StartupApproval, c.Kind);
        Assert.Equal("absent", c.CurrentValue);
        Assert.False(StartupApproval.IsEnabled(c.NewValue));
        Assert.Equal(RiskLevel.Low, rec.Risk);
    }

    [Fact]
    public void Plan_is_null_when_already_in_requested_state()
    {
        Assert.Null(StartupClassifier.Plan(Entry("Spotify"), enable: true, DateTime.UtcNow));
    }

    [Fact]
    public void Turning_on_a_locked_item_is_allowed()
    {
        var off = Entry("SecurityHealth", raw: "030000000000000000000000");
        Assert.NotNull(StartupClassifier.Plan(off, enable: true, DateTime.UtcNow));
    }
}

public class BrokerProtocolTests
{
    [Fact]
    public void Roundtrip_request_and_response()
    {
        using var ms = new MemoryStream();
        var req = new BrokerRequest { Id = 7, Op = BrokerOp.SetServiceStartType, Service = "Fax", StartType = ServiceStartType.Manual };
        BrokerProtocol.Write(ms, req);
        ms.Position = 0;
        Assert.Equal(req, BrokerProtocol.Read<BrokerRequest>(ms));
        Assert.Null(BrokerProtocol.Read<BrokerRequest>(ms)); // clean EOF
    }

    private static MemoryStream Raw(string json)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(json);
        var ms = new MemoryStream();
        ms.Write(BitConverter.GetBytes(body.Length));
        ms.Write(body);
        ms.Position = 0;
        return ms;
    }

    [Theory]
    [InlineData("{\"Id\":1,\"Op\":\"SetServiceStartType\",\"Command\":\"cmd.exe\"}")] // unknown field
    [InlineData("{\"Id\":1,\"Op\":0}")]                                              // integer enum
    [InlineData("{\"Id\":1,\"Op\":\"RunAnything\"}")]                                // unknown op
    [InlineData("not json")]
    public void Malformed_or_unknown_messages_are_rejected(string json)
    {
        using var ms = Raw(json);
        Assert.Throws<InvalidDataException>(() => BrokerProtocol.Read<BrokerRequest>(ms));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(BrokerProtocol.MaxMessageBytes + 1)]
    public void Bad_lengths_are_rejected(int len)
    {
        using var ms = new MemoryStream();
        ms.Write(BitConverter.GetBytes(len));
        ms.Position = 0;
        Assert.Throws<InvalidDataException>(() => BrokerProtocol.Read<BrokerRequest>(ms));
    }

    [Fact]
    public void Truncated_body_is_rejected()
    {
        using var ms = new MemoryStream();
        ms.Write(BitConverter.GetBytes(100));
        ms.Write(new byte[10]);
        ms.Position = 0;
        Assert.Throws<InvalidDataException>(() => BrokerProtocol.Read<BrokerRequest>(ms));
    }

    [Fact]
    public void Oversized_message_is_not_written()
    {
        using var ms = new MemoryStream();
        Assert.Throws<InvalidDataException>(() =>
            BrokerProtocol.Write(ms, new BrokerResponse { Id = 1, Message = new string('x', BrokerProtocol.MaxMessageBytes) }));
    }
}

public class BrokerPolicyTests
{
    private static bool Ok(BrokerRequest r) => BrokerPolicy.TryValidate(r, out _);

    [Fact]
    public void Allowlisted_service_with_permitted_type_is_accepted()
        => Assert.True(Ok(new() { Op = BrokerOp.SetServiceStartType, Service = "Fax", StartType = ServiceStartType.Manual }));

    [Theory]
    [InlineData("WinDefend")]
    [InlineData("wuauserv")]
    [InlineData("Fax\"; del")]
    [InlineData("..\\Fax")]
    [InlineData("")]
    public void Non_allowlisted_or_malformed_service_names_are_refused(string name)
        => Assert.False(Ok(new() { Op = BrokerOp.SetServiceStartType, Service = name, StartType = ServiceStartType.Manual }));

    [Theory]
    [InlineData(ServiceStartType.Boot)]
    [InlineData(ServiceStartType.System)]
    [InlineData(ServiceStartType.Unknown)]
    public void Driver_start_types_are_refused(ServiceStartType t)
        => Assert.False(Ok(new() { Op = BrokerOp.SetServiceStartType, Service = "Fax", StartType = t }));

    [Fact]
    public void Extra_fields_are_refused()
        => Assert.False(Ok(new() { Op = BrokerOp.SetServiceStartType, Service = "Fax", StartType = ServiceStartType.Manual, Description = "x" }));

    [Fact]
    public void Per_user_startup_locations_never_go_through_the_helper()
    {
        Assert.False(Ok(new() { Op = BrokerOp.SetStartupApproval, Location = StartupLocation.CurrentUserRun, EntryName = "X", ApprovalRaw = "absent" }));
        Assert.True(Ok(new() { Op = BrokerOp.SetStartupApproval, Location = StartupLocation.LocalMachineRun, EntryName = "X", ApprovalRaw = "absent" }));
        Assert.False(Ok(new() { Op = BrokerOp.SetStartupApproval, Location = StartupLocation.LocalMachineRun, EntryName = "a\\b", ApprovalRaw = "absent" }));
        Assert.False(Ok(new() { Op = BrokerOp.SetStartupApproval, Location = StartupLocation.LocalMachineRun, EntryName = "X", ApprovalRaw = "ff" }));
    }

    [Theory]
    [InlineData("SafeFrame: Set Fax to Manual", true)]
    [InlineData("bad<script>", false)]
    [InlineData("", false)]
    public void Restore_point_description_is_restricted(string d, bool ok)
        => Assert.Equal(ok, Ok(new() { Op = BrokerOp.CreateRestorePoint, Description = d }));

    [Fact]
    public void Goodbye_with_payload_is_refused()
    {
        Assert.True(Ok(new() { Op = BrokerOp.Goodbye }));
        Assert.False(Ok(new() { Op = BrokerOp.Goodbye, Service = "Fax" }));
    }
}

public class RestorePointHookTests
{
    private sealed class WorthyHandler : IChangeHandler, IRestorePointWorthyHandler
    {
        public readonly FakeHandler Inner = new();
        public string Kind => "Worthy";
        public string ReadCurrent(string t) => Inner.ReadCurrent(t);
        public string Describe(string t, string v) => v;
        public bool IsAllowed(string t, string v, out string r) => Inner.IsAllowed(t, v, out r);
        public void Apply(string t, string v) => Inner.Apply(t, v);
    }

    private sealed class FakeRestorePoints(RestorePointOutcome outcome) : IRestorePointService
    {
        public int Calls;
        public RestorePointResult Create(string description) { Calls++; return new(outcome, "x"); }
    }

    private static ProposedChange WorthyChange(string target) => Build.Change(target, "a", "b") with { Kind = "Worthy" };

    [Fact]
    public void Restore_point_requested_once_for_worthy_changes_and_noted()
    {
        var h = new WorthyHandler(); h.Inner.State["x"] = "a"; h.Inner.State["y"] = "a";
        var rp = new FakeRestorePoints(RestorePointOutcome.Created);
        var engine = new ChangeEngine(new IChangeHandler[] { h }, new MemoryJournal(), null, rp);
        var s = engine.Apply(Build.Rec(RiskLevel.Low, WorthyChange("x"), WorthyChange("y")), Build.Allowed);
        Assert.Equal(SessionStatus.Applied, s.Status);
        Assert.Equal(1, rp.Calls);
        Assert.NotEmpty(s.Notes);
    }

    [Fact]
    public void Ordinary_changes_do_not_request_restore_points()
    {
        var h = new FakeHandler(); h.State["x"] = "a";
        var rp = new FakeRestorePoints(RestorePointOutcome.Created);
        var engine = new ChangeEngine(new IChangeHandler[] { h }, new MemoryJournal(), null, rp);
        engine.Apply(Build.Rec(RiskLevel.Low, Build.Change("x", "a", "b")), Build.Allowed);
        Assert.Equal(0, rp.Calls);
    }

    [Fact]
    public void Declined_elevation_rejects_before_any_change_or_journal_entry()
    {
        var h = new WorthyHandler(); h.Inner.State["x"] = "a";
        var journal = new MemoryJournal();
        var engine = new ChangeEngine(new IChangeHandler[] { h }, journal, null, new FakeRestorePoints(RestorePointOutcome.Declined));
        Assert.Throws<ChangeRejectedException>(() => engine.Apply(Build.Rec(RiskLevel.Low, WorthyChange("x")), Build.Allowed));
        Assert.Empty(h.Inner.Applied);
        Assert.Empty(journal.LoadAll());
    }

    [Theory]
    [InlineData(RestorePointOutcome.SkippedRecent)]
    [InlineData(RestorePointOutcome.Disabled)]
    [InlineData(RestorePointOutcome.Failed)]
    public void Other_restore_point_outcomes_proceed_with_a_note(RestorePointOutcome outcome)
    {
        var h = new WorthyHandler(); h.Inner.State["x"] = "a";
        var engine = new ChangeEngine(new IChangeHandler[] { h }, new MemoryJournal(), null, new FakeRestorePoints(outcome));
        var s = engine.Apply(Build.Rec(RiskLevel.Low, WorthyChange("x")), Build.Allowed);
        Assert.Equal(SessionStatus.Applied, s.Status);
        Assert.NotEmpty(s.Notes);
    }
}
