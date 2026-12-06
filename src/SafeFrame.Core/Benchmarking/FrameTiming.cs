using System.Globalization;

namespace SafeFrame.Core.Benchmarking;

/// <summary>Frame data of one capture, reduced to the busiest swap chain of the target process.</summary>
public sealed record FrameCapture
{
    public required string Application { get; init; }
    public int ProcessId { get; init; }
    /// <summary>Milliseconds between consecutive presents, in order.</summary>
    public required IReadOnlyList<double> FrameTimesMs { get; init; }
    /// <summary>Per-frame GPU busy time (PresentMon 2.x), same length as FrameTimesMs, or null.</summary>
    public IReadOnlyList<double>? GpuBusyMs { get; init; }
    public int RowsRead { get; init; }
    public int RowsSkipped { get; init; }
    public int SwapChains { get; init; }
}

/// <summary>
/// Reads PresentMon CSV output. Supports PresentMon 2.x ("FrameTime"/"GPUBusy" in early 2.x,
/// "MsBetweenPresents"/"MsGPUBusy" in 2.3+) and 1.x / --v1_metrics ("MsBetweenPresents").
/// Rows that don't parse are counted, never guessed.
/// </summary>
public static class PresentMonCsv
{
    public const int MaxRows = 2_000_000; // ~2 h at 300 fps; bounds memory for hostile files

    public static FrameCapture Parse(TextReader reader)
    {
        var header = reader.ReadLine() ?? throw new InvalidDataException("The capture file is empty.");
        var cols = SplitCsv(header);
        int Col(params string[] names)
        {
            foreach (var n in names)
            {
                var i = cols.FindIndex(c => string.Equals(c.Trim(), n, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) return i;
            }
            return -1;
        }
        int app = Col("Application", "ProcessName"), pid = Col("ProcessID"), swap = Col("SwapChainAddress");
        // PresentMon 2.0–2.2 wrote "FrameTime"/"GPUBusy"; 2.3+ (e.g. 2.6.1) writes "MsBetweenPresents"/"MsGPUBusy".
        int ft = Col("FrameTime", "MsBetweenPresents"), gpu = Col("GPUBusy", "MsGPUBusy");
        if (ft < 0) throw new InvalidDataException("This doesn't look like a PresentMon capture (no FrameTime or MsBetweenPresents column).");

        var bySwap = new Dictionary<string, (string App, int Pid, List<double> Ft, List<double> Gpu, bool GpuOk)>();
        int read = 0, skipped = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            if (++read > MaxRows) throw new InvalidDataException("The capture file is too large.");
            var f = SplitCsv(line);
            if (f.Count <= ft || !TryNum(f[ft], out var ms) || ms <= 0 || ms > 60_000) { skipped++; continue; }
            var key = (swap >= 0 && swap < f.Count ? f[swap] : "") + "|" + (pid >= 0 && pid < f.Count ? f[pid] : "");
            if (!bySwap.TryGetValue(key, out var s))
            {
                s = (app >= 0 && app < f.Count ? f[app] : "unknown",
                     pid >= 0 && pid < f.Count && int.TryParse(f[pid], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0,
                     new List<double>(), new List<double>(), gpu >= 0);
                bySwap[key] = s;
            }
            s.Ft.Add(ms);
            if (s.GpuOk)
            {
                if (gpu < f.Count && TryNum(f[gpu], out var g) && g >= 0) s.Gpu.Add(g);
                else bySwap[key] = s with { GpuOk = false };
            }
        }
        if (bySwap.Count == 0) throw new InvalidDataException("The capture contains no frames. Was the game rendering during the capture?");
        var best = bySwap.Values.OrderByDescending(v => v.Ft.Count).First();
        return new FrameCapture
        {
            Application = best.App, ProcessId = best.Pid, FrameTimesMs = best.Ft,
            GpuBusyMs = best.GpuOk && best.Gpu.Count == best.Ft.Count ? best.Gpu : null,
            RowsRead = read, RowsSkipped = skipped, SwapChains = bySwap.Count,
        };
    }

    private static bool TryNum(string s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && double.IsFinite(v);

    /// <summary>Minimal RFC 4180 field splitter (PresentMon quotes nothing, but be tolerant).</summary>
    internal static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        fields.Add(sb.ToString());
        return fields;
    }
}

/// <summary>Frame-time statistics for one segment. Definitions are shown in the UI and docs.</summary>
public sealed record FrameStats
{
    public int Frames { get; init; }
    public double DurationSeconds { get; init; }
    /// <summary>Frames / time (= 1000 / mean frame time).</summary>
    public double AverageFps { get; init; }
    /// <summary>1000 / 99th-percentile frame time.</summary>
    public double OnePercentLowFps { get; init; }
    /// <summary>1000 / 99.9th-percentile frame time.</summary>
    public double PointOnePercentLowFps { get; init; }
    public double MedianFrameTimeMs { get; init; }
    public double P99FrameTimeMs { get; init; }
    /// <summary>Standard deviation of frame times: lower = smoother.</summary>
    public double FrameTimeStdDevMs { get; init; }
    /// <summary>Frames taking more than twice the median ("stutters").</summary>
    public int Stutters { get; init; }
    /// <summary>Share of frames where the GPU was busy ≥ 90 % of the frame, or null if unknown.</summary>
    public double? GpuBoundShare { get; init; }

