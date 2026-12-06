using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using SafeFrame.Core.Analysis;
using SafeFrame.Core.Recommendations;
using SafeFrame.Core.Services;
using SafeFrame.Core.Startup;
using SafeFrame.Windows;

namespace SafeFrame.App.ViewModels;

public sealed class ServiceRow
{
    public ServiceRow(ServiceInfo info)
    {
        Model = info;
        Classification = ServiceCatalog.Classify(info);
        Targets = Classification.AllowedTargets.Where(t => t != info.StartType).OrderBy(t => t).ToList();
    }

    public ServiceInfo Model { get; }
    public ServiceClassification Classification { get; }
    public IReadOnlyList<ServiceStartType> Targets { get; }
    public ServiceStartType? SelectedTarget { get; set; }

    public string Name => Model.Name;
    public string DisplayName => string.IsNullOrEmpty(Model.DisplayName) ? Model.Name : Model.DisplayName;
    public string State => Model.State.ToString();
    public string StartType => ServiceText.Pretty(Model.StartType);
    public string Risk => Classification.Risk switch
    {
        ServiceRisk.Locked => "Locked",
        ServiceRisk.Unknown => "Unknown — leave as is",
        ServiceRisk.Medium => "Changeable (medium risk)",
        _ => "Changeable (low risk)",
    };
    public bool IsChangeable => Classification.IsChangeable;
    public string Purpose => Classification.Purpose;
    public string Recommendation => Classification.Recommendation;
    public string Impact => Classification.Impact;
    public string Dependencies =>
        (Model.DependsOn.Count == 0 ? "Depends on nothing." : "Depends on: " + string.Join(", ", Model.DependsOn) + ".") + " " +
        (Model.Dependents.Count == 0 ? "Nothing depends on it." : "Needed by: " + string.Join(", ", Model.Dependents) + ".");
}

/// <summary>Searchable service list. Basic view shows only allowlisted services; Advanced shows everything.</summary>
public sealed class ServicesViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly IDialogService _dialogs;
    private readonly Func<SystemSnapshot?> _snapshot;
    private readonly Func<Recommendation, Task> _apply;
    private readonly Func<bool> _advanced;
    private List<ServiceInfo> _all = new();
    private string _search = "";
    private string _status = "Not loaded yet.";
    private ServiceRow? _selected;

    public ServicesViewModel(AppServices services, IDialogService dialogs, Func<SystemSnapshot?> snapshot,
        Func<Recommendation, Task> apply, Func<bool> advanced)
    {
        _services = services;
        _dialogs = dialogs;
        _snapshot = snapshot;
        _apply = apply;
        _advanced = advanced;
        View = CollectionViewSource.GetDefaultView(Rows);
        View.Filter = o => o is ServiceRow r && (_advanced() || r.IsChangeable) &&
            (string.IsNullOrWhiteSpace(Search) || r.DisplayName.Contains(Search, StringComparison.CurrentCultureIgnoreCase) ||
             r.Name.Contains(Search, StringComparison.CurrentCultureIgnoreCase));
        RefreshCommand = new RelayCommand(async _ => await RefreshAsync());
        PreviewCommand = new RelayCommand(async _ => await PreviewAsync(), _ => Selected is { IsChangeable: true, SelectedTarget: not null });
    }

    public ObservableCollection<ServiceRow> Rows { get; } = new();
    public ICollectionView View { get; }
    public string Search { get => _search; set { if (Set(ref _search, value)) View.Refresh(); } }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public ServiceRow? Selected { get => _selected; set { if (Set(ref _selected, value)) OnPropertyChanged(nameof(HasSelection)); } }
    public bool HasSelection => Selected is not null;
    public RelayCommand RefreshCommand { get; }
    public RelayCommand PreviewCommand { get; }

    public void ApplyViewMode() => View.Refresh();

    public async Task RefreshAsync()
    {
        Status = "Reading services (read-only)…";
        var keep = Selected?.Name;
        _all = (await Task.Run(() => _services.Services.List())).ToList();
        Rows.Clear();
        foreach (var s in _all) Rows.Add(new ServiceRow(s));
        Selected = keep is null ? null : Rows.FirstOrDefault(r => r.Name == keep);
        View.Refresh();
        Status = $"{_all.Count} services. {Rows.Count(r => r.IsChangeable)} can be changed by SafeFrame; everything else is locked or left as is.";
    }

    private async Task PreviewAsync()
    {
        if (Selected is not { SelectedTarget: { } target } row) return;
        var snap = _snapshot();
        var context = snap is null ? null : new ServiceContext(
            snap.Drives.FirstOrDefault(d => d.IsSystemDrive)?.Media is MediaKind.Ssd or MediaKind.Nvme,
            snap.Memory.TotalGiB);
        var plan = ServicePlanner.Plan(row.Model, target, _all, context);
        if (!plan.Allowed || plan.Recommendation is null) { _dialogs.Info("Not available", plan.Reason); return; }
        await _apply(plan.Recommendation);
        await RefreshAsync();
    }
}

public sealed class StartupRow
{
    public StartupRow(StartupEntry e)
    {
        Model = e;
        Classification = StartupClassifier.Classify(e);
    }

    public StartupEntry Model { get; }
    public StartupClassification Classification { get; }
    public string Name => Model.Name;
    public string Command => Model.Command;
    public string Scope => Model.Location switch
    {
        StartupLocation.CurrentUserRun => "You (Run)",
        StartupLocation.CurrentUserStartupFolder => "You (Startup folder)",
        StartupLocation.LocalMachineRun => "All users (Run)",
        StartupLocation.LocalMachineRun32 => "All users (Run, 32-bit)",
        _ => "All users (Startup folder)",
    };
    public string State => Model.Enabled ? "On" : "Off";
    public string Note => Classification.Note + (Model.NeedsAdmin ? " Changing it needs administrator approval." : "");
    public string Action => Model.Enabled ? (Classification.Risk == StartupRisk.Locked ? "Locked" : "Turn off…") : "Turn on…";
    public bool CanToggle => Model.Enabled ? Classification.Risk != StartupRisk.Locked : true;
}

/// <summary>Startup apps via Windows' own StartupApproved switch (same as Task Manager). Entries are never deleted.</summary>
public sealed class StartupViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly Func<Recommendation, Task> _apply;
    private string _status = "Not loaded yet.";

    public StartupViewModel(AppServices services, Func<Recommendation, Task> apply)
    {
        _services = services;
        _apply = apply;
        RefreshCommand = new RelayCommand(async _ => await RefreshAsync());
        ToggleCommand = new RelayCommand(async p => { if (p is StartupRow r) await ToggleAsync(r); });
    }

    public ObservableCollection<StartupRow> Rows { get; } = new();
    public string Status { get => _status; private set => Set(ref _status, value); }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand ToggleCommand { get; }

    public async Task RefreshAsync()
    {
        var list = await Task.Run(() => _services.Startup.List());
        Rows.Clear();
        foreach (var e in list) Rows.Add(new StartupRow(e));
        Status = $"{list.Count} startup programs, {list.Count(e => e.Enabled)} turned on.";
    }

    private async Task ToggleAsync(StartupRow row)
    {
        if (!row.CanToggle) return;
        var rec = StartupClassifier.Plan(row.Model, enable: !row.Model.Enabled, DateTime.UtcNow);
        if (rec is null) return;
        await _apply(rec);
        await RefreshAsync();
    }
}
