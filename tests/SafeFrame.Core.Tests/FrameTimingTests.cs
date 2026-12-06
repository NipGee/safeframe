using System.Globalization;
using System.Text;
using SafeFrame.Core.Benchmarking;
using Xunit;

namespace SafeFrame.Core.Tests;

internal static class Frames
{
    /// <summary>Deterministic synthetic frame times: mean ≈ baseMs, with jitter and occasional spikes.</summary>
    public static List<double> Synthetic(int count, double baseMs, double jitterMs = 0.5, int spikeEvery = 0, double spikeMs = 0, int seed = 1)
    {
        var rng = new Random(seed);
        var list = new List<double>(count);
        for (int i = 0; i < count; i++)
        {
            var v = baseMs + (rng.NextDouble() * 2 - 1) * jitterMs;
            if (spikeEvery > 0 && i % spikeEvery == spikeEvery - 1) v = spikeMs;
            list.Add(v);
        }
        return list;
    }

    public static string Csv2x(IEnumerable<double> ft, string app = "game.exe", int pid = 1234, string swap = "0x1", IEnumerable<double>? gpu = null)
    {
        var sb = new StringBuilder("Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,CPUStartTime,FrameTime,CPUBusy,CPUWait,GPULatency,GPUTime,GPUBusy,GPUWait,DisplayLatency,DisplayedTime\n");
        var g = gpu?.ToList();
        int i = 0;
        double t = 0;
        foreach (var f in ft)
        {
            t += f;
            var busy = g is null ? f * 0.5 : g[i];
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"{app},{pid},{swap},DXGI,0,0,1,Hardware: Independent Flip,{t:0.0000},{f:0.0000},1.0,0.5,0.1,{busy:0.0000},{busy:0.0000},0.0,10.0,{f:0.0000}\n"));
            i++;
        }
        return sb.ToString();
    }

    public static FrameCapture Capture(List<double> ft) => new() { Application = "game.exe", FrameTimesMs = ft };
}

public class PresentMonCsvTests
{
    [Fact]
    public void Parses_PresentMon_2x_columns()
    {
        var ft = Frames.Synthetic(500, 10);
        var c = PresentMonCsv.Parse(new StringReader(Frames.Csv2x(ft)));
        Assert.Equal("game.exe", c.Application);
        Assert.Equal(1234, c.ProcessId);
        Assert.Equal(500, c.FrameTimesMs.Count);
        Assert.NotNull(c.GpuBusyMs);
        Assert.Equal(0, c.RowsSkipped);
    }

    [Fact]
    public void Parses_PresentMon_1x_columns_without_gpu_data()
    {
        var sb = new StringBuilder("Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,Dropped,TimeInSeconds,MsBetweenPresents,MsBetweenDisplayChange\n");
        for (int i = 0; i < 200; i++) sb.Append(CultureInfo.InvariantCulture, $"game.exe,10,0xA,DXGI,0,0,0,{i * 0.016:0.000},16.6,16.6\n");
        var c = PresentMonCsv.Parse(new StringReader(sb.ToString()));
        Assert.Equal(200, c.FrameTimesMs.Count);
        Assert.Null(c.GpuBusyMs);
        Assert.All(c.FrameTimesMs, f => Assert.Equal(16.6, f, 3));
    }

