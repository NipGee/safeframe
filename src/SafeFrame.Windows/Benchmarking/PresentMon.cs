using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.RegularExpressions;
using SafeFrame.Core.Benchmarking;
using SafeFrame.Core.Games;
using SafeFrame.Core.Privileged;

namespace SafeFrame.Windows.Benchmarking;

/// <summary>A PresentMon executable that passed SafeFrame's checks.</summary>
public sealed record PresentMonTool(string Path, string Signer, Version Version, string Sha256);

public sealed record CaptureRequest(int ProcessId, string ProcessName, int DurationSeconds, int StartDelaySeconds, string OutputCsvPath)
{
    public const int MinDuration = 10, MaxDuration = 600, MaxDelay = 60;
}

public enum CaptureAccess { Direct, NeedsAdminApproval }

/// <summary>
/// Finds and verifies Microsoft/Intel PresentMon (https://github.com/GameTechDev/PresentMon).
/// SafeFrame doesn't ship or download it; the user installs it and points SafeFrame to it.
/// Only Authenticode-signed PresentMon 2.x is accepted.
/// </summary>
public sealed class PresentMonLocator
{
    private readonly IExecutableInspector _inspector;
    public PresentMonLocator(IExecutableInspector inspector) => _inspector = inspector;

    public static IEnumerable<string> CandidatePaths()
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        }.Where(r => !string.IsNullOrEmpty(r)).Distinct();
        foreach (var root in roots)
        {
            foreach (var dir in new[] { Path.Combine(root, "Intel", "PresentMon"), Path.Combine(root, "PresentMon") })
            {
                if (!Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "PresentMon*.exe", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }); }
                catch (IOException) { continue; }
                foreach (var f in files)
                {
                    var n = System.IO.Path.GetFileName(f);
                    // The CLI capture tool, not the overlay/service binaries of the GUI package.
                    if (n.StartsWith("PresentMon-", StringComparison.OrdinalIgnoreCase) || n.Equals("PresentMon.exe", StringComparison.OrdinalIgnoreCase))
                        yield return f;
                }
            }
        }
    }

    /// <summary>Verifies a user-chosen or detected path. Returns null with a reason if unsuitable.</summary>
    public PresentMonTool? Verify(string path, out string reason)
    {
        if (!PathSafety.TryValidateExecutable(path, File.Exists, out var full, out var why)) { reason = why; return null; }
        var id = _inspector.Inspect(full);
        if (!id.SignatureValid || string.IsNullOrEmpty(id.Signer))
        { reason = "This file isn't digitally signed. SafeFrame only runs the signed PresentMon release."; return null; }
        var info = FileVersionInfo.GetVersionInfo(full);
        var metadata = string.Join(" ", info.ProductName, info.FileDescription, info.OriginalFilename, info.InternalName);
        // Identity check before anything is executed. Official PresentMon CLI releases (e.g.
        // PresentMon-2.6.1-x64.exe) carry no version resource, so a valid Intel Corporation
        // signature plus a PresentMon file name is accepted as well.
        var fileName = Path.GetFileName(full);
        bool intelSigned = string.Equals(id.Signer, IntelSigner, StringComparison.Ordinal);
        bool named = fileName.StartsWith("PresentMon", StringComparison.OrdinalIgnoreCase);
        if (!metadata.Contains("PresentMon", StringComparison.OrdinalIgnoreCase) && !(intelSigned && named))
        { reason = "This file doesn't identify itself as PresentMon (expected the Intel-signed PresentMon release)."; return null; }
        var (version, _) = QueryVersion(full);
        version ??= Version.TryParse(info.ProductVersion?.Split(' ', '+')[0], out var pv) ? pv : null;
        version ??= intelSigned ? VersionFromFileName(fileName) : null;
        if (version is null) { reason = "Couldn't read the PresentMon version. SafeFrame needs PresentMon 2.0 or newer (the command-line version)."; return null; }
        if (version.Major < 2) { reason = $"PresentMon {version} is too old; SafeFrame needs 2.0 or newer."; return null; }
        reason = "ok";
        return new PresentMonTool(full, id.Signer!, version, id.Sha256);
    }

    public const string IntelSigner = "Intel Corporation";

    /// <summary>"PresentMon-2.6.1-x64.exe" → 2.6.1. Only used for files with a verified Intel signature.</summary>
    public static Version? VersionFromFileName(string fileName)
    {
        var m = Regex.Match(fileName, @"^PresentMon-v?(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase);
        return m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0) : null;
    }

    /// <summary>Runs "--version" (signed file only, no elevation, 5 s limit).</summary>
    private static (Version? Version, string Output) QueryVersion(string exe)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("--version");
            using var p = Process.Start(psi);
            if (p is null) return (null, "");
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch (InvalidOperationException) { } return (null, ""); }
            var text = outTask.Result + " " + errTask.Result;
            if (text.Length > 4096) text = text[..4096];
            var m = Regex.Match(text, @"PresentMon\D{0,20}(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase);
            var v = m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0) : null;
            return (v, text);
        }
        catch (Win32Exception) { return (null, ""); }
    }
}

