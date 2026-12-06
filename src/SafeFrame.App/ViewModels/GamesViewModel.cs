using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using SafeFrame.Core.Analysis;
using SafeFrame.Core.GameMode;
using SafeFrame.Core.Games;
using SafeFrame.Windows;

namespace SafeFrame.App.ViewModels;

public sealed class DetectedGameItem
{
    public DetectedGameItem(DetectedGame g, bool hasProfile) { Model = g; HasProfile = hasProfile; }
    public DetectedGame Model { get; }
    public bool HasProfile { get; }
    public string Name => Model.Name;
    public string Source => Model.Source.ToString();
    public string Folder => Model.InstallDirectory;
    public string Action => HasProfile ? "Profile exists" : "Create profile…";
}

public sealed class ProfileItem : ObservableObject
{
    private bool _enabled;
    private bool _boost;
    private bool _power;
    private string _apps;

    public ProfileItem(GameProfile p)
    {
        Model = p;
        _enabled = p.Enabled;
        _boost = p.Priority == PriorityBoost.AboveNormal;
        _power = p.UseHighPerformancePower;
        _apps = string.Join(", ", p.DeprioritizeApps);
    }

    public GameProfile Model { get; }
    public string Name => Model.Name;
    public string Executable => Model.ExecutablePath;
    public string Identity => $"SHA-256 {Model.Sha256[..Math.Min(16, Model.Sha256.Length)]}… · " +
                              (Model.Signer is null ? "not signed" : "signed by " + Model.Signer);
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public bool BoostPriority { get => _boost; set { if (Set(ref _boost, value)) OnPropertyChanged(nameof(Preview)); } }
    public bool UseHighPerformancePower { get => _power; set { if (Set(ref _power, value)) OnPropertyChanged(nameof(Preview)); } }
    public string AppsText { get => _apps; set { if (Set(ref _apps, value)) OnPropertyChanged(nameof(Preview)); } }

    public IEnumerable<string> AppList =>
        AppsText.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Plain-language preview of what Game Mode will do for this game.</summary>
    public string Preview
    {
        get
        {
            var lines = new List<string>();
            if (BoostPriority) lines.Add($"• Raise {Name}'s priority from Normal to Above normal (only if it is at Normal).");
            foreach (var a in AppList) lines.Add($"• Lower {a}'s priority from Normal to Below normal while you play.");
            if (UseHighPerformancePower) lines.Add("• Switch to the High performance power plan while plugged in (skipped if this PC doesn't have it).");
            if (lines.Count == 0) return "This profile makes no changes.";
            lines.Add("Everything is restored when the game closes. Nothing is closed, suspended or deleted, and game files are never modified.");
            return string.Join("\n", lines);
        }
    }
}

