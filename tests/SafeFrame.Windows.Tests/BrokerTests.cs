using System.IO.Pipes;
using SafeFrame.Core.Privileged;
using SafeFrame.Core.Services;
using SafeFrame.Core.Startup;
using SafeFrame.Windows.Games;
using SafeFrame.Windows.Privileged;
using SafeFrame.Windows.Services;
using SafeFrame.Windows.Startup;

namespace SafeFrame.Windows.Tests;

/// <summary>
/// Runs the real BrokerServer and BrokerClient over a real named pipe, in-process and without
/// elevation. The privileged backend is a recording fake, so nothing on the machine changes.
/// </summary>
public class BrokerTests
{
    private sealed class RecordingOps : IPrivilegedOperations
    {
        public List<string> Calls { get; } = new();
        public bool Throw { get; set; }
        public void SetServiceStartType(string service, ServiceStartType t)
        {
            if (Throw) throw new InvalidOperationException("live check failed");
            Calls.Add($"svc {service} {t}");
        }
        public void SetStartupApproval(StartupLocation l, string n, string raw) => Calls.Add($"startup {l} {n} {raw}");
        public RestorePointResult CreateRestorePoint(string d) { Calls.Add("rp " + d); return new(RestorePointOutcome.SkippedRecent, "skipped"); }
    }

    private sealed class Verifier(bool accept) : IClientVerifier
    {
        public bool Verify(int pid, out string reason) { reason = accept ? "ok" : "nope"; return accept; }
    }

    /// <summary>"Launches" the server on a background thread in this process.</summary>
    private sealed class InProcessLauncher(Func<string, int, BrokerServer> make, int pidOffset = 0) : IBrokerLauncher
    {
        public Task<int>? ServerTask { get; private set; }
        public int Launch(string pipeName, int clientPid)
        {
            var server = make(pipeName, clientPid);
            ServerTask = Task.Factory.StartNew(server.Run, TaskCreationOptions.LongRunning);
            return Environment.ProcessId + pidOffset;
        }
    }

    private static int Exit(InProcessLauncher l) => l.ServerTask!.Wait(TimeSpan.FromSeconds(10)) ? l.ServerTask.Result : -1;

    [Fact]
    public void Client_and_server_roundtrip_and_goodbye_ends_the_helper()
    {
        var ops = new RecordingOps();
        var launcher = new InProcessLauncher((name, pid) => new BrokerServer(name, pid, new Verifier(true), ops));
        using (var client = new BrokerClient(launcher, TimeSpan.FromSeconds(10)))
        {
            client.SetServiceStartType("Fax", ServiceStartType.Manual);
            client.SetStartupApproval(StartupLocation.LocalMachineRun, "Contoso", "absent");
            var rp = client.CreateRestorePoint("SafeFrame: test <weird> chars");
            Assert.Equal(RestorePointOutcome.SkippedRecent, rp.Outcome);
        }
        Assert.Equal(0, Exit(launcher));
        Assert.Equal(new[] { "svc Fax Manual", "startup LocalMachineRun Contoso absent", "rp SafeFrame: test weird chars" }, ops.Calls);
    }

    [Fact]
    public void Policy_refusals_never_reach_the_backend()
    {
        var ops = new RecordingOps();
        var launcher = new InProcessLauncher((name, pid) => new BrokerServer(name, pid, new Verifier(true), ops));
        using (var client = new BrokerClient(launcher, TimeSpan.FromSeconds(10)))
        {
            Assert.Throws<InvalidOperationException>(() => client.SetServiceStartType("WinDefend", ServiceStartType.Disabled));
            Assert.Throws<InvalidOperationException>(() => client.SetServiceStartType("Fax", ServiceStartType.Boot));
            Assert.Throws<InvalidOperationException>(() => client.SetStartupApproval(StartupLocation.CurrentUserRun, "X", "absent"));
        }
        Exit(launcher);
        Assert.Empty(ops.Calls);
    }