    [Fact]
    public void Parses_PresentMon_2_6_columns_including_gpu_busy()
    {
        // Header exactly as written by PresentMon 2.6.1 (captured from a real run).
        var sb = new StringBuilder("Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,TimeInMs,MsBetweenSimulationStart,MsBetweenPresents,MsBetweenDisplayChange,MsInPresentAPI,MsRenderPresentLatency,MsUntilDisplayed,CPUStartTimeInMs,MsBetweenAppStart,MsCPUBusy,MsCPUWait,MsGPULatency,MsGPUTime,MsGPUBusy,MsGPUWait,MsAnimationError,AnimationTime,MsFlipDelay,MsAllInputToPhotonLatency,MsClickToPhotonLatency\n");
        for (int i = 0; i < 200; i++)
            sb.Append(CultureInfo.InvariantCulture, $"game.exe,26924,0x121F51B80,DXGI,0,512,1,Hardware: Independent Flip,{10000 + i * 8.0:0.0000},NA,8.0000,8.0000,0.4,9.0,9.0,{10000 + i * 8.0:0.0000},8.0,5.8,0.4,8.2,7.9,7.9,0.0,0.39,10017.9,NA,NA,NA\n");
        var c = PresentMonCsv.Parse(new StringReader(sb.ToString()));
        Assert.Equal(200, c.FrameTimesMs.Count);
        Assert.Equal(0, c.RowsSkipped);
        Assert.NotNull(c.GpuBusyMs);
        Assert.All(c.GpuBusyMs!, g => Assert.Equal(7.9, g, 3));
    }

    [Fact]
    public void Picks_the_busiest_swap_chain()
    {
        var csv = Frames.Csv2x(Frames.Synthetic(300, 8), swap: "0xMAIN") +
                  string.Join("\n", Frames.Csv2x(Frames.Synthetic(50, 30), swap: "0xOVERLAY").Split('\n').Skip(1));
        var c = PresentMonCsv.Parse(new StringReader(csv));
        Assert.Equal(300, c.FrameTimesMs.Count);
        Assert.Equal(2, c.SwapChains);
    }

    [Fact]
    public void Bad_rows_are_counted_not_guessed()
    {
        var csv = Frames.Csv2x(Frames.Synthetic(150, 10)) + "game.exe,1234,0x1,DXGI,0,0,1,x,1,NaN,1,1,1,1,1,1,1,1\ngame.exe,1234,0x1,DXGI,0,0,1,x,1,-5,1,1,1,1,1,1,1,1\ngarbage\n";
        var c = PresentMonCsv.Parse(new StringReader(csv));
        Assert.Equal(150, c.FrameTimesMs.Count);
        Assert.Equal(3, c.RowsSkipped);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Application,ProcessID\ngame.exe,1\n")]
    [InlineData("Application,ProcessID,FrameTime\n")]
    public void Unusable_files_are_rejected(string csv) =>
        Assert.Throws<InvalidDataException>(() => PresentMonCsv.Parse(new StringReader(csv)));

    [Fact]
    public void Quoted_fields_are_handled()
    {
        Assert.Equal(new[] { "a,b", "c\"d", "" }, PresentMonCsv.SplitCsv("\"a,b\",\"c\"\"d\","));
    }
}

public class FrameStatsTests
{
    [Fact]
    public void Constant_frame_times_give_exact_values()
    {
        var s = FrameStats.Compute(Enumerable.Repeat(10.0, 1000).ToList());
        Assert.Equal(100, s.AverageFps, 6);
        Assert.Equal(100, s.OnePercentLowFps, 6);
        Assert.Equal(0, s.FrameTimeStdDevMs, 6);
        Assert.Equal(10, s.DurationSeconds, 6);
        Assert.Equal(0, s.Stutters);
    }

    [Fact]
    public void Spikes_lower_the_1_percent_low_but_barely_the_average()
    {
        // 2 % of frames at 50 ms, the rest at 10 ms.
        var ft = Enumerable.Range(0, 1000).Select(i => i % 50 == 49 ? 50.0 : 10.0).ToList();
        var s = FrameStats.Compute(ft);
        Assert.Equal(1000 / (0.98 * 10 + 0.02 * 50), s.AverageFps, 6); // ≈ 92.6
        Assert.Equal(20, s.OnePercentLowFps, 6);                       // p99 = 50 ms
        Assert.Equal(20, s.Stutters);
        Assert.True(s.FrameTimeStdDevMs > 5);
    }

