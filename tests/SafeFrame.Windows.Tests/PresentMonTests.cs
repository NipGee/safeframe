using SafeFrame.Core.Benchmarking;
using SafeFrame.Core.Games;
using SafeFrame.Windows.Benchmarking;
using SafeFrame.Windows.Games;

namespace SafeFrame.Windows.Tests;

/// <summary>PresentMon integration without PresentMon: argument building, tool vetting, storage. Nothing is captured.</summary>
public class PresentMonTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sf-pm-" + Guid.NewGuid().ToString("N"));
    public PresentMonTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private CaptureRequest Req(int pid = 1234, int dur = 60, int delay = 10, string? path = null) =>
        new(pid, "game", dur, delay, path ?? Path.Combine(_dir, "a.csv"));

    [Fact]
    public void Arguments_are_fixed_and_typed()
    {
        var args = PresentMonRunner.BuildArguments(Req());
        Assert.Equal("--process_id", args[0]);
        Assert.Equal("1234", args[1]);
        Assert.Contains("--terminate_after_timed", args);
        Assert.Contains("--stop_existing_session", args);
        Assert.Equal(Path.Combine(_dir, "a.csv"), args[Array.IndexOf(args.ToArray(), "--output_file") + 1]);
    }

    [Theory]
    [InlineData(0, 60, 10, "a.csv")]
    [InlineData(4, 60, 10, "a.csv")]
    [InlineData(1234, 5, 10, "a.csv")]
    [InlineData(1234, 601, 10, "a.csv")]
    [InlineData(1234, 60, 61, "a.csv")]
    [InlineData(1234, 60, -1, "a.csv")]
    [InlineData(1234, 60, 10, "a.txt")]
    [InlineData(1234, 60, 10, "a\".csv")]
    public void Invalid_requests_are_refused(int pid, int dur, int delay, string file)
        => Assert.Throws<ArgumentException>(() => PresentMonRunner.BuildArguments(Req(pid, dur, delay, Path.Combine(_dir, file))));

    [Fact]
    public void Relative_and_network_output_paths_are_refused()
    {
        Assert.Throws<ArgumentException>(() => PresentMonRunner.BuildArguments(Req(path: "out.csv")));
        Assert.Throws<ArgumentException>(() => PresentMonRunner.BuildArguments(Req(path: @"\\server\share\out.csv")));
        Assert.Throws<ArgumentException>(() => PresentMonRunner.BuildArguments(Req(path: _dir + @"\x\..\out.csv")));
    }

    [Fact]
    public void Signed_non_PresentMon_executables_are_rejected_without_running_them()
    {
        // dotnet.exe is validly signed and would print a version ≥ 2 — it must still be refused.
        var dotnet = Environment.ProcessPath!;
        var t = new PresentMonLocator(new ExecutableInspector()).Verify(dotnet, out var reason);
        Assert.Null(t);
        Assert.Contains("PresentMon", reason);
    }

    [Fact]
    public void Unsigned_files_are_rejected()
    {
        var fake = Path.Combine(_dir, "PresentMon.exe");
        File.Copy(typeof(PresentMonTests).Assembly.Location, fake); // a DLL renamed: unsigned
        var t = new PresentMonLocator(new ExecutableInspector()).Verify(fake, out var reason);
        Assert.Null(t);
        Assert.Contains("signed", reason);
    }

    [Theory]
    [InlineData("PresentMon-2.6.1-x64.exe", "2.6.1")]
    [InlineData("PresentMon-v2.0-x64.exe", "2.0.0")]
    [InlineData("presentmon-1.9.2-x64.exe", "1.9.2")]
    [InlineData("PresentMon.exe", null)]
    [InlineData("NotPresentMon-2.6.exe", null)]
    public void Version_from_release_file_name(string name, string? expected)
        => Assert.Equal(expected is null ? null : Version.Parse(expected), PresentMonLocator.VersionFromFileName(name));

    [Fact]
    public void Signed_file_named_PresentMon_but_not_by_Intel_is_rejected()
    {
        // dotnet.exe is validly signed by Microsoft; renaming it must not make it "PresentMon".
        var copy = Path.Combine(_dir, "PresentMon-2.6.1-x64.exe");
        File.Copy(Environment.ProcessPath!, copy);
        Assert.Null(new PresentMonLocator(new ExecutableInspector()).Verify(copy, out var reason));
        Assert.Contains("PresentMon", reason);
    }

    [Fact]
    public void Candidate_search_is_read_only_and_does_not_throw()
        => Assert.NotNull(PresentMonLocator.CandidatePaths().ToList());

    private sealed class FakeRunner(string sourceCsv) : IFrameCaptureRunner
    {
        public CaptureAccess Access => CaptureAccess.NeedsAdminApproval;
        public CaptureRequest? Last;
        public Task<string> CaptureAsync(PresentMonTool tool, CaptureRequest request, CancellationToken ct)
        {
            Last = request;
            File.Copy(sourceCsv, request.OutputCsvPath);
            return Task.FromResult(request.OutputCsvPath);
        }
    }

    [Fact]
    public async Task Measure_parses_segments_saves_and_deletes()
    {
        var src = Path.Combine(_dir, "src.csv");
        var rng = new Random(3);
        using (var w = new StreamWriter(src))
        {
            w.WriteLine("Application,ProcessID,SwapChainAddress,FrameTime,GPUBusy");
            for (int i = 0; i < 3000; i++)
            {
                var ft = 10 + rng.NextDouble();
                w.WriteLine(FormattableString.Invariant($"C:\\Games\\X\\game.exe,42,0x1,{ft:0.000},{ft * 0.97:0.000}"));
            }
        }
        var runner = new FakeRunner(src);
        var svc = new FrameBenchmarkService(_dir, new PresentMonLocator(new ExecutableInspector()), runner);
        var tool = new PresentMonTool("C:\\x\\PresentMon.exe", "Intel Corporation", new Version(2, 3), "00");
        var cap = await svc.MeasureAsync(tool, 42, "game", "Baseline", 30, 5, 3, CancellationToken.None);

        Assert.Equal("game.exe", cap.Application); // file name only, no folders
        Assert.Equal(3, cap.Segments.Count);
        Assert.All(cap.Segments, s => Assert.True(s.GpuBoundShare > 0.8));
        Assert.StartsWith(svc.CaptureDirectory, runner.Last!.OutputCsvPath);
        Assert.Single(svc.Load().Captures);
        svc.Delete(cap.Id);
        Assert.Empty(svc.Load().Captures);
    }

    [Fact]
    public void Access_mode_matches_group_membership()
    {
        var expected = PresentMonRunner.CanCaptureDirectly() ? CaptureAccess.Direct : CaptureAccess.NeedsAdminApproval;
        Assert.Equal(expected, new PresentMonRunner(new ExecutableInspector()).Access);
    }
}
