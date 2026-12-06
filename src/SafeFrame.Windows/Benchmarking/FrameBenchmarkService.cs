using SafeFrame.Core.Benchmarking;
using SafeFrame.Core.Persistence;

namespace SafeFrame.Windows.Benchmarking;

/// <summary>Capture → parse → split into segments → save. Raw CSVs are kept locally under captures\.</summary>
public sealed class FrameBenchmarkService
{
    public const int DefaultSegments = 3;
    private readonly AtomicJsonFile<BenchmarkLibrary> _store;
    private readonly PresentMonLocator _locator;
    private readonly IFrameCaptureRunner _runner;
    private readonly string _captureDir;

    public FrameBenchmarkService(string dataDirectory, PresentMonLocator locator, IFrameCaptureRunner runner)
    {
        _store = new AtomicJsonFile<BenchmarkLibrary>(Path.Combine(dataDirectory, "benchmarks.json"));
        _captureDir = Path.Combine(dataDirectory, "captures");
        _locator = locator;
        _runner = runner;
    }

    public string CaptureDirectory => _captureDir;
    public CaptureAccess Access => _runner.Access;
    public BenchmarkLibrary Load() => _store.Load();

    /// <summary>Uses the saved path, else looks in Program Files. Null if nothing usable.</summary>
    public PresentMonTool? FindTool(out string status)
    {
        var lib = _store.Load();
        if (lib.PresentMonPath is { } saved)
        {
            var t = _locator.Verify(saved, out var why);
            if (t is not null) { status = "ok"; return t; }
            status = "The saved PresentMon could not be used: " + why;
            return null;
        }
        foreach (var candidate in PresentMonLocator.CandidatePaths())
        {
            var t = _locator.Verify(candidate, out _);
            if (t is not null) { status = "ok"; return t; }
        }
        status = "PresentMon isn't installed or wasn't found.";
        return null;
    }

    public PresentMonTool? SetTool(string path, out string reason)
    {
        var t = _locator.Verify(path, out reason);
        if (t is null) return null;
        var lib = _store.Load();
        lib.PresentMonPath = t.Path;
        _store.Save(lib);
        return t;
    }

    public async Task<BenchmarkCapture> MeasureAsync(PresentMonTool tool, int processId, string processName, string label,
        int durationSeconds, int delaySeconds, int segments, CancellationToken ct)
    {
        Directory.CreateDirectory(_captureDir);
        var csv = Path.Combine(_captureDir,$"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.csv");
        await _runner.CaptureAsync(tool, new CaptureRequest(processId, processName, durationSeconds, delaySeconds, csv), ct);
        var capture = BenchmarkCapture(csv, label, segments, $"PresentMon {tool.Version}");
        Save(capture);
        return capture;
    }

    /// <summary>Analyzes an existing PresentMon CSV (also used by the CLI).</summary>
    public static BenchmarkCapture BenchmarkCapture(string csvPath, string label, int segments, string tool)
    {
        FrameCapture frames;
        using (var reader = new StreamReader(csvPath)) frames = PresentMonCsv.Parse(reader);
        var app = Path.GetFileName(frames.Application);
        var stats = FrameStats.Segments(frames, segments);
        var notes = new List<string>();
        if (frames.SwapChains > 1) notes.Add($"{frames.SwapChains} swap chains seen; the busiest one was analyzed.");
        if (frames.RowsSkipped > 0) notes.Add($"{frames.RowsSkipped} unreadable rows were skipped.");
        return new BenchmarkCapture { Label = label, Application = app, Segments = stats, Tool = tool, Notes = string.Join(" ", notes) };
    }

    public void Save(BenchmarkCapture capture)
    {
        var lib = _store.Load();
        lib.Captures.Add(capture);
        _store.Save(lib);
    }

    public void Delete(string id)
    {
        var lib = _store.Load();
        lib.Captures.RemoveAll(c => c.Id == id);
        _store.Save(lib);
    }
}