public sealed class GamesViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly IDialogService _dialogs;
    private readonly GameModeController _controller;
    private readonly DispatcherTimer _timer;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private bool _gameModeEnabled;
    private string _gameModeStatus = "Game Mode is off.";
    private string _libraryStatus = "";
    private bool _busy;

    public GamesViewModel(AppServices services, IDialogService dialogs, Func<EnvironmentFlags> environment, Action historyChanged)
    {
        _services = services;
        _dialogs = dialogs;
        _controller = services.CreateGameMode(environment);
        HistoryChanged = historyChanged;
        _gameModeEnabled = services.Profiles.Settings().Enabled;

        ScanLibraryCommand = new RelayCommand(async _ => await ScanLibraryAsync(), _ => !_busy);
        CreateProfileCommand = new RelayCommand(p => { if (p is DetectedGameItem d && !d.HasProfile) CreateProfile(d.Model); });
        AddManualCommand = new RelayCommand(_ => CreateProfile(null));
        SaveProfileCommand = new RelayCommand(p => { if (p is ProfileItem i) SaveProfile(i); });
        RemoveProfileCommand = new RelayCommand(p => { if (p is ProfileItem i) RemoveProfile(i); });
        RepinCommand = new RelayCommand(p => { if (p is ProfileItem i) Repin(i); });
        RestoreNowCommand = new RelayCommand(async _ => await RestoreNowAsync());

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Clamp(services.Profiles.Settings().PollSeconds, 1, 30)) };
        _timer.Tick += async (_, _) => await TickAsync();
        LoadProfiles();
    }

    /// <summary>Starts watching if Game Mode is on. Call only after startup recovery has finished.</summary>
    public void StartIfEnabled()
    {
        if (_gameModeEnabled && !_timer.IsEnabled) { _timer.Start(); _ = TickAsync(); }
    }

    private Action HistoryChanged { get; }

    public ObservableCollection<DetectedGameItem> Detected { get; } = new();
    public ObservableCollection<ProfileItem> Profiles { get; } = new();
    public string LibraryStatus { get => _libraryStatus; private set => Set(ref _libraryStatus, value); }
    public string GameModeStatus { get => _gameModeStatus; private set => Set(ref _gameModeStatus, value); }

    public bool GameModeEnabled
    {
        get => _gameModeEnabled;
        set
        {
            if (value == _gameModeEnabled) return;
            if (value)
            {
                var enabledProfiles = Profiles.Where(p => p.Enabled).ToList();
                var summary = enabledProfiles.Count == 0
                    ? "You have no enabled game profiles yet, so nothing will change until you add one."
                    : string.Join("\n\n", enabledProfiles.Select(p => $"{p.Name}:\n{p.Preview}"));
                var signIn = _services.Recovery is null ? "" :
                    "\n\nWhile a game is running, SafeFrame also adds a sign-in entry (HKCU Run: \"SafeFrameRecovery\") so changes are restored even if the PC restarts. It removes it afterwards.";
                if (!_dialogs.Confirm("Turn on Game Mode?",
                        "When a game with a profile starts, SafeFrame will automatically make these temporary changes:\n\n" + summary + signIn +
                        "\n\nYou can turn Game Mode off or press \"Restore now\" at any time."))
                {
                    OnPropertyChanged();
                    return;
                }
            }
            _gameModeEnabled = value;
            var s = _services.Profiles.Settings();
            s.Enabled = value;
            _services.Profiles.SaveSettings(s);
            OnPropertyChanged();
            if (value) { _timer.Start(); _ = TickAsync(); }
            else { _timer.Stop(); _ = RestoreNowAsync(); }
        }
    }

    public RelayCommand ScanLibraryCommand { get; }
    public RelayCommand CreateProfileCommand { get; }
    public RelayCommand AddManualCommand { get; }
    public RelayCommand SaveProfileCommand { get; }
    public RelayCommand RemoveProfileCommand { get; }
    public RelayCommand RepinCommand { get; }
    public RelayCommand RestoreNowCommand { get; }

    public async Task ScanLibraryAsync()
    {
        _busy = true;
        LibraryStatus = "Looking for installed games (reading launcher lists only)…";
        try
        {
            var result = await Task.Run(_services.Library.Scan);
            var existing = _services.Profiles.Profiles().Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Detected.Clear();
            foreach (var g in result.Games) Detected.Add(new DetectedGameItem(g, existing.Contains(g.Id)));
            LibraryStatus = $"Found {result.Games.Count} game(s) in Steam, Epic Games and GOG." +
                            (result.Warnings.Count > 0 ? " " + string.Join(" ", result.Warnings) : "");
        }
        finally
        {
            _busy = false;
            RefreshCommands(); // re-enable "Scan" without waiting for input
        }
    }

    /// <summary>Stops Game Mode and restores its changes. Called when the app closes.</summary>
    public void Shutdown()
    {
        _timer.Stop();
        _tickGate.Wait(TimeSpan.FromSeconds(5));
        try { _controller.Stop(); }
        finally { _tickGate.Release(); }
    }

    private async Task TickAsync()
    {
        if (!await _tickGate.WaitAsync(0)) return;
        try
        {
            var before = _controller.Status;
            var status = await Task.Run(_controller.Tick);
            GameModeStatus = status.Message;
            if (status.SessionId != before.SessionId || status.State != before.State) HistoryChanged();
        }
        catch (Exception ex)
        {
            GameModeStatus = "Game Mode error: " + ex.Message;
            _services.Log.Write("gamemode.error", new Dictionary<string, object?> { ["type"] = ex.GetType().Name, ["message"] = ex.Message });
        }
        finally { _tickGate.Release(); }
    }

    private async Task RestoreNowAsync()
    {
        await _tickGate.WaitAsync();
        try
        {
            await Task.Run(_controller.Stop);
            GameModeStatus = _gameModeEnabled ? "Restored. Watching for games again." : "Game Mode is off. Any temporary changes were restored.";
            HistoryChanged();
        }
        finally { _tickGate.Release(); }
    }

    private void CreateProfile(DetectedGame? game)
    {
        var initial = game?.ExecutablePath is { } exe ? Path.GetDirectoryName(exe) : game?.InstallDirectory;
        var path = game?.ExecutablePath ?? _dialogs.PickExecutable(initial,
            game is null ? "Choose the game's .exe file" : $"Choose the main .exe for {game.Name}");
        if (path is null) return;
        try
        {
            var p = _services.Profiles.AddOrUpdate(game?.Id ?? "", game?.Name ?? "", game?.Source ?? GameSource.Manual, path);
            LoadProfiles();
            _dialogs.Info("Profile created",
                $"{p.Name} was added.\n\n{p.ExecutablePath}\n{(p.Signer is null ? "This program is not digitally signed." : "Signed by " + p.Signer)}\n\n" +
                "SafeFrame remembers this exact file. If it changes (for example after a game update), Game Mode pauses for it until you re-approve it.\n\n" +
                "Default: raise the game's priority to Above normal while it runs. Adjust the profile on the Game Profiles page.");
            if (Detected.Count > 0) _ = ScanLibraryAsync();
        }
        catch (ProfileRejectedException ex) { _dialogs.Info("Can't add this game", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _dialogs.Info("Can't read this file", ex.Message); }
    }

    private void SaveProfile(ProfileItem i)
    {
        try
        {
            _services.Profiles.UpdateOptions(i.Model.Id, i.Enabled,
                i.BoostPriority ? PriorityBoost.AboveNormal : PriorityBoost.None, i.UseHighPerformancePower, i.AppList);
            LoadProfiles();
            _dialogs.Info("Saved", "Profile saved. Changes take effect the next time the game starts.");
        }
        catch (ProfileRejectedException ex) { _dialogs.Info("Not saved", ex.Message); }
    }

    private void RemoveProfile(ProfileItem i)
    {
        if (!_dialogs.Confirm("Remove profile?", $"Remove the profile for {i.Name}? The game itself is not affected.")) return;
        _services.Profiles.Remove(i.Model.Id);
        LoadProfiles();
    }

    private void Repin(ProfileItem i)
    {
        if (!_dialogs.Confirm("Re-approve this program?",
                $"Use the current version of\n{i.Executable}\nfor {i.Name}? Only do this if you just updated the game.")) return;
        try { _services.Profiles.Repin(i.Model.Id); LoadProfiles(); }
        catch (Exception ex) when (ex is ProfileRejectedException or IOException or UnauthorizedAccessException) { _dialogs.Info("Couldn't re-approve", ex.Message); }
    }

    private void LoadProfiles()
    {
        Profiles.Clear();
        foreach (var p in _services.Profiles.Profiles().OrderBy(p => p.Name)) Profiles.Add(new ProfileItem(p));
    }
}