public interface IFrameCaptureRunner
{
    CaptureAccess Access { get; }
    /// <summary>Runs one capture and returns the CSV path. Throws <see cref="ElevationDeclinedException"/> if UAC is declined.</summary>
    Task<string> CaptureAsync(PresentMonTool tool, CaptureRequest request, CancellationToken ct);
}

/// <summary>
/// Runs PresentMon with a fixed, validated argument list. Real-time ETW capture needs
/// administrator rights or membership of "Performance Log Users"; without either, Windows asks
/// for approval (one prompt per capture, shown before the countdown so it never interrupts a game).
/// The executable is held open with write/delete sharing denied between verification and launch.
/// </summary>
public sealed class PresentMonRunner : IFrameCaptureRunner
{
    private const string SessionName = "SafeFrame_PresentMon";
    private readonly IExecutableInspector _inspector;

    public PresentMonRunner(IExecutableInspector inspector) => _inspector = inspector;

    public CaptureAccess Access => CanCaptureDirectly() ? CaptureAccess.Direct : CaptureAccess.NeedsAdminApproval;

    public static bool CanCaptureDirectly()
    {
        using var id = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(id);
        return principal.IsInRole(WindowsBuiltInRole.Administrator) ||
               principal.IsInRole(new SecurityIdentifier(WellKnownSidType.BuiltinPerformanceLoggingUsersSid, null));
    }

    public static IReadOnlyList<string> BuildArguments(CaptureRequest r)
    {
        Validate(r);
        return new[]
        {
            "--process_id", r.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--output_file", r.OutputCsvPath,
            "--delay", r.StartDelaySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--timed", r.DurationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--terminate_after_timed",
            "--terminate_on_proc_exit",
            "--no_console_stats",
            "--session_name", SessionName,
            "--stop_existing_session",
        };
    }

    public static void Validate(CaptureRequest r)
    {
        if (r.ProcessId <= 4) throw new ArgumentException("Invalid process.");
        if (r.DurationSeconds is < CaptureRequest.MinDuration or > CaptureRequest.MaxDuration) throw new ArgumentException("Duration out of range.");
        if (r.StartDelaySeconds is < 0 or > CaptureRequest.MaxDelay) throw new ArgumentException("Delay out of range.");
        var full = Path.GetFullPath(r.OutputCsvPath);
        if (full != r.OutputCsvPath || !full.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || full.Contains('"') || full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Invalid output path.");
    }

    public async Task<string> CaptureAsync(PresentMonTool tool, CaptureRequest request, CancellationToken ct)
    {
        var args = BuildArguments(request);
        Directory.CreateDirectory(Path.GetDirectoryName(request.OutputCsvPath)!);
        if (File.Exists(request.OutputCsvPath)) throw new IOException("Output file already exists.");

        Process? p;
        // Lock the executable against replacement, then re-check it is the exact file the user approved.
        using (var hold = new FileStream(tool.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var now = _inspector.Inspect(tool.Path);
            if (!now.SignatureValid || now.Sha256 != tool.Sha256 || now.Signer != tool.Signer)
                throw new InvalidOperationException("PresentMon.exe changed since it was checked. Choose it again on the Performance page.");
            p = Access == CaptureAccess.Direct ? StartDirect(tool.Path, args) : StartElevated(tool.Path, args);
        }
        using (p)
        {
            var limit = TimeSpan.FromSeconds(request.DurationSeconds + request.StartDelaySeconds + 30);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(limit);
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { /* elevated: it stops itself via --timed */ }
                throw new TimeoutException("PresentMon didn't finish in time.");
            }
        }
        if (!File.Exists(request.OutputCsvPath))
            throw new InvalidOperationException("PresentMon finished without writing frame data. The game may have closed, or it isn't using DirectX/Vulkan/OpenGL presentation that PresentMon can see.");
        return request.OutputCsvPath;
    }

    private static Process StartDirect(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi) ?? throw new InvalidOperationException("PresentMon didn't start.");
    }

    private static Process StartElevated(string exe, IReadOnlyList<string> args)
    {
        // ShellExecute needs a single string; every argument is validated (numbers, fixed words,
        // and an output path without quotes), so quoting is unambiguous.
        var line = string.Join(' ', args.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a));
        var psi = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", Arguments = line, WindowStyle = ProcessWindowStyle.Hidden };
        try { return Process.Start(psi) ?? throw new InvalidOperationException("PresentMon didn't start."); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new ElevationDeclinedException(); }
    }
}