    [Fact]
    public void Backend_errors_are_reported_to_the_client()
    {
        var ops = new RecordingOps { Throw = true };
        var launcher = new InProcessLauncher((name, pid) => new BrokerServer(name, pid, new Verifier(true), ops));
        using var client = new BrokerClient(launcher, TimeSpan.FromSeconds(10));
        var ex = Assert.Throws<InvalidOperationException>(() => client.SetServiceStartType("Fax", ServiceStartType.Manual));
        Assert.Contains("live check failed", ex.Message);
    }

    [Fact]
    public void Unverified_client_is_dropped_without_any_operation()
    {
        var ops = new RecordingOps();
        var launcher = new InProcessLauncher((name, pid) => new BrokerServer(name, pid, new Verifier(false), ops));
        using var client = new BrokerClient(launcher, TimeSpan.FromSeconds(10));
        Assert.Throws<InvalidOperationException>(() => client.SetServiceStartType("Fax", ServiceStartType.Manual));
        Assert.Equal(2, Exit(launcher));
        Assert.Empty(ops.Calls);
    }

    [Fact]
    public void Server_rejects_a_client_with_an_unexpected_pid()
    {
        // The helper expects a different (real, same-user) process; this test process connects instead.
        using var other = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            var ops = new RecordingOps();
            var launcher = new InProcessLauncher((name, _) => new BrokerServer(name, other.Id, new Verifier(true), ops));
            using var client = new BrokerClient(launcher, TimeSpan.FromSeconds(10));
            Assert.ThrowsAny<Exception>(() => client.SetServiceStartType("Fax", ServiceStartType.Manual));
            Assert.Equal(2, Exit(launcher));
            Assert.Empty(ops.Calls);
        }
        finally { try { other.Kill(); } catch (InvalidOperationException) { } }
    }

    [Fact]
    public void Client_refuses_a_server_that_is_not_the_launched_process()
    {
        var ops = new RecordingOps();
        var launcher = new InProcessLauncher((name, pid) => new BrokerServer(name, pid, new Verifier(true), ops), pidOffset: 1);
        using var client = new BrokerClient(launcher, TimeSpan.FromSeconds(10));
        var ex = Assert.Throws<InvalidOperationException>(() => client.SetServiceStartType("Fax", ServiceStartType.Manual));
        Assert.Contains("verified", ex.Message);
        Exit(launcher);
        Assert.Empty(ops.Calls);
    }

    [Fact]
    public async Task Malformed_input_ends_the_session()
    {
        var ops = new RecordingOps();
        var name = "SafeFrame.Broker." + Guid.NewGuid().ToString("N");
        var server = new BrokerServer(name, Environment.ProcessId, new Verifier(true), ops);
        var task = Task.Factory.StartNew(server.Run, TaskCreationOptions.LongRunning);
        using (var raw = new NamedPipeClientStream(".", name, PipeDirection.InOut))
        {
            raw.Connect(10_000);
            var body = System.Text.Encoding.UTF8.GetBytes("{\"Id\":1,\"Op\":\"Run\"}");
            raw.Write(BitConverter.GetBytes(body.Length));
            raw.Write(body);
            raw.Flush();
            Assert.Same(task, await Task.WhenAny(task, Task.Delay(10_000)));
        }
        Assert.Equal(4, await task);
        Assert.Empty(ops.Calls);
    }

    [Fact]
    public void Helper_exits_when_no_client_connects()
    {
        var name = "SafeFrame.Broker." + Guid.NewGuid().ToString("N");
        var server = new BrokerServer(name, Environment.ProcessId, new Verifier(true), new RecordingOps(), idleTimeout: TimeSpan.FromMilliseconds(300));
        Assert.Equal(3, server.Run());
    }

    [Fact]
    public void Helper_refuses_to_serve_a_pipe_name_that_is_already_taken()
    {
        var name = "SafeFrame.Broker." + Guid.NewGuid().ToString("N");
        using var squatter = new NamedPipeServerStream(name, PipeDirection.InOut, 1);
        var server = new BrokerServer(name, Environment.ProcessId, new Verifier(true), new RecordingOps(), idleTimeout: TimeSpan.FromSeconds(1));
        Assert.ThrowsAny<Exception>(() => server.Run());
    }

    [Theory]
    [InlineData("SafeFrame.Broker.0123456789abcdef0123456789abcdef", true)]
    [InlineData("SafeFrame.Broker.0123456789ABCDEF0123456789abcdef", false)]
    [InlineData("SafeFrame.Broker.short", false)]
    [InlineData("Other.0123456789abcdef0123456789abcdef0", false)]
    public void Pipe_names_are_strictly_formatted(string name, bool ok) => Assert.Equal(ok, BrokerClient.IsValidPipeName(name));

    [Fact]
    public void Declined_UAC_maps_to_declined_restore_point_and_exception_for_changes()
    {
        var client = new BrokerClient(new DecliningLauncher());
        Assert.Equal(RestorePointOutcome.Declined, client.CreateRestorePoint("x").Outcome);
        Assert.Throws<ElevationDeclinedException>(() => client.SetServiceStartType("Fax", ServiceStartType.Manual));
        Assert.Equal(RestorePointOutcome.Declined, new BrokerRestorePointService(() => client).Create("x").Outcome);
    }

    private sealed class DecliningLauncher : IBrokerLauncher
    {
        public int Launch(string pipeName, int clientPid) => throw new ElevationDeclinedException();
    }

    [Fact]
    public void Image_verifier_rejects_processes_that_are_not_SafeFrame()
    {
        // The test host is not SafeFrame.exe/safeframe-cli.exe in the helper's folder.
        var v = new ImageClientVerifier(Path.Combine(AppContext.BaseDirectory, "SafeFrame.Broker.exe"), new ExecutableInspector());
        Assert.False(v.Verify(Environment.ProcessId, out _));
        Assert.False(v.Verify(int.MaxValue - 1, out _));
    }

    [Fact]
    public void Shared_broker_reuses_one_session_until_closed()
    {
        int created = 0;
        var shared = new SharedBroker(() => { created++; return new BrokerClient(new DecliningLauncher()); });
        Assert.Same(shared.Get(), shared.Get());
        shared.Close();
        Assert.False(shared.IsOpen);
        shared.Get();
        Assert.Equal(2, created);
    }
}

