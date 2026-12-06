using System.Security.Principal;
using SafeFrame.Core.Logging;
using SafeFrame.Windows.Games;
using SafeFrame.Windows.Privileged;
using SafeFrame.Windows.Services;
using SafeFrame.Windows.Startup;

namespace SafeFrame.Broker;

/// <summary>
/// SafeFrame's elevated helper. Accepts exactly: --pipe SafeFrame.Broker.&lt;32 hex&gt; --client-pid &lt;n&gt;.
/// Serves one verified client over an ACL'd named pipe, performs only the operations in
/// BrokerProtocol, and exits when the client says goodbye, disconnects, or after 2 idle minutes.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 4 || args[0] != "--pipe" || args[2] != "--client-pid") return 64;
        var pipe = args[1];
        if (!BrokerClient.IsValidPipeName(pipe)) return 64;
        if (!int.TryParse(args[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            return 64;

        using (var id = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)) return 65;
        }

        var self = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "SafeFrame.Broker.exe");
        ILogSink log;
        try
        {
            // Same per-user log folder the app uses; entries are redacted and local-only.
            log = new JsonlLogSink(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SafeFrame", "logs"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log = NullLogSink.Instance; }

        var server = new BrokerServer(pipe, pid,
            new ImageClientVerifier(self, new ExecutableInspector()),
            new WindowsPrivilegedOperations(new ServiceInventory(), new RegistryStartupStore()),
            log);
        try { return server.Run(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log.Write("broker", new Dictionary<string, object?> { ["message"] = "startup failed: " + ex.GetType().Name });
            return 70;
        }
    }
}