    [Fact]
    public void Percentile_interpolates()
    {
        var a = new[] { 1.0, 2, 3, 4, 5 };
        Assert.Equal(3, FrameStats.Percentile(a, 50));
        Assert.Equal(4.96, FrameStats.Percentile(a, 99), 6);
        Assert.Equal(1, FrameStats.Percentile(a, 0));
    }

    [Fact]
    public void Too_few_frames_are_refused()
        => Assert.Throws<InvalidDataException>(() => FrameStats.Compute(Enumerable.Repeat(10.0, FrameStats.MinFrames - 1).ToList()));

    [Fact]
    public void Gpu_bound_share_is_computed_when_available()
    {
        var ft = Enumerable.Repeat(10.0, 200).ToList();
        var gpu = Enumerable.Range(0, 200).Select(i => i < 150 ? 9.8 : 4.0).ToList();
        Assert.Equal(0.75, FrameStats.Compute(ft, gpu).GpuBoundShare!.Value, 6);
        Assert.Null(FrameStats.Compute(ft).GpuBoundShare);
    }

    [Fact]
    public void Segments_split_by_time_and_cover_all_frames()
    {
        var ft = Frames.Synthetic(3000, 10);
        var segs = FrameStats.Segments(Frames.Capture(ft), 3);
        Assert.Equal(3, segs.Count);
        Assert.Equal(3000, segs.Sum(s => s.Frames));
        Assert.All(segs, s => Assert.InRange(s.DurationSeconds, 9.5, 10.5));
    }
}

public class StatisticsTests
{
    [Fact]
    public void Mean_stddev_and_ci()
    {
        var x = new[] { 2.0, 4, 4, 4, 5, 5, 7, 9 };
        Assert.Equal(5, Statistics.Mean(x));
        Assert.Equal(2.138, Statistics.StdDev(x), 3);
        Assert.Equal(2.365 * 2.138 / Math.Sqrt(8), Statistics.Ci95(x), 2);
        Assert.True(double.IsNaN(Statistics.Ci95(new[] { 1.0 })));
    }

    [Theory]
    [InlineData(1, 12.706)]
    [InlineData(2, 4.303)]
    [InlineData(10, 2.228)]
    [InlineData(30, 2.042)]
    [InlineData(0.4, 12.706)]
    public void T_critical_values(double df, double expected) => Assert.Equal(expected, Statistics.TCritical95(df), 3);

    [Fact]
    public void T_critical_approaches_normal_for_large_df()
    {
        Assert.InRange(Statistics.TCritical95(60), 1.99, 2.01);
        Assert.InRange(Statistics.TCritical95(10_000), 1.96, 1.961);
    }
}

public class FrameComparerTests
{
    private static List<FrameStats> Segs(double baseMs, int n, double jitter = 0.5, int seed = 1) =>
        Enumerable.Range(0, n).Select(i => FrameStats.Compute(Frames.Synthetic(1000, baseMs + (i % 2 == 0 ? 0.05 : -0.05), jitter, seed: seed + i))).ToList();

    private static FrameComparison Avg(IReadOnlyList<FrameComparison> rows) => rows.Single(r => r.Metric == FrameMetric.AverageFps);

    [Fact]
    public void Identical_workloads_report_no_measurable_change()
    {
        var rows = FrameComparer.Compare(Segs(10, 3, seed: 1), Segs(10, 3, seed: 100));
        Assert.All(rows.Where(r => r.Metric is FrameMetric.AverageFps or FrameMetric.P99FrameTimeMs),
            r => Assert.Equal(ComparisonVerdict.NoMeasurableChange, r.Verdict));
    }

    [Fact]
    public void Clear_improvement_is_detected()
    {
        var r = Avg(FrameComparer.Compare(Segs(10, 3), Segs(8, 3)));
        Assert.Equal(ComparisonVerdict.Improved, r.Verdict);
        Assert.InRange(r.DeltaPercent, 20, 30);
    }