    public const int MinFrames = 100;

    public static FrameStats Compute(IReadOnlyList<double> frameTimesMs, IReadOnlyList<double>? gpuBusyMs = null)
    {
        if (frameTimesMs.Count < MinFrames) throw new InvalidDataException($"Too few frames ({frameTimesMs.Count}) for reliable statistics; capture for longer.");
        var sorted = frameTimesMs.OrderBy(x => x).ToArray();
        var total = frameTimesMs.Sum();
        var mean = total / frameTimesMs.Count;
        var median = Percentile(sorted, 50);
        var p99 = Percentile(sorted, 99);
        var p999 = Percentile(sorted, 99.9);
        double? gpuShare = null;
        if (gpuBusyMs is { } g && g.Count == frameTimesMs.Count)
            gpuShare = Enumerable.Range(0, g.Count).Count(i => g[i] >= 0.9 * frameTimesMs[i]) / (double)g.Count;
        return new FrameStats
        {
            Frames = frameTimesMs.Count,
            DurationSeconds = total / 1000,
            AverageFps = 1000 / mean,
            OnePercentLowFps = 1000 / p99,
            PointOnePercentLowFps = 1000 / p999,
            MedianFrameTimeMs = median,
            P99FrameTimeMs = p99,
            FrameTimeStdDevMs = Statistics.StdDev(frameTimesMs),
            Stutters = frameTimesMs.Count(x => x > 2 * median),
            GpuBoundShare = gpuShare,
        };
    }

    /// <summary>Linear-interpolated percentile of an ascending array.</summary>
    public static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return double.NaN;
        var rank = p / 100 * (sorted.Length - 1);
        int lo = (int)Math.Floor(rank), hi = (int)Math.Ceiling(rank);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
    }

    /// <summary>Splits a capture into equal-length consecutive segments (by elapsed frame time).</summary>
    public static IReadOnlyList<FrameStats> Segments(FrameCapture capture, int count)
    {
        if (count < 1) throw new ArgumentOutOfRangeException(nameof(count));
        var ft = capture.FrameTimesMs;
        var target = ft.Sum() / count;
        var result = new List<FrameStats>();
        int start = 0;
        double acc = 0;
        for (int i = 0; i < ft.Count; i++)
        {
            acc += ft[i];
            bool last = i == ft.Count - 1;
            if ((acc >= target && result.Count < count - 1) || last)
            {
                var len = i - start + 1;
                var slice = ft.Skip(start).Take(len).ToList();
                var gslice = capture.GpuBusyMs?.Skip(start).Take(len).ToList();
                result.Add(Compute(slice, gslice));
                start = i + 1;
                acc = 0;
            }
        }
        return result;
    }
}

public static class Statistics
{
    public static double Mean(IReadOnlyCollection<double> x) => x.Count == 0 ? double.NaN : x.Sum() / x.Count;

    public static double StdDev(IReadOnlyCollection<double> x)
    {
        if (x.Count < 2) return 0;
        var m = Mean(x);
        return Math.Sqrt(x.Sum(v => (v - m) * (v - m)) / (x.Count - 1));
    }

    private static readonly double[] T975 =
    {
        double.NaN, 12.706, 4.303, 3.182, 2.776, 2.571, 2.447, 2.365, 2.306, 2.262, 2.228,
        2.201, 2.179, 2.160, 2.145, 2.131, 2.120, 2.110, 2.101, 2.093, 2.086,
        2.080, 2.074, 2.069, 2.064, 2.060, 2.056, 2.052, 2.048, 2.045, 2.042,
    };