/// <summary>Handlers with fake stores/brokers: routing and refusals, no system writes.</summary>
public class PrivilegedHandlerTests
{
    private sealed class FakeStore : IStartupStore
    {
        public List<StartupEntry> Entries { get; } = new();
        public List<string> Writes { get; } = new();
        public IReadOnlyList<StartupEntry> List() => Entries;
        public bool Exists(StartupLocation l, string n) => Entries.Any(e => e.Location == l && e.Name == n);
        public string ReadApproval(StartupLocation l, string n) => Entries.FirstOrDefault(e => e.Location == l && e.Name == n)?.ApprovalRaw ?? "absent";
        public void WriteUserApproval(StartupLocation l, string n, string raw) => Writes.Add($"{l} {n} {raw}");
    }

    private sealed class FakeBroker : IPrivilegedBroker
    {
        public List<string> Calls { get; } = new();
        public void SetServiceStartType(string s, ServiceStartType t) => Calls.Add($"svc {s} {t}");
        public void SetStartupApproval(StartupLocation l, string n, string raw) => Calls.Add($"startup {l} {n} {raw}");
        public RestorePointResult CreateRestorePoint(string d) => new(RestorePointOutcome.Created, "");
        public void Dispose() { }
    }

    private sealed class FakeInventory(params ServiceInfo[] services) : IServiceInventory
    {
        public IReadOnlyList<ServiceInfo> List() => services;
        public ServiceInfo? Read(string name) => services.FirstOrDefault(s => s.Name == name);
    }

    private static StartupEntry E(StartupLocation l, string n, string cmd = "C:\\a.exe") => new() { Location = l, Name = n, Command = cmd, ApprovalRaw = "absent" };