    [Fact]
    public void Clear_regression_is_detected_and_lower_is_better_for_frame_time()
    {
        var rows = FrameComparer.Compare(Segs(8, 3), Segs(10, 3));
        Assert.Equal(ComparisonVerdict.Worse, Avg(rows).Verdict);
        Assert.Equal(ComparisonVerdict.Worse, rows.Single(r => r.Metric == FrameMetric.P99FrameTimeMs).Verdict);
    }

    [Fact]
    public void Tiny_but_consistent_difference_below_2_percent_is_not_claimed()
    {
        // 1 % faster with almost no noise: statistically clear, practically negligible.
        var b = Enumerable.Range(0, 3).Select(_ => FrameStats.Compute(Enumerable.Repeat(10.0, 500).ToList())).ToList();
        var a = Enumerable.Range(0, 3).Select(_ => FrameStats.Compute(Enumerable.Repeat(9.9, 500).ToList())).ToList();
        Assert.Equal(ComparisonVerdict.NoMeasurableChange, Avg(FrameComparer.Compare(b, a)).Verdict);
    }

    [Fact]
    public void Noisy_runs_hide_a_moderate_difference()
    {
        // Segment averages swing ±15 %; a 5 % difference can't be distinguished from noise.
        var b = new[] { 8.5, 11.5, 10.0 }.Select(ms => FrameStats.Compute(Enumerable.Repeat(ms, 500).ToList())).ToList();
        var a = new[] { 8.1, 11.0, 9.5 }.Select(ms => FrameStats.Compute(Enumerable.Repeat(ms, 500).ToList())).ToList();
        Assert.Equal(ComparisonVerdict.NoMeasurableChange, Avg(FrameComparer.Compare(b, a)).Verdict);
    }

    [Fact]
    public void Single_segment_is_not_enough()
    {
        var r = Avg(FrameComparer.Compare(Segs(10, 1), Segs(5, 3)));
        Assert.Null(r.Verdict);
        Assert.Contains("Not enough data", r.VerdictText);
    }

    [Fact]
    public void Gpu_bound_hint()
    {
        var gpuBound = new[] { new FrameStats { GpuBoundShare = 0.95 }, new FrameStats { GpuBoundShare = 0.9 } };
        var cpuBound = new[] { new FrameStats { GpuBoundShare = 0.1 } };
        Assert.Contains("GPU was the limiting factor", FrameComparer.GpuBoundHint(gpuBound));
        Assert.Contains("CPU", FrameComparer.GpuBoundHint(cpuBound));
        Assert.Null(FrameComparer.GpuBoundHint(new[] { new FrameStats { GpuBoundShare = 0.5 } }));
        Assert.Null(FrameComparer.GpuBoundHint(new[] { new FrameStats() }));
    }

    [Fact]
    public void Report_contains_no_paths_and_states_definitions()
    {
        var b = new BenchmarkCapture { Label = "Baseline", Application = "game.exe", Segments = Segs(10, 3) };
        var a = new BenchmarkCapture { Label = "After", Application = "game.exe", Segments = Segs(8, 3) };
        var md = BenchmarkReport.Markdown("game.exe", new[] { b }, new[] { a }, FrameComparer.Compare(b.Segments, a.Segments), null);
        Assert.Contains("| Average FPS |", md);
        Assert.Contains("95%", md);
        Assert.DoesNotContain(":\\", md);
        Assert.DoesNotContain(Environment.UserName, md, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void End_to_end_from_csv()
    {
        var csv = Frames.Csv2x(Frames.Synthetic(6000, 10, seed: 7));
        var cap = PresentMonCsv.Parse(new StringReader(csv));
        var segs = FrameStats.Segments(cap, 3);
        Assert.Equal(3, segs.Count);
        Assert.All(segs, s => Assert.InRange(s.AverageFps, 99, 101));
    }
}
