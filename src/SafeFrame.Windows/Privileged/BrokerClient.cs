using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using SafeFrame.Core.Privileged;
using SafeFrame.Core.Services;
using SafeFrame.Core.Startup;

namespace SafeFrame.Windows.Privileged;

/// <summary>Starts the helper and returns its process id. Throws <see cref="ElevationDeclinedException"/> if UAC is declined.</summary>
public interface IBrokerLauncher
{
    int Launch(string pipeName, int clientPid);
}

/// <summary>
/// Launches SafeFrame.Broker.exe through UAC ("runas"). The helper exits after the session or
/// two minutes of inactivity, so administrator rights exist only while an approved change runs.
/// </summary>
public sealed class RunAsBrokerLauncher : IBrokerLauncher
{
    private readonly string _brokerPath;

    public RunAsBrokerLauncher(string brokerPath) => _brokerPath = Path.GetFullPath(brokerPath);

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "SafeFrame.Broker.exe");

    public int Launch(string pipeName, int clientPid)
    {
        if (!File.Exists(_brokerPath)) throw new FileNotFoundException("SafeFrame's administrator helper (SafeFrame.Broker.exe) is missing.");
        if (!BrokerClient.IsValidPipeName(pipeName)) throw new ArgumentException("Invalid pipe name.");
        var psi = new ProcessStartInfo(_brokerPath)
        {
            UseShellExecute = true, // required for the UAC prompt
            Verb = "runas",
            // Both values are validated (fixed-format pipe name, integer pid): no user text reaches the command line.
            Arguments = $"--pipe {pipeName} --client-pid {clientPid}",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("The helper did not start.");
            return p.Id;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            throw new ElevationDeclinedException();
        }
    }
}

public sealed class BrokerClient : IPrivilegedBroker
{
    private readonly IBrokerLauncher _launcher;
    private readonly TimeSpan _connectTimeout;
    private readonly object _gate = new();
    private NamedPipeClientStream? _pipe;
    private int _nextId;

    public BrokerClient(IBrokerLauncher launcher, TimeSpan? connectTimeout = null)
    {
        _launcher = launcher;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(60); // includes time the user spends on the UAC prompt
    }

    public static bool IsValidPipeName(string name) =>
        name.StartsWith("SafeFrame.Broker.", StringComparison.Ordinal) && name.Length == 17 + 32 &&
        name[17..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public void SetServiceStartType(string service, ServiceStartType startType) =>
        Send(new BrokerRequest { Op = BrokerOp.SetServiceStartType, Service = service, StartType = startType });

    public void SetStartupApproval(StartupLocation location, string entryName, string approvalRaw) =>
        Send(new BrokerRequest { Op = BrokerOp.SetStartupApproval, Location = location, EntryName = entryName, ApprovalRaw = approvalRaw });

    public RestorePointResult CreateRestorePoint(string description)
    {
        var clean = new string(description.Where(c => char.IsLetterOrDigit(c) || " :._()-\"'".Contains(c)).ToArray()).Trim();
        if (clean.Length == 0) clean = "SafeFrame change";
        if (clean.Length > 120) clean = clean[..120];
        try
        {
            var r = Send(new BrokerRequest { Op = BrokerOp.CreateRestorePoint, Description = clean });
            return new RestorePointResult(r.RestorePoint ?? RestorePointOutcome.Failed, r.Message ?? "");
        }
        catch (ElevationDeclinedException) { return new RestorePointResult(RestorePointOutcome.Declined, "declined"); }
        catch (InvalidOperationException ex) { return new RestorePointResult(RestorePointOutcome.Failed, ex.Message); }
    }

    private BrokerResponse Send(BrokerRequest request)
    {
        lock (_gate)
        {
            var pipe = EnsureConnected();
            var req = request with { Id = ++_nextId };
            BrokerResponse? resp;
            try
            {
                BrokerProtocol.Write(pipe, req);
                resp = BrokerProtocol.Read<BrokerResponse>(pipe);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
            {
                Drop();
                throw new InvalidOperationException("Lost connection to SafeFrame's administrator helper. Nothing further was changed.", ex);
            }
            if (resp is null || resp.Id != req.Id) { Drop(); throw new InvalidOperationException("The administrator helper sent an unexpected reply."); }
            if (!resp.Ok) throw new InvalidOperationException(resp.Error ?? "The administrator helper refused the request.");
            return resp;
        }
    }

    private NamedPipeClientStream EnsureConnected()
    {
        if (_pipe is { IsConnected: true }) return _pipe;
        Drop();
        var name = "SafeFrame.Broker." + Guid.NewGuid().ToString("N");
        var serverPid = _launcher.Launch(name, Environment.ProcessId);
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        try
        {
            pipe.Connect((int)_connectTimeout.TotalMilliseconds);
            // Mutual authentication: the pipe must be served by the exact process we launched.
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var actual) || actual != serverPid)
                throw new InvalidOperationException("The administrator helper could not be verified; refusing to use it.");
        }
        catch (TimeoutException)
        {
            pipe.Dispose();
            throw new InvalidOperationException("The administrator helper did not respond.");
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
        _pipe = pipe;
        return pipe;
    }

    private void Drop()
    {
        try { _pipe?.Dispose(); } catch (IOException) { }
        _pipe = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_pipe is { IsConnected: true } p)
            {
                try { BrokerProtocol.Write(p, new BrokerRequest { Id = ++_nextId, Op = BrokerOp.Goodbye }); }
                catch (IOException) { }
            }
            Drop();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int serverProcessId);
}

/// <summary>Restore points through the helper.</summary>
public sealed class BrokerRestorePointService : IRestorePointService
{
    private readonly Func<IPrivilegedBroker> _broker;
    public BrokerRestorePointService(Func<IPrivilegedBroker> broker) => _broker = broker;

    public RestorePointResult Create(string description)
    {
        try { return _broker().CreateRestorePoint(description); }
        catch (ElevationDeclinedException) { return new RestorePointResult(RestorePointOutcome.Declined, "declined"); }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException or IOException)
        { return new RestorePointResult(RestorePointOutcome.Failed, ex.Message); }
    }
}
