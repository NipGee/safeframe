using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Data;
using SafeFrame.Core.Analysis;
using SafeFrame.Core.Benchmarking;
using SafeFrame.Core.Changes;
using SafeFrame.Core.Recommendations;
using SafeFrame.Core.Safety;
using SafeFrame.Windows;

namespace SafeFrame.App.ViewModels;

public interface IDialogService
{
    /// <summary>Shows the change preview. Returns true only if the user explicitly pressed Apply.</summary>
    bool ShowPreview(RecommendationItem item, SafetyDecision decision, out bool extraRiskConfirmed);
    bool Confirm(string title, string message);
    void Info(string title, string message);
    /// <summary>File picker limited to .exe files. Returns null if cancelled.</summary>
    string? PickExecutable(string? initialDirectory, string title);
}

public sealed class RecommendationItem
{
    public RecommendationItem(Recommendation r, SafetyDecision d) { Model = r; Decision = d; }
    public Recommendation Model { get; }
    public SafetyDecision Decision { get; }
    public string Title => Model.Title;
    public string Explanation => Model.Explanation;
    public string RiskLabel => $"{Model.Risk} risk";
    public string ImpactLabel => $"Estimated impact: {Model.EstimatedImpact}";
    public string Category => Model.Category.ToString();
    public string Status => Model.IsActionable ? (Decision.CanProceed ? "Ready to preview" : "Preview only — " + Decision.Reason)
                          : Model.BlockedReason is not null ? "Not available here: " + Model.BlockedReason
                          : "Advice — SafeFrame won't change this for you";
    public bool HasPreview => Model.ProposedChanges.Count > 0;
    public bool HasSettingsLink => Model.SettingsUri is not null;
}

public sealed class HistoryItem
{
    public HistoryItem(ChangeSession s) => Model = s;
    public ChangeSession Model { get; }
    public string When => Model.StartedAt.LocalDateTime.ToString("g");
    public string Title => Model.Title;
    public string Status => Model.Status switch
    {
        SessionStatus.Applied => "Applied (in effect)",
        SessionStatus.RolledBack => "Failed — automatically rolled back",
        SessionStatus.RollbackFailed => "Failed — rollback incomplete, use Undo or Emergency Recovery",
        SessionStatus.Undone => "Undone",
        SessionStatus.PartiallyUndone => "Partially undone",
        SessionStatus.InProgress => "Interrupted",
        _ => Model.Status.ToString(),
    };
    public bool CanUndo => Model.CanUndo;
    public IEnumerable<string> Lines => Model.Entries.Select(e =>
            $"{e.DisplayName}: {e.BeforeDisplay} → {e.AfterDisplay} ({e.State}){(e.Error is null ? "" : " — " + e.Error)}")
        .Concat(Model.Notes);
}

