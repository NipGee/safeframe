using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using SafeFrame.Core.Logging;
using SafeFrame.Core.Privileged;
using SafeFrame.Core.Services;
using SafeFrame.Core.Startup;
using static SafeFrame.Windows.Native.ProcessNative;

namespace SafeFrame.Windows.Privileged;

/// <summary>Decides whether the connected process is a genuine SafeFrame client.</summary>
public interface IClientVerifier
{
    bool Verify(int clientPid, out string reason);
}

/// <summary>The only privileged actions that exist. Each re-checks live state before writing.</summary>
public interface IPrivilegedOperations
{
    void SetServiceStartType(string service, ServiceStartType startType);
    void SetStartupApproval(StartupLocation location, string entryName, string approvalRaw);
    RestorePointResult CreateRestorePoint(string description);
}

/// <summary>
/// The elevated helper's request loop. One client, one connection, then exit. Every request is
/// shape-validated by <see cref="BrokerPolicy"/> and then semantically re-validated by the
/// operations against the live system. Malformed input ends the session.
/// </summary>
public sealed class BrokerServer
{
    private readonly string _pipeName;
    private readonly int _expectedClientPid;
    private readonly IClientVerifier _verifier;
    private readonly IPrivilegedOperations _ops;
    private readonly ILogSink? _log;
    private readonly TimeSpan _idle;

    public BrokerServer(string pipeName, int expectedClientPid, IClientVerifier verifier, IPrivilegedOperations ops,
        ILogSink? log = null, TimeSpan? idleTimeout = null)
    {
        if (!BrokerClient.IsValidPipeName(pipeName)) throw new ArgumentException("Invalid pipe name.", nameof(pipeName));
        if (expectedClientPid <= 0) throw new ArgumentOutOfRangeException(nameof(expectedClientPid));
        _pipeName = pipeName;
        _expectedClientPid = expectedClientPid;
        _verifier = verifier;
        _ops = ops;
        _log = log;
        _idle = idleTimeout ?? TimeSpan.FromSeconds(120);
    }

    /// <summary>Number of requests handled (for tests and logs).</summary>
    public int Handled { get; private set; }

    /// <returns>Process exit code: 0 clean, 2 client rejected, 3 timeout, 4 protocol error.</returns>
    public int Run()
    {
        using var pipe = NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.FirstPipeInstance | PipeOptions.Asynchronous, 0, 0, BuildSecurity(_expectedClientPid));

        try
        {
            if (!pipe.WaitForConnectionAsync().Wait(_idle)) { Log("timeout waiting for client"); return 3; }
        }
        catch (AggregateException) { return 3; }

        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != _expectedClientPid)
        { Log("rejected: unexpected client process"); return 2; }
        if (!_verifier.Verify(pid, out var why)) { Log("rejected: " + why); return 2; }

        while (true)
        {
            var read = Task.Run(() => BrokerProtocol.Read<BrokerRequest>(pipe));
            try
            {
                if (!read.Wait(_idle)) { Log("idle timeout"); return 3; }
            }
            catch (AggregateException ex) when (ex.InnerException is InvalidDataException or IOException)
            {
                Log("protocol error");
                return 4;
            }
            var req = read.Result;
            if (req is null || req.Op == BrokerOp.Goodbye) return 0; // client closed

            var resp = Handle(req);
            Handled++;
            try { BrokerProtocol.Write(pipe, resp); }
            catch (IOException) { return 4; }
        }
    }

    internal BrokerResponse Handle(BrokerRequest req)
    {
        if (!BrokerPolicy.TryValidate(req, out var error))
        {
            Log($"refused {req.Op}: {error}");
            return new BrokerResponse { Id = req.Id, Ok = false, Error = error };
        }
        try
        {
            switch (req.Op)
            {
                case BrokerOp.SetServiceStartType:
                    _ops.SetServiceStartType(req.Service!, req.StartType!.Value);
                    Log($"service {req.Service} -> {req.StartType}");
                    return new BrokerResponse { Id = req.Id, Ok = true };
                case BrokerOp.SetStartupApproval:
                    _ops.SetStartupApproval(req.Location!.Value, req.EntryName!, req.ApprovalRaw!);
                    Log($"startup approval {req.Location} changed");
                    return new BrokerResponse { Id = req.Id, Ok = true };
                case BrokerOp.CreateRestorePoint:
                    var rp = _ops.CreateRestorePoint(req.Description!);
                    Log($"restore point: {rp.Outcome}");
                    return new BrokerResponse { Id = req.Id, Ok = true, RestorePoint = rp.Outcome, Message = rp.Message };
                default:
                    return new BrokerResponse { Id = req.Id, Ok = false, Error = "Unknown operation." };
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or UnauthorizedAccessException
                                       or IOException or System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            Log($"{req.Op} failed: {ex.GetType().Name}");
            return new BrokerResponse { Id = req.Id, Ok = false, Error = ex.Message };
        }
    }

    private void Log(string message) => _log?.Write("broker", new Dictionary<string, object?> { ["message"] = message });

    /// <summary>Only the client's user account (and this process's account) may open the pipe.</summary>
    private static PipeSecurity BuildSecurity(int clientPid)
    {
        var security = new PipeSecurity();
        var self = WindowsIdentity.GetCurrent().User!;
        security.AddAccessRule(new PipeAccessRule(self, PipeAccessRights.FullControl, AccessControlType.Allow));
        var client = UserOf(clientPid) ?? throw new InvalidOperationException("The requesting process could not be identified.");
        if (client != self) security.AddAccessRule(new PipeAccessRule(client, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    private static SecurityIdentifier? UserOf(int pid)
    {
        using var proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (proc.IsInvalid) return null;
        if (!OpenProcessToken(proc, TOKEN_QUERY, out var token)) return null;
        using (token)
        {
            using var id = new WindowsIdentity(token.DangerousGetHandle());
            return id.User;
        }
    }

    private const uint TOKEN_QUERY = 0x0008;

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int clientProcessId);
}