    [Fact]
    public void Per_user_entries_are_written_directly_and_all_users_entries_via_the_helper()
    {
        var store = new FakeStore();
        store.Entries.Add(E(StartupLocation.CurrentUserRun, "Spotify"));
        store.Entries.Add(E(StartupLocation.LocalMachineRun, "Contoso"));
        var broker = new FakeBroker();
        var h = new StartupApprovalHandler(store, () => broker);
        var off = StartupApproval.Disabled(DateTime.UtcNow);
        h.Apply("CurrentUserRun|Spotify", off);
        h.Apply("LocalMachineRun|Contoso", off);
        Assert.Equal(new[] { $"CurrentUserRun Spotify {off}" }, store.Writes);
        Assert.Equal(new[] { $"startup LocalMachineRun Contoso {off}" }, broker.Calls);
    }

    [Fact]
    public void Startup_handler_refuses_locked_items_and_missing_entries()
    {
        var store = new FakeStore();
        store.Entries.Add(E(StartupLocation.CurrentUserRun, "SecurityHealth", "C:\\Windows\\SecurityHealthSystray.exe"));
        var h = new StartupApprovalHandler(store, () => new FakeBroker());
        var off = StartupApproval.Disabled(DateTime.UtcNow);
        Assert.False(h.IsAllowed("CurrentUserRun|SecurityHealth", off, out _));
        Assert.False(h.IsAllowed("CurrentUserRun|Gone", off, out _));
        Assert.True(h.IsAllowed("CurrentUserRun|Gone", "absent", out _)); // restoring "no value" is always fine
        Assert.False(h.IsAllowed("bogus", off, out _));
        Assert.Throws<InvalidOperationException>(() => h.Apply("CurrentUserRun|SecurityHealth", off));
        Assert.Empty(store.Writes);
    }

    [Fact]
    public void Service_handler_only_forwards_allowlisted_targets()
    {
        var fax = new ServiceInfo { Name = "Fax", StartType = ServiceStartType.Automatic, Kind = ServiceKind.Win32OwnProcess };
        var def = new ServiceInfo { Name = "WinDefend", StartType = ServiceStartType.Automatic, Kind = ServiceKind.Win32OwnProcess };
        var broker = new FakeBroker();
        var h = new ServiceStartTypeHandler(new FakeInventory(fax, def), () => broker);
        Assert.Equal("Automatic", h.ReadCurrent("Fax"));
        h.Apply("Fax", "Manual");
        Assert.Throws<InvalidOperationException>(() => h.Apply("WinDefend", "Disabled"));
        Assert.Throws<InvalidOperationException>(() => h.Apply("Fax", "Boot"));
        Assert.Equal(new[] { "svc Fax Manual" }, broker.Calls);
        Assert.IsAssignableFrom<IRestorePointWorthyHandler>(h);
    }
}

/// <summary>Real OS, read-only.</summary>
public class ServiceAndStartupReadOnlyTests
{
    [Fact]
    public void Inventory_reads_services_with_start_types_and_classifies_core_ones_as_locked()
    {
        var all = new ServiceInventory().List();
        Assert.True(all.Count > 50);
        var rpc = Assert.Single(all, s => s.Name.Equals("RpcSs", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ServiceStartType.Automatic, rpc.StartType);
        Assert.Equal(ServiceRisk.Locked, ServiceCatalog.Classify(rpc).Risk);
        Assert.Contains(all, s => s.Dependents.Count > 0);
        Assert.Contains(all, s => s.StartType == ServiceStartType.AutomaticDelayed);
        foreach (var s in all.Where(s => ServiceCatalog.Classify(s).IsChangeable))
            Assert.Contains(s.Name, ServiceCatalog.AllowlistedNames, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Startup_store_lists_entries_with_valid_approval_values()
    {
        var list = new RegistryStartupStore().List();
        foreach (var e in list)
        {
            Assert.True(StartupApproval.IsValidRaw(e.ApprovalRaw), e.Name);
            Assert.True(StartupApproval.IsValidName(e.Name));
        }
    }

    [Fact]
    public void Per_user_write_path_refuses_all_users_locations()
    {
        var store = new RegistryStartupStore();
        Assert.Throws<InvalidOperationException>(() => store.WriteUserApproval(StartupLocation.LocalMachineRun, "X", "absent"));
    }
}
