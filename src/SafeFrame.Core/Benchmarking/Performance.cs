namespace SafeFrame.Core.Benchmarking;

/// <summary>
/// A short, measured sample of system load. This is NOT a frame-rate measurement; frame timing
/// requires PresentMon/ETW (Phase 4) and the UI labels this accordingly.
/// </summary>
public sealed record PerformanceSample
{
    public DateTimeOffset TakenAt { get; init; } = DateTimeOffset.Now;
    public int DurationMs { get; init; }
    public double CpuPercent { get; init; }
    public uint MemoryLoadPercent { get; init; }
    public int ProcessCount { get; init; }
    public string Label { get; init; } = "";
}

public interface IPerformanceSampler
{
    Task<PerformanceSample> SampleAsync(TimeSpan duration, string label, CancellationToken ct = default);
}

public enum ComparisonVerdict { Improved, NoMeasurableChange, Worse }

public sealed record MetricComparison(string Metric, double Baseline, double After, double Delta, ComparisonVerdict Verdict, string Unit);

public static class PerformanceComparer
{
    // Noise floors: differences smaller than these are reported as "no measurable change".
    public const double CpuNoisePoints = 3.0;
    public const double MemoryNoisePoints = 2.0;
    public const double ProcessNoise = 2.0;

    public static IReadOnlyList<MetricComparison> Compare(PerformanceSample baseline, PerformanceSample after) => new[]
    {
        Make("CPU use (idle sample)", baseline.CpuPercent, after.CpuPercent, CpuNoisePoints, "%"),
        Make("Memory in use", baseline.MemoryLoadPercent, after.MemoryLoadPercent, MemoryNoisePoints, "%"),
        Make("Running processes", baseline.ProcessCount, after.ProcessCount, ProcessNoise, ""),
    };

    /// <summary>Lower is better for all prototype metrics.</summary>
    private static MetricComparison Make(string name, double b, double a, double noise, string unit)
    {
        var delta = a - b;
        var verdict = Math.Abs(delta) < noise ? ComparisonVerdict.NoMeasurableChange
                    : delta < 0 ? ComparisonVerdict.Improved : ComparisonVerdict.Worse;
        return new(name, Math.Round(b, 1), Math.Round(a, 1), Math.Round(delta, 1), verdict, unit);
    }
}
