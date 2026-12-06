using SafeFrame.Core.Analysis;
using SafeFrame.Core.Benchmarking;
using SafeFrame.Core.Changes;
using SafeFrame.Core.GameMode;
using SafeFrame.Core.Games;
using SafeFrame.Core.Logging;
using SafeFrame.Core.Recommendations;
using SafeFrame.Windows.Analysis;
using SafeFrame.Windows.Benchmarking;
using SafeFrame.Windows.GameMode;
using SafeFrame.Windows.Games;
using SafeFrame.Windows.Power;
using SafeFrame.Core.Privileged;
using SafeFrame.Windows.Privileged;
using SafeFrame.Windows.Services;
using SafeFrame.Windows.Startup;

namespace SafeFrame.Windows;

/// <summary>Composition root shared by the WPF app and the CLI.</summary>
public sealed class AppServices
{
    public required string DataDirectory { get; init; }
    public required ISystemProbe Probe { get; init; }
    public required RecommendationEngine Recommendations { get; init; }
    public required ChangeEngine Changes { get; init; }
    public required IPerformanceSampler Sampler { get; init; }
    public required ILogSink Log { get; init; }
    public required GameProfileService Profiles { get; init; }
    public required GameLibraryScanner Library { get; init; }
    public required IProcessSource Processes { get; init; }
    public required IExecutableInspector Inspector { get; init; }
    public required ProcessPriorityChangeHandler PriorityHandler { get; init; }
    public required PowerSchemeChangeHandler PowerHandler { get; init; }
    public required IPowerSchemeApi PowerApi { get; init; }
    /// <summary>Sign-in recovery entry; null when the recovery CLI isn't next to the app.</summary>
    public IRecoveryRegistration? Recovery { get; init; }
    public required IServiceInventory Services { get; init; }
    public required IStartupStore Startup { get; init; }
    /// <summary>Elevated helper session; call <see cref="SharedBroker.Close"/> after each privileged operation.</summary>
    public required SharedBroker Broker { get; init; }
    public required IRestorePointService RestorePoints { get; init; }
    public required FrameBenchmarkService Frames { get; init; }
    public required Updates.UpdateService Updates { get; init; }

    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SafeFrame");

    /// <summary>Path of the recovery CLI shipped next to the app (safeframe-cli.exe).</summary>
    public static string RecoveryCliPath => Path.Combine(AppContext.BaseDirectory, "safeframe-cli.exe");

    public static AppServices Create(string? dataDirectory = null)
    {
        var dir = Path.GetFullPath(dataDirectory ?? DefaultDataDirectory);
        Directory.CreateDirectory(dir);
        var log = new JsonlLogSink(Path.Combine(dir, "logs"));
        var powerApi = new PowerSchemeApi();
        var powerHandler = new PowerSchemeChangeHandler(powerApi);
        var priorityHandler = new ProcessPriorityChangeHandler();
        var journal = new JsonJournalStore(Path.Combine(dir, "journal.json"));
        var inspector = new ExecutableInspector();
        IRecoveryRegistration? recovery = File.Exists(RecoveryCliPath)
            ? new RunKeyRecoveryRegistration(RecoveryCliPath, dataDirectory is null ? null : dir)
            : null;
        // The elevated helper is launched only when a privileged change actually runs (UAC each time).
        var broker = new SharedBroker(() => new BrokerClient(new RunAsBrokerLauncher(RunAsBrokerLauncher.DefaultPath)));
        var services = new ServiceInventory();
        var startup = new RegistryStartupStore();
        var restorePoints = new BrokerRestorePointService(broker.Get);
        var handlers = new IChangeHandler[]
        {
            powerHandler, priorityHandler,
            new ServiceStartTypeHandler(services, broker.Get),
            new StartupApprovalHandler(startup, broker.Get),
        };
        return new AppServices
        {
            DataDirectory = dir,
            Probe = new WindowsSystemProbe(powerApi),
            Recommendations = new RecommendationEngine(),
            Changes = new ChangeEngine(handlers, journal, log, restorePoints),
            Services = services,
            Startup = startup,
            Broker = broker,
            RestorePoints = restorePoints,
            Frames = new FrameBenchmarkService(dir, new PresentMonLocator(inspector), new PresentMonRunner(inspector)),
            // No request is made until the user clicks "Check for updates".
            Updates = new Updates.UpdateService(Windows.Updates.UpdateConfig.FromAssembly(),
                new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = true }), inspector),
            Sampler = new WindowsPerformanceSampler(),
            Log = log,
            Profiles = new GameProfileService(Path.Combine(dir, "games.json"), inspector),
            Library = new GameLibraryScanner(),
            Processes = new WindowsProcessSource(),
            Inspector = inspector,
            PriorityHandler = priorityHandler,
            PowerHandler = powerHandler,
            PowerApi = powerApi,
            Recovery = recovery,
        };
    }

    public GameModeController CreateGameMode(Func<EnvironmentFlags> environment) =>
        new(Profiles, Processes, Inspector, Changes, PriorityHandler, PowerHandler,
            new WindowsGameModeHost(PowerApi, environment), Recovery, Log);
}