    /// <summary>Two-sided 95 % Student-t critical value (df rounded down, ≥ 1).</summary>
    public static double TCritical95(double df)
    {
        var d = (int)Math.Floor(df);
        if (d < 1) d = 1;
        return d < T975.Length ? T975[d] : 1.96 + 2.4 / d; // close approximation beyond the table
    }

    /// <summary>Half-width of the 95 % confidence interval of the mean.</summary>
    public static double Ci95(IReadOnlyCollection<double> x) =>
        x.Count < 2 ? double.NaN : TCritical95(x.Count - 1) * StdDev(x) / Math.Sqrt(x.Count);
}

/// <summary>A saved measurement: one PresentMon capture split into segments.</summary>
public sealed record BenchmarkCapture
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    /// <summary>"Baseline" or "After" (or a user label).</summary>
    public required string Label { get; init; }
    /// <summary>Executable file name only (no folder) to keep reports free of personal paths.</summary>
    public required string Application { get; init; }
    public DateTimeOffset TakenAt { get; init; } = DateTimeOffset.Now;
    public required IReadOnlyList<FrameStats> Segments { get; init; }
    public string Tool { get; init; } = "";
    public string Notes { get; init; } = "";
}

public sealed class BenchmarkLibrary
{
    public List<BenchmarkCapture> Captures { get; set; } = new();
    /// <summary>Full path of the PresentMon executable the user chose, if any.</summary>
    public string? PresentMonPath { get; set; }
}

public enum FrameMetric { AverageFps, OnePercentLowFps, PointOnePercentLowFps, P99FrameTimeMs, FrameTimeStdDevMs }

public sealed record FrameComparison
{
    public required FrameMetric Metric { get; init; }
    public required string Name { get; init; }
    public required string Unit { get; init; }
    public bool HigherIsBetter { get; init; }
    public double BaselineMean { get; init; }
    public double BaselineCi { get; init; }
    public int BaselineN { get; init; }
    public double AfterMean { get; init; }
    public double AfterCi { get; init; }
    public int AfterN { get; init; }
    public double Delta { get; init; }
    public double DeltaPercent { get; init; }
    /// <summary>95 % CI of the difference (Welch).</summary>
    public double DeltaCi { get; init; }
    public ComparisonVerdict? Verdict { get; init; }
    public string VerdictText { get; init; } = "";
}

/// <summary>
/// Compares two sets of segments. A change is reported only when the 95 % confidence interval of
/// the difference excludes zero AND it is at least <see cref="PracticalThresholdPercent"/>;
/// otherwise the answer is "no measurable change". No result is ever extrapolated.
/// </summary>
public static class FrameComparer
{
    public const double PracticalThresholdPercent = 2.0;

    private static readonly (FrameMetric M, string Name, string Unit, bool Higher, Func<FrameStats, double> Get)[] Metrics =
    {
        (FrameMetric.AverageFps, "Average FPS", "fps", true, s => s.AverageFps),
        (FrameMetric.OnePercentLowFps, "1% low FPS", "fps", true, s => s.OnePercentLowFps),
        (FrameMetric.PointOnePercentLowFps, "0.1% low FPS", "fps", true, s => s.PointOnePercentLowFps),
        (FrameMetric.P99FrameTimeMs, "99th percentile frame time", "ms", false, s => s.P99FrameTimeMs),
        (FrameMetric.FrameTimeStdDevMs, "Frame-time variation (std. dev.)", "ms", false, s => s.FrameTimeStdDevMs),
    };