public sealed class MainViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly IDialogService _dialogs;
    private SystemSnapshot? _snapshot;
    private bool _allowChanges;
    private bool _advanced;
    private bool _busy;
    private string _status = "Ready. SafeFrame is in analysis-only mode.";
    private string _search = "";
    private PerformanceSample? _baseline;
    private PerformanceSample? _after;

    public MainViewModel(AppServices services, IDialogService dialogs)
    {
        _services = services;
        _dialogs = dialogs;
        RecommendationsView = CollectionViewSource.GetDefaultView(Recommendations);
        RecommendationsView.Filter = o => o is RecommendationItem r && Matches(r);

        ScanCommand = new RelayCommand(async _ => await ScanAsync(), _ => !IsBusy);
        PreviewCommand = new RelayCommand(async p => { if (p is RecommendationItem r) await PreviewAndApplyAsync(r.Model); }, _ => !IsBusy);
        OpenSettingsCommand = new RelayCommand(p => OpenSettings(p as RecommendationItem));
        UndoCommand = new RelayCommand(async p => { if (p is HistoryItem h) await UndoAsync(h); }, _ => !IsBusy);
        EmergencyCommand = new RelayCommand(async _ => await EmergencyAsync(), _ => !IsBusy);
        RestoreDefaultsCommand = new RelayCommand(async _ => await RestoreDefaultsAsync(), _ => !IsBusy && Snapshot is not null);
        BaselineCommand = new RelayCommand(async _ => await MeasureAsync(baseline: true), _ => !IsBusy);
        AfterCommand = new RelayCommand(async _ => await MeasureAsync(baseline: false), _ => !IsBusy && _baseline is not null);
        Games = new GamesViewModel(services, dialogs, () => Snapshot?.Environment ?? new EnvironmentFlags(), RefreshHistory);
        OpenDataFolderCommand = new RelayCommand(_ => Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { _services.DataDirectory }, UseShellExecute = false }));
        RestorePointCommand = new RelayCommand(async _ => await CreateRestorePointAsync(), _ => !IsBusy);
        Services = new ServicesViewModel(services, dialogs, () => Snapshot, PreviewAndApplyAsync, () => AdvancedView);
        Startup = new StartupViewModel(services, PreviewAndApplyAsync);
        Frames = new FramesViewModel(services, dialogs);
        CheckUpdatesCommand = new RelayCommand(async _ => await CheckUpdatesAsync(), _ => !IsBusy);
        InstallUpdateCommand = new RelayCommand(async _ => await InstallUpdateAsync(), _ => !IsBusy && _update is not null);
        PrepareUninstallCommand = new RelayCommand(async _ => await PrepareUninstallAsync(), _ => !IsBusy);
    }

    private Core.Updates.UpdateManifest? _update;
    private string _updateStatus = "SafeFrame only checks for updates when you click the button. The request contains no personal or hardware information.";
    public string UpdateStatus { get => _updateStatus; private set => Set(ref _updateStatus, value); }
    public string VersionText => $"Version {SafeFrame.Windows.Updates.UpdateConfig.CurrentVersion}";
    public RelayCommand CheckUpdatesCommand { get; }
    public RelayCommand InstallUpdateCommand { get; }
    public RelayCommand PrepareUninstallCommand { get; }

    private async Task CheckUpdatesAsync()
    {
        await Busy("Checking for updates…", async () =>
        {
            var r = await _services.Updates.CheckAsync(CancellationToken.None);
            _update = r.Available ? r.Manifest : null;
            UpdateStatus = r.Message + (r.Available && !string.IsNullOrWhiteSpace(r.Manifest!.Notes) ? "\n\n" + r.Manifest.Notes : "");
            Status = r.Message;
        });
    }

    private async Task InstallUpdateAsync()
    {
        if (_update is not { } m) return;
        if (!_dialogs.Confirm("Install update?",
                $"Download SafeFrame {m.Version} ({m.Size / 1048576.0:0.0} MB) from {new Uri(m.InstallerUrl).Host}?\n\n" +
                "SafeFrame checks the download against the signed update information and the publisher signature before starting Windows Installer, which will ask for administrator approval. Your history and settings are kept."))
            return;
        await Busy("Downloading and verifying the update…", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "SafeFrame-update");
            try
            {
                var msi = await _services.Updates.DownloadAsync(m, dir, CancellationToken.None);
                SafeFrame.Windows.Updates.UpdateService.LaunchInstaller(msi, m);
                Status = "Update verified; Windows Installer started.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or TaskCanceledException)
            {
                _dialogs.Info("Update not installed", ex.Message);
                Status = "Update not installed: " + ex.Message;
            }
        });
    }

    private async Task PrepareUninstallAsync()
    {
        if (!_dialogs.Confirm("Prepare to uninstall",
                "SafeFrame will restore temporary Game Mode changes, remove its sign-in entry, and keep a copy of your change history and logs.\n\nContinue?"))
            return;
        bool restoreAll = _dialogs.Confirm("Also undo lasting changes?",
            "Do you also want to undo the lasting changes SafeFrame made (power plan, services, startup apps), like Emergency Recovery?\n\n" +
            "Choose No to keep them; they'll be listed so you know what stays changed.");
        await Busy("Preparing to uninstall…", async () =>
        {
            Games.Shutdown(); // stop Game Mode first so it can't re-apply anything
            Core.Maintenance.UninstallReport r;
            try { r = await Task.Run(() => Core.Maintenance.UninstallCleanup.Run(_services.Changes, _services.Recovery, _services.DataDirectory, restoreAll, DateTimeOffset.Now)); }
            finally { _services.Broker.Close(); }
            RefreshHistory();
            _dialogs.Info("Ready to uninstall", r.Summary + (r.ArchiveFolder is null ? "" : $"\n\nA copy is in {r.ArchiveFolder}") +
                "\n\nYou can now uninstall SafeFrame from Settings › Apps.");
            Status = "Ready to uninstall.";
        });
    }

    public FramesViewModel Frames { get; }

    public GamesViewModel Games { get; }
    public ServicesViewModel Services { get; }
    public StartupViewModel Startup { get; }
    public RelayCommand RestorePointCommand { get; }

    // ---------- bindable state ----------
    public SystemSnapshot? Snapshot { get => _snapshot; private set { Set(ref _snapshot, value); OnPropertyChanged(nameof(HasSnapshot)); } }
    public bool HasSnapshot => Snapshot is not null;
    public ObservableCollection<RecommendationItem> Recommendations { get; } = new();
    public ICollectionView RecommendationsView { get; }
    public ObservableCollection<HistoryItem> History { get; } = new();
    public ObservableCollection<MetricComparison> Comparison { get; } = new();
    public ObservableCollection<string> Warnings { get; } = new();
    public ObservableCollection<string> SystemLines { get; } = new();

    public bool AllowChanges
    {
        get => _allowChanges;
        set
        {
            if (value && !_allowChanges &&
                !_dialogs.Confirm("Allow changes for this session?",
                    "SafeFrame will still show a preview and ask before every change, and every change can be undone from History.\n\nTurn off analysis-only mode?"))
            {
                OnPropertyChanged();
                return;
            }
            if (Set(ref _allowChanges, value))
            {
                OnPropertyChanged(nameof(ModeBanner));
                RebuildRecommendations();
            }
        }
    }

    public string ModeBanner => AllowChanges
        ? "Changes allowed this session — you will still see a preview and confirm each change."
        : "Analysis-only mode: SafeFrame will not change anything.";

    public bool AdvancedView { get => _advanced; set { if (Set(ref _advanced, value)) Services.ApplyViewMode(); } }
    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); } // Set() also refreshes command states
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Search { get => _search; set { if (Set(ref _search, value)) RecommendationsView.Refresh(); } }
    public string BaselineText => _baseline is null ? "No baseline yet." : Describe(_baseline);
    public string AfterText => _after is null ? "Not measured yet." : Describe(_after);
    public string DataDirectory => _services.DataDirectory;

    public RelayCommand ScanCommand { get; }
    public RelayCommand PreviewCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand UndoCommand { get; }
    public RelayCommand EmergencyCommand { get; }
    public RelayCommand RestoreDefaultsCommand { get; }
    public RelayCommand BaselineCommand { get; }
    public RelayCommand AfterCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }

    // ---------- operations ----------
    public async Task ScanAsync()
    {
        await Busy("Scanning this PC (read-only)…", async () =>
        {
            Snapshot = await _services.Probe.CaptureAsync();
            RebuildSystemLines();
            RebuildRecommendations();
            RefreshHistory();
            await Services.RefreshAsync();
            await Startup.RefreshAsync();
            Status = $"Scan finished at {Snapshot.TakenAt.LocalDateTime:t}. Nothing was changed.";
        });
    }

    private SafetyContext Context => new(Snapshot?.Environment ?? new EnvironmentFlags(), AllowChanges);

    /// <summary>Shared preview → confirm → journaled apply used by every page.</summary>
    public async Task PreviewAndApplyAsync(Recommendation rec)
    {
        var decision = SafetyPolicy.Evaluate(rec, Context);
        var item = new RecommendationItem(rec, decision);
        if (!_dialogs.ShowPreview(item, decision, out var extraOk)) { Status = "Cancelled. Nothing was changed."; return; }

        await Busy("Applying (journaled, will roll back on any error)…", async () =>
        {
            ChangeSession session;
            try { session = await Task.Run(() => _services.Changes.Apply(rec, Context, extraOk)); }
            catch (ChangeRejectedException ex) { _dialogs.Info("Not applied", ex.Message); Status = "Not applied: " + ex.Message; return; }
            finally { _services.Broker.Close(); } // the elevated helper (if any) exits now

            Snapshot = await _services.Probe.CaptureAsync();
            RebuildSystemLines();
            RebuildRecommendations();
            RefreshHistory();
            var msg = session.Status == SessionStatus.Applied
                ? "Done. You can undo this at any time from History.\n\nTip: measure performance again on the Performance page to see whether it made a measurable difference."
                : $"The change could not be completed and was {(session.Status == SessionStatus.RolledBack ? "rolled back" : "only partly rolled back")}.\n\n{string.Join("\n", session.Notes)}";
            Status = $"{rec.Title}: {session.Status}";
            _dialogs.Info(session.Status == SessionStatus.Applied ? "Applied" : "Not applied", msg);
        });
    }

    private async Task UndoAsync(HistoryItem h)
    {
        if (!_dialogs.Confirm("Undo this change?", string.Join("\n", h.Lines) + "\n\nRestore the original values?")) return;
        await Busy("Undoing…", async () =>
        {
            try
            {
                var s = await Task.Run(() => _services.Changes.Undo(h.Model.Id));
                Status = $"Undo: {s.Status}";
                if (s.Status != SessionStatus.Undone)
                    _dialogs.Info("Partly undone", string.Join("\n", new HistoryItem(s).Lines));
            }
            catch (ChangeRejectedException ex) { _dialogs.Info("Undo", ex.Message); }
            finally { _services.Broker.Close(); }
            await RescanQuietAsync();
        });
    }

    private async Task EmergencyAsync()
    {
        if (!_dialogs.Confirm("Emergency Recovery",
                "This restores every setting SafeFrame has changed to the value it had before SafeFrame changed it — even if you changed it again afterwards.\n\nContinue?"))
            return;
        await Busy("Restoring everything SafeFrame changed…", async () =>
        {
            IReadOnlyList<ChangeSession> r;
            try { r = await Task.Run(() => _services.Changes.EmergencyRecovery()); }
            finally { _services.Broker.Close(); }
            Status = r.Count == 0 ? "Nothing to restore." : $"Emergency Recovery processed {r.Count} session(s).";
            _dialogs.Info("Emergency Recovery", r.Count == 0 ? "SafeFrame has no changes in effect."
                : string.Join("\n", r.Select(s => $"{s.Title}: {s.Status}")));
            await RescanQuietAsync();
        });
    }

    private async Task RestoreDefaultsAsync()
    {
        if (Snapshot is null) return;
        var rec = DefaultsProvider.RestorePowerDefault(Snapshot);
        if (rec is null) { _dialogs.Info("Restore defaults", "Settings SafeFrame manages are already at Windows defaults."); return; }
        await PreviewAndApplyAsync(rec);
    }

    private async Task CreateRestorePointAsync()
    {
        if (!_dialogs.Confirm("Create a restore point?",
                "Windows will save a System Restore point you can return to from Windows recovery options.\n\n" +
                "This needs administrator approval (a Windows prompt will appear). Windows creates at most one restore point per 24 hours and skips the request otherwise.\n\nContinue?"))
            return;
        await Busy("Asking Windows to create a restore point…", async () =>
        {
            Core.Privileged.RestorePointResult r;
            try { r = await Task.Run(() => _services.RestorePoints.Create("SafeFrame manual restore point")); }
            finally { _services.Broker.Close(); }
            Status = r.Note;
            _dialogs.Info("Restore point", r.Note);
        });
    }

    private async Task MeasureAsync(bool baseline)
    {
        await Busy("Measuring for 5 seconds — keep the PC in the same state for both measurements…", async () =>
        {
            var s = await _services.Sampler.SampleAsync(TimeSpan.FromSeconds(5), baseline ? "baseline" : "after");
            if (baseline) { _baseline = s; _after = null; Comparison.Clear(); }
            else
            {
                _after = s;
                Comparison.Clear();
                foreach (var m in PerformanceComparer.Compare(_baseline!, s)) Comparison.Add(m);
            }
            OnPropertyChanged(nameof(BaselineText));
            OnPropertyChanged(nameof(AfterText));
            Status = "Measurement complete.";
        });
    }

    private void OpenSettings(RecommendationItem? item)
    {
        var uri = item?.Model.SettingsUri;
        // Only ms-settings: URIs produced by our own rules are opened; never arbitrary strings.
        if (uri is null || !uri.StartsWith("ms-settings:", StringComparison.Ordinal) || uri.Any(char.IsWhiteSpace)) return;
        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    // ---------- helpers ----------
    private async Task RescanQuietAsync()
    {
        Snapshot = await _services.Probe.CaptureAsync();
        RebuildSystemLines();
        RebuildRecommendations();
        RefreshHistory();
    }

    public void RefreshHistory()
    {
        History.Clear();
        foreach (var s in _services.Changes.History()) History.Add(new HistoryItem(s));
    }

    private void RebuildRecommendations()
    {
        Recommendations.Clear();
        if (Snapshot is null) return;
        foreach (var r in _services.Recommendations.Evaluate(Snapshot))
            Recommendations.Add(new RecommendationItem(r, SafetyPolicy.Evaluate(r, Context)));
    }

    private void RebuildSystemLines()
    {
        SystemLines.Clear(); Warnings.Clear();
        if (Snapshot is not { } s) return;
        SystemLines.Add($"Windows: {s.Os.ProductName} {s.Os.DisplayVersion} (build {s.Os.Build})");
        SystemLines.Add($"Processor: {s.Cpu.Name} — {s.Cpu.PhysicalCores} cores, {s.Cpu.LogicalProcessors} threads");
        foreach (var g in s.Gpus) SystemLines.Add($"Graphics: {g.Name} (driver {g.DriverVersion}{(g.DriverDate is { } d ? $", {d:d}" : "")})");
        SystemLines.Add($"Memory: {s.Memory.TotalGiB:0.0} GB ({s.Memory.LoadPercent}% in use)");
        foreach (var d in s.Drives)
            SystemLines.Add($"Drive {d.Name} {d.Media}: {d.FreeBytes / 1e9:0} GB free of {d.TotalBytes / 1e9:0} GB{(d.IsSystemDrive ? " (Windows)" : "")}");
        SystemLines.Add($"Power plan: {s.Power.ActiveScheme?.Name ?? "unknown"}{(s.Environment.HasBattery ? (s.Environment.OnBattery ? " — on battery" : " — plugged in") : "")}");
        SystemLines.Add($"Background: {s.ProcessCount} processes, {s.Services.Running} of {s.Services.Total} services running, {s.StartupItems.Count} startup programs");
        var e = s.Environment;
        if (!e.IsAdmin) Warnings.Add("Running as a standard user (recommended). Service and all-users startup changes ask for administrator approval each time.");
        if (e.IsManagedDevice) Warnings.Add("Managed device detected — changes are disabled.");
        if (e.IsVirtualMachine) Warnings.Add("Virtual machine detected — hardware/power changes are disabled.");
        if (!e.IsSupportedOs) Warnings.Add("Unsupported Windows version — analysis only.");
        if (e.OnBattery) Warnings.Add("On battery — performance power changes are disabled.");
        foreach (var w in s.ProbeWarnings) Warnings.Add(w);
    }

    private bool Matches(RecommendationItem r) =>
        string.IsNullOrWhiteSpace(Search) ||
        r.Title.Contains(Search, StringComparison.CurrentCultureIgnoreCase) ||
        r.Explanation.Contains(Search, StringComparison.CurrentCultureIgnoreCase) ||
        r.Category.Contains(Search, StringComparison.CurrentCultureIgnoreCase);

    private static string Describe(PerformanceSample s) =>
        $"{s.TakenAt.LocalDateTime:T}: CPU {s.CpuPercent}% · memory {s.MemoryLoadPercent}% · {s.ProcessCount} processes";

    private async Task Busy(string message, Func<Task> work)
    {
        if (IsBusy) return;
        IsBusy = true;
        Status = message;
        try { await work(); }
        catch (Exception ex)
        {
            _services.Log.Write("ui.error", new Dictionary<string, object?> { ["type"] = ex.GetType().Name, ["message"] = ex.Message });
            Status = "Something went wrong: " + ex.Message;
            _dialogs.Info("Error", ex.Message);
        }
        finally { IsBusy = false; }
    }
}
