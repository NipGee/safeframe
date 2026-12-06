using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using SafeFrame.Core.Benchmarking;
using SafeFrame.Core.Privileged;
using SafeFrame.Windows;
using SafeFrame.Windows.Benchmarking;

namespace SafeFrame.App.ViewModels;

public sealed record TargetItem(int ProcessId, string Name, string Title)
{
    public string Display => string.IsNullOrWhiteSpace(Title) ? Name : $"{Name} — {Title}";
}

public sealed class CaptureItem
{
    public CaptureItem(BenchmarkCapture c) => Model = c;
    public BenchmarkCapture Model { get; }
    public string When => Model.TakenAt.LocalDateTime.ToString("g");
    public string Label => Model.Label;
    public string Application => Model.Application;
    public string Summary
    {
        get
        {
            var s = Model.Segments;
            if (s.Count == 0) return "";
            return $"avg {s.Average(x => x.AverageFps):0.0} fps · 1% low {s.Average(x => x.OnePercentLowFps):0.0} · " +
                   $"p99 {s.Average(x => x.P99FrameTimeMs):0.0} ms · {s.Sum(x => x.Frames):N0} frames in {s.Count} segments" +
                   (s.All(x => x.GpuBoundShare is not null) ? $" · GPU-bound {s.Average(x => x.GpuBoundShare!.Value):P0}" : "") +
                   (string.IsNullOrEmpty(Model.Notes) ? "" : " · " + Model.Notes);
        }
    }
}

public sealed class ComparisonRow
{
    public ComparisonRow(FrameComparison c) => Model = c;
    public FrameComparison Model { get; }
    public string Metric => Model.Name;
    public string Baseline => Fmt(Model.BaselineMean, Model.BaselineCi, Model.Unit);
    public string After => Fmt(Model.AfterMean, Model.AfterCi, Model.Unit);
    public string Change => $"{Model.Delta:+0.0;-0.0;0.0} {Model.Unit} ({Model.DeltaPercent:+0.0;-0.0;0.0}%)";
    public string Result => Model.VerdictText;
    private static string Fmt(double m, double ci, string unit) => double.IsNaN(ci) ? $"{m:0.0} {unit}" : $"{m:0.0} ± {ci:0.0} {unit}";
}

/// <summary>Frame-time measurement with PresentMon: capture, store, compare with confidence intervals.</summary>
public sealed class FramesViewModel : ObservableObject
{
    public const string DownloadPage = "https://github.com/GameTechDev/PresentMon/releases";

    private readonly AppServices _services;
    private readonly IDialogService _dialogs;
    private PresentMonTool? _tool;
    private string _toolStatus = "Checking for PresentMon…";
    private TargetItem? _target;
    private string _label = "Baseline";
    private int _duration = 60;
    private int _delay = 10;
    private bool _measuring;
    private string _status = "";
    private string? _application;
    private string? _hint;