    public static IReadOnlyList<FrameComparison> Compare(IReadOnlyCollection<FrameStats> baseline, IReadOnlyCollection<FrameStats> after)
    {
        var list = new List<FrameComparison>();
        foreach (var (m, name, unit, higher, get) in Metrics)
        {
            var b = baseline.Select(get).ToList();
            var a = after.Select(get).ToList();
            double bm = Statistics.Mean(b), am = Statistics.Mean(a);
            double delta = am - bm;
            double pct = bm == 0 ? 0 : delta / bm * 100;
            ComparisonVerdict? verdict = null;
            string text;
            double dci = double.NaN;
            if (b.Count < 2 || a.Count < 2)
            {
                text = "Not enough data — need at least 2 segments on each side.";
            }
            else
            {
                double vb = Math.Pow(Statistics.StdDev(b), 2) / b.Count, va = Math.Pow(Statistics.StdDev(a), 2) / a.Count;
                double se = Math.Sqrt(vb + va);
                double df = se == 0 ? b.Count + a.Count - 2
                    : Math.Pow(vb + va, 2) / ((vb * vb) / (b.Count - 1) + (va * va) / (a.Count - 1));
                dci = Statistics.TCritical95(df) * se;
                bool significant = Math.Abs(delta) > dci && Math.Abs(pct) >= PracticalThresholdPercent;
                if (!significant)
                {
                    verdict = ComparisonVerdict.NoMeasurableChange;
                    text = "No measurable change (within run-to-run variation).";
                }
                else
                {
                    bool better = higher ? delta > 0 : delta < 0;
                    verdict = better ? ComparisonVerdict.Improved : ComparisonVerdict.Worse;
                    text = (better ? "Better" : "Worse") + $" by {Math.Abs(pct):0.#}% (outside run-to-run variation).";
                }
            }
            list.Add(new FrameComparison
            {
                Metric = m, Name = name, Unit = unit, HigherIsBetter = higher,
                BaselineMean = bm, BaselineCi = Statistics.Ci95(b), BaselineN = b.Count,
                AfterMean = am, AfterCi = Statistics.Ci95(a), AfterN = a.Count,
                Delta = delta, DeltaPercent = pct, DeltaCi = dci, Verdict = verdict, VerdictText = text,
            });
        }
        return list;
    }

    /// <summary>Plain-language hint when frames are GPU-limited (OS tweaks rarely help then).</summary>
    public static string? GpuBoundHint(IEnumerable<FrameStats> segments)
    {
        var shares = segments.Where(s => s.GpuBoundShare is not null).Select(s => s.GpuBoundShare!.Value).ToList();
        if (shares.Count == 0) return null;
        var avg = shares.Average();
        return avg >= 0.8
            ? $"The GPU was the limiting factor for about {avg:P0} of frames. Windows-level changes (power plan, priorities, services) usually make little difference in this case; in-game graphics settings matter more."
            : avg <= 0.3
                ? $"The GPU was fully busy for only about {avg:P0} of frames, so the CPU, game engine or a frame cap is likely the limit."
                : null;
    }
}

/// <summary>Markdown report kept locally; contains only the executable name, no paths or hardware IDs.</summary>
public static class BenchmarkReport
{
    public static string Markdown(string application, IReadOnlyList<BenchmarkCapture> baseline, IReadOnlyList<BenchmarkCapture> after,
        IReadOnlyList<FrameComparison> rows, string? hint)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# SafeFrame frame-time comparison — {application}");
        sb.AppendLine();
        sb.AppendLine($"Generated {DateTimeOffset.Now:yyyy-MM-dd HH:mm}. Baseline: {baseline.Count} capture(s), {baseline.Sum(c => c.Segments.Count)} segments. After: {after.Count} capture(s), {after.Sum(c => c.Segments.Count)} segments.");
        sb.AppendLine();
        sb.AppendLine("| Metric | Baseline (mean ± 95% CI) | After (mean ± 95% CI) | Change | Result |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var r in rows)
            sb.AppendLine(string.Format(inv, "| {0} | {1:0.0} ± {2:0.0} {5} | {3:0.0} ± {4:0.0} {5} | {6:+0.0;-0.0;0.0} {5} ({7:+0.0;-0.0;0.0}%) | {8} |",
                r.Name, r.BaselineMean, Nz(r.BaselineCi), r.AfterMean, Nz(r.AfterCi), r.Unit, r.Delta, r.DeltaPercent, r.VerdictText));
        sb.AppendLine();
        if (hint is not null) { sb.AppendLine(hint); sb.AppendLine(); }
        sb.AppendLine("Definitions: average FPS = frames ÷ time; 1% / 0.1% low = 1000 ÷ 99th / 99.9th percentile frame time. " +
                      $"A change is reported only if the 95% confidence interval of the difference excludes zero and the change is at least {FrameComparer.PracticalThresholdPercent}%. " +
                      "Results apply to this game, scene and PC only.");
        return sb.ToString();
    }

    private static double Nz(double v) => double.IsNaN(v) ? 0 : v;
}
