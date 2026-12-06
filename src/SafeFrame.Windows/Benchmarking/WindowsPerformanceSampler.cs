using System.Diagnostics;
using System.Runtime.InteropServices;
using SafeFrame.Core.Benchmarking;
using static SafeFrame.Windows.Native.NativeMethods;

namespace SafeFrame.Windows.Benchmarking;

/// <summary>Measures whole-system CPU (GetSystemTimes), memory load and process count.</summary>
public sealed class WindowsPerformanceSampler : IPerformanceSampler
{
    public async Task<PerformanceSample> SampleAsync(TimeSpan duration, string label, CancellationToken ct = default)
    {
        if (duration < TimeSpan.FromMilliseconds(250) || duration > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(duration));

        if (!GetSystemTimes(out var idle1, out var kernel1, out var user1))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var sw = Stopwatch.StartNew();
        await Task.Delay(duration, ct).ConfigureAwait(false);
        if (!GetSystemTimes(out var idle2, out var kernel2, out var user2))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

        // Kernel time includes idle time.
        long idle = idle2 - idle1;
        long total = (kernel2 - kernel1) + (user2 - user1);
        double cpu = total <= 0 ? 0 : Math.Clamp((total - idle) * 100.0 / total, 0, 100);

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref mem);

        var procs = Process.GetProcesses();
        int count = procs.Length;
        foreach (var p in procs) p.Dispose();

        return new PerformanceSample
        {
            DurationMs = (int)sw.ElapsedMilliseconds,
            CpuPercent = Math.Round(cpu, 1),
            MemoryLoadPercent = mem.dwMemoryLoad,
            ProcessCount = count,
            Label = label,
        };
    }
}