    public FramesViewModel(AppServices services, IDialogService dialogs)
    {
        _services = services;
        _dialogs = dialogs;
        Rows.CollectionChanged += (_, _) => OnPropertyChanged(nameof(NeedsMeasurements));
        LocateCommand = new RelayCommand(_ => Locate(), _ => !IsMeasuring);
        DownloadPageCommand = new RelayCommand(_ => Process.Start(new ProcessStartInfo(DownloadPage) { UseShellExecute = true }));
        RefreshTargetsCommand = new RelayCommand(_ => RefreshTargets(), _ => !IsMeasuring);
        MeasureCommand = new RelayCommand(async _ => await MeasureAsync(), _ => !IsMeasuring && HasTool && Target is not null);
        DeleteCommand = new RelayCommand(p => Delete(p as CaptureItem), _ => !IsMeasuring);
        ExportCommand = new RelayCommand(_ => Export(), _ => Rows.Count > 0);
        OpenCapturesCommand = new RelayCommand(_ =>
        {
            Directory.CreateDirectory(_services.Frames.CaptureDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { _services.Frames.CaptureDirectory }, UseShellExecute = false });
        });
    }

    public ObservableCollection<TargetItem> Targets { get; } = new();
    public ObservableCollection<CaptureItem> Captures { get; } = new();
    public ObservableCollection<ComparisonRow> Rows { get; } = new();
    public ObservableCollection<string> Applications { get; } = new();
    public IReadOnlyList<string> Labels { get; } = new[] { "Baseline", "After" };
    public IReadOnlyList<int> Durations { get; } = new[] { 30, 60, 120, 300 };

    public bool HasTool => _tool is not null;
    public string ToolStatus { get => _toolStatus; private set => Set(ref _toolStatus, value); }
    public string AccessText => _services.Frames.Access == CaptureAccess.Direct
        ? "Your account can record frame timing directly."
        : "Recording frame timing needs administrator approval: Windows will ask once per measurement, before the countdown starts. (Members of the \"Performance Log Users\" group are not asked.)";
    public TargetItem? Target { get => _target; set => Set(ref _target, value); }
    public string Label { get => _label; set => Set(ref _label, value); }
    public int Duration { get => _duration; set => Set(ref _duration, value); }
    public int Delay { get => _delay; set => Set(ref _delay, Math.Clamp(value, 0, CaptureRequest.MaxDelay)); }
    public bool IsMeasuring { get => _measuring; private set => Set(ref _measuring, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string? Hint { get => _hint; private set { Set(ref _hint, value); OnPropertyChanged(nameof(HasHint)); } }
    public bool HasHint => !string.IsNullOrEmpty(Hint);
    public string? Application { get => _application; set { if (Set(ref _application, value)) Recompare(); } }

    public RelayCommand LocateCommand { get; }
    public RelayCommand DownloadPageCommand { get; }
    public RelayCommand RefreshTargetsCommand { get; }
    public RelayCommand MeasureCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand OpenCapturesCommand { get; }

    public async Task InitializeAsync()
    {
        string status = "";
        _tool = await Task.Run(() => _services.Frames.FindTool(out status));
        UpdateToolStatus(status);
        RefreshTargets();
        Reload();
    }

    private void UpdateToolStatus(string status)
    {
        ToolStatus = _tool is null
            ? status + " SafeFrame uses Intel's free, open-source PresentMon to measure frames; install the command-line version, then choose PresentMon.exe."
            : $"Using PresentMon {_tool.Version} (signed by {_tool.Signer}).";
        OnPropertyChanged(nameof(HasTool));
    }

    private void Locate()
    {
        var path = _dialogs.PickExecutable(null, "Choose PresentMon (command-line version)");
        if (path is null) return;
        var t = _services.Frames.SetTool(path, out var reason);
        if (t is null) { _dialogs.Info("Can't use this file", reason); return; }
        _tool = t;
        UpdateToolStatus("ok");
    }

    public void RefreshTargets()
    {
        var keep = Target?.ProcessId;
        Targets.Clear();
        int me = Environment.ProcessId, session = Process.GetCurrentProcess().SessionId;
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id == me || p.SessionId != session || p.MainWindowHandle == IntPtr.Zero) continue;
                    Targets.Add(new TargetItem(p.Id, p.ProcessName, p.MainWindowTitle));
                }
                catch (InvalidOperationException) { }
            }
        }
        var sorted = Targets.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Targets.Clear();
        foreach (var t in sorted) Targets.Add(t);
        Target = Targets.FirstOrDefault(t => t.ProcessId == keep);
    }

    private async Task MeasureAsync()
    {
        if (_tool is null || Target is not { } target) return;
        var approval = _services.Frames.Access == CaptureAccess.Direct ? "" :
            "\n\nWindows will ask for administrator approval for PresentMon now, before the countdown.";
        if (!_dialogs.Confirm("Measure frame timing?",
                $"SafeFrame will run PresentMon {_tool.Version} (signed by {_tool.Signer}) to record frame timing of \"{target.Name}\" for {Duration} seconds, starting {Delay} seconds from now.\n\n" +
                "Switch to the game during the countdown and play the same scene each time you measure. PresentMon only observes; it changes nothing." +
                approval))
            return;

        IsMeasuring = true;
        using var cts = new CancellationTokenSource();
        var countdown = Task.Run(async () =>
        {
            for (int s = Delay + Duration; s > 0 && !cts.IsCancellationRequested; s--)
            {
                var text = s > Duration ? $"Starting in {s - Duration} s — switch to the game now." : $"Recording… {s} s left.";
                System.Windows.Application.Current.Dispatcher.Invoke(() => Status = text);
                await Task.Delay(1000);
            }
        });
        try
        {
            var capture = await _services.Frames.MeasureAsync(_tool, target.ProcessId, target.Name, Label, Duration, Delay,
                FrameBenchmarkService.DefaultSegments, CancellationToken.None);
            Status = $"Saved {capture.Label} measurement for {capture.Application}.";
            Reload(capture.Application);
        }
        catch (ElevationDeclinedException) { Status = "Cancelled: administrator approval was declined."; }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or TimeoutException or ArgumentException or UnauthorizedAccessException)
        {
            Status = "Measurement failed: " + ex.Message;
            _dialogs.Info("Measurement failed", ex.Message);
        }
        finally
        {
            cts.Cancel();
            await countdown;
            IsMeasuring = false;
        }
    }

    private void Delete(CaptureItem? item)
    {
        if (item is null || !_dialogs.Confirm("Delete measurement?", $"Remove the {item.Label} measurement of {item.Application} from {item.When}? (The raw CSV in the captures folder is kept.)")) return;
        _services.Frames.Delete(item.Model.Id);
        Reload(Application);
    }

    private void Reload(string? select = null)
    {
        var lib = _services.Frames.Load();
        Captures.Clear();
        foreach (var c in lib.Captures.OrderByDescending(c => c.TakenAt)) Captures.Add(new CaptureItem(c));
        Applications.Clear();
        foreach (var a in lib.Captures.Select(c => c.Application).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(a => a)) Applications.Add(a);
        _application = select ?? (Applications.Contains(Application ?? "") ? Application : Applications.FirstOrDefault());
        OnPropertyChanged(nameof(Application));
        Recompare();
    }

    private (List<BenchmarkCapture> B, List<BenchmarkCapture> A) Sets()
    {
        var all = Captures.Select(c => c.Model).Where(c => string.Equals(c.Application, Application, StringComparison.OrdinalIgnoreCase)).ToList();
        return (all.Where(c => c.Label == "Baseline").ToList(), all.Where(c => c.Label == "After").ToList());
    }

    private void Recompare()
    {
        Rows.Clear();
        Hint = null;
        if (Application is null) return;
        var (b, a) = Sets();
        Hint = FrameComparer.GpuBoundHint(b.Concat(a).SelectMany(c => c.Segments));
        if (b.Count == 0 || a.Count == 0) return;
        foreach (var r in FrameComparer.Compare(b.SelectMany(c => c.Segments).ToList(), a.SelectMany(c => c.Segments).ToList()))
            Rows.Add(new ComparisonRow(r));
    }

    /// <summary>True while there is nothing to compare yet (shows the "record Baseline and After" hint).</summary>
    public bool NeedsMeasurements => Rows.Count == 0;

    private void Export()
    {
        if (Application is null) return;
        var (b, a) = Sets();
        var rows = FrameComparer.Compare(b.SelectMany(c => c.Segments).ToList(), a.SelectMany(c => c.Segments).ToList());
        var md = BenchmarkReport.Markdown(Application, b, a, rows, Hint);
        var dir = Path.Combine(_services.DataDirectory, "reports");
        Directory.CreateDirectory(dir);
        var safeName = string.Concat(Application.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));
        var file = Path.Combine(dir, $"{safeName}-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        File.WriteAllText(file, md);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + file }, UseShellExecute = false });
        Status = "Report saved locally (nothing is uploaded).";
    }
}
