using System.Windows;
using SafeFrame.App.ViewModels;
using SafeFrame.Windows;

namespace SafeFrame.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppServices services;
        // SAFEFRAME_DATA lets developers and tests use an isolated journal/log folder.
        try { services = AppServices.Create(Environment.GetEnvironmentVariable("SAFEFRAME_DATA")); }
        catch (Exception ex)
        {
            MessageBox.Show("SafeFrame could not open its data folder:\n" + ex.Message, "SafeFrame", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            services.Log.Write("ui.unhandled", new Dictionary<string, object?> { ["type"] = args.Exception.GetType().Name, ["message"] = args.Exception.Message });
            MessageBox.Show("An unexpected error occurred. No change is left half-applied: the change journal will roll back anything incomplete on next start.\n\n" + args.Exception.Message,
                "SafeFrame", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        services.Log.Write("app.start");
        var dialogs = new DialogService();
        var vm = new MainViewModel(services, dialogs);
        var window = new MainWindow { DataContext = vm };
        dialogs.Owner = window;
        MainWindow = window;
        window.Show();

        // Crash/restart recovery: roll back interrupted sessions and temporary changes.
        try
        {
            var recovered = await Task.Run(services.Changes.RecoverOnStartup);
            if (recovered.Count > 0)
                dialogs.Info("Recovered previous session",
                    "SafeFrame restored settings from a session that did not finish or was temporary:\n\n" +
                    string.Join("\n", recovered.Select(s => $"• {s.Title}: {s.Status}")));
        }
        catch (Exception ex)
        {
            dialogs.Info("Recovery check failed", ex.Message + "\n\nOpen the Recovery page to retry.");
        }

        // Restore Game Mode changes when the window closes.
        window.Closing += (_, _) => vm.Games.Shutdown();

        await vm.ScanAsync();
        await vm.Games.ScanLibraryAsync();
        vm.Games.StartIfEnabled();
        await vm.Frames.InitializeAsync();
    }
}
