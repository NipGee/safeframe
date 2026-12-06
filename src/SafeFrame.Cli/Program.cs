using System.Text.Json;
using System.Text.Json.Serialization;
using SafeFrame.Core.Analysis;
using SafeFrame.Core.Changes;
using SafeFrame.Windows;

// SafeFrame CLI — read-only analysis plus recovery commands (used by the sign-in recovery entry,
// the uninstaller, and for support when the UI can't start). There is intentionally no "apply"
// command: applying changes requires the preview + confirmation flow in the app.

var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
var json = args.Contains("--json");
string? dataDir = null;
var di = Array.IndexOf(args, "--data-dir");
if (di >= 0 && di + 1 < args.Length) dataDir = args[di + 1];

if (cmd == "uninstall-cleanup" && !Directory.Exists(dataDir ?? AppServices.DefaultDataDirectory))
{
    // This user never ran SafeFrame: nothing to restore or archive, and don't create a data folder
    // during uninstall. Still remove a stray sign-in entry if one exists.
    try { new SafeFrame.Windows.GameMode.RunKeyRecoveryRegistration(AppServices.RecoveryCliPath, null).Unregister(); }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
    Console.WriteLine("SafeFrame has no data for this user; nothing to restore.");
    return 0;
}

var services = AppServices.Create(dataDir);
var jsonOptions = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

switch (cmd)
{
    case "scan":
    {
        var snap = await services.Probe.CaptureAsync();
        var recs = services.Recommendations.Evaluate(snap);
        if (json) { Console.WriteLine(JsonSerializer.Serialize(new { snapshot = snap, recommendations = recs }, jsonOptions)); break; }
        PrintSnapshot(snap);
        Console.WriteLine();
        Console.WriteLine($"Recommendations ({recs.Count}) — analysis only, nothing was changed:");
        foreach (var r in recs)
        {
            var tag = r.IsActionable ? "can apply in app" : r.BlockedReason is not null ? "blocked: " + r.BlockedReason : "advice";
            Console.WriteLine($"  • [{r.Risk} risk / est. {r.EstimatedImpact} impact] {r.Title}  ({tag})");
            foreach (var c in r.ProposedChanges)
                Console.WriteLine($"      preview: {c.DisplayName}: {c.CurrentDisplay} → {c.NewDisplay}");
        }
        break;
    }
    case "sample":
    {
        var s = await services.Sampler.SampleAsync(TimeSpan.FromSeconds(3), "cli");
        Console.WriteLine(json ? JsonSerializer.Serialize(s, jsonOptions)
            : $"CPU {s.CpuPercent}% | memory {s.MemoryLoadPercent}% | {s.ProcessCount} processes (over {s.DurationMs} ms; not an FPS measurement)");
        break;
    }
    case "history":
    {
        var h = services.Changes.History();
        if (json) { Console.WriteLine(JsonSerializer.Serialize(h, jsonOptions)); break; }
        if (h.Count == 0) Console.WriteLine("No changes have been made by SafeFrame.");
        foreach (var s in h)
        {
            Console.WriteLine($"{s.StartedAt:g}  {s.Status,-16} {s.Title}  [{s.Id}]");
            foreach (var e in s.Entries)
                Console.WriteLine($"     {e.DisplayName}: {e.BeforeDisplay} → {e.AfterDisplay}  ({e.State}){(e.Error is null ? "" : " — " + e.Error)}");
        }
        break;
    }
    case "undo":
    {
        if (args.Length < 2 || !Guid.TryParse(args[1], out var id)) { Console.Error.WriteLine("usage: safeframe-cli undo <session-id>"); return 2; }
        var r = services.Changes.Undo(id);
        Console.WriteLine($"Session {r.Id}: {r.Status}");
        break;
    }
    case "recover":
    {
        // Rolls back interrupted sessions and temporary (Game Mode) changes. Safe to run any time.
        var r = services.Changes.RecoverOnStartup();
        Console.WriteLine(r.Count == 0 ? "Nothing to recover." : string.Join(Environment.NewLine, r.Select(s => $"{s.Title}: {s.Status}")));
        // Remove the sign-in recovery entry once nothing temporary remains in effect.
        if (services.Recovery is { IsRegistered: true } reg &&
            !services.Changes.History().Any(s => s.IsTemporary && (s.CanUndo || s.Status == SessionStatus.InProgress)))
            reg.Unregister();
        break;
    }
    case "games":
    {
        // Read-only: lists games found in launcher metadata and saved profiles.
        var scan = services.Library.Scan();
        foreach (var g in scan.Games)
            Console.WriteLine($"  [{g.Source}] {g.Name}  ({g.Id}){(g.ExecutablePath is null ? "" : "  exe: " + g.ExecutablePath)}");
        if (scan.Games.Count == 0) Console.WriteLine("No games found in Steam, Epic or GOG metadata.");
        foreach (var w in scan.Warnings) Console.WriteLine("Warning: " + w);
        var profiles = services.Profiles.Profiles();
        Console.WriteLine($"Profiles: {profiles.Count}; Game Mode {(services.Profiles.Settings().Enabled ? "on" : "off")}");
        foreach (var p in profiles) Console.WriteLine($"  {p.Name}: {p.ExecutablePath} (enabled={p.Enabled})");
        break;
    }
    case "uninstall-cleanup":
    {
        // Called by the installer before files are removed (and by "Prepare to uninstall" in the app).
        // Restores temporary/interrupted changes, removes the sign-in entry, archives the journal.
        // --restore-all also runs Emergency Recovery for persistent changes (the user chose this).
        var report = SafeFrame.Core.Maintenance.UninstallCleanup.Run(services.Changes, services.Recovery, services.DataDirectory,
            restoreAll: args.Contains("--restore-all"), DateTimeOffset.Now);
        Console.WriteLine(report.Summary);
        if (report.ArchiveFolder is not null) Console.WriteLine($"{Environment.NewLine}Journal and logs kept in: {report.ArchiveFolder}");
        break;
    }
    case "presentmon":
    {
        // Checks a PresentMon executable the way the app does (signature, identity, version). Captures nothing.
        if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal)) { Console.Error.WriteLine("usage: safeframe-cli presentmon <path-to-PresentMon.exe>"); return 2; }
        var tool = new SafeFrame.Windows.Benchmarking.PresentMonLocator(new SafeFrame.Windows.Games.ExecutableInspector()).Verify(args[1], out var why);
        Console.WriteLine(tool is null ? "Not usable: " + why : $"OK: PresentMon {tool.Version}, signed by {tool.Signer}, SHA-256 {tool.Sha256}");
        Console.WriteLine(SafeFrame.Windows.Benchmarking.PresentMonRunner.CanCaptureDirectly()
            ? "This account can capture without an administrator prompt."
            : "Captures will ask for administrator approval (not admin / not in Performance Log Users).");
        return tool is null ? 1 : 0;
    }
    case "analyze":
    case "compare":
    {
        // Offline, read-only analysis of PresentMon CSV files the user already has.
        var files = args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal) && a != dataDir).ToList();
        if ((cmd == "analyze" && files.Count != 1) || (cmd == "compare" && files.Count != 2))
        {
            Console.Error.WriteLine(cmd == "analyze" ? "usage: safeframe-cli analyze <presentmon.csv>" : "usage: safeframe-cli compare <baseline.csv> <after.csv>");
            return 2;
        }
        try
        {
            var caps = files.Select((f, i) => SafeFrame.Windows.Benchmarking.FrameBenchmarkService.BenchmarkCapture(
                Path.GetFullPath(f), i == 0 ? "Baseline" : "After", SafeFrame.Windows.Benchmarking.FrameBenchmarkService.DefaultSegments, "PresentMon CSV")).ToList();
            if (cmd == "analyze")
            {
                var c = caps[0];
                if (json) { Console.WriteLine(JsonSerializer.Serialize(c, jsonOptions)); break; }
                Console.WriteLine($"{c.Application}: {c.Segments.Count} segments. {c.Notes}");
                foreach (var s in c.Segments)
                    Console.WriteLine($"  {s.DurationSeconds,6:0.0}s  avg {s.AverageFps,6:0.0} fps | 1% low {s.OnePercentLowFps,6:0.0} | 0.1% low {s.PointOnePercentLowFps,6:0.0} | p99 {s.P99FrameTimeMs,5:0.00} ms | sd {s.FrameTimeStdDevMs,5:0.00} ms | stutters {s.Stutters}" +
                        (s.GpuBoundShare is { } g ? $" | GPU-bound {g:P0}" : ""));
                var hint = SafeFrame.Core.Benchmarking.FrameComparer.GpuBoundHint(c.Segments);
                if (hint is not null) Console.WriteLine(hint);
            }
            else
            {
                var rows = SafeFrame.Core.Benchmarking.FrameComparer.Compare(caps[0].Segments, caps[1].Segments);
                if (json) { Console.WriteLine(JsonSerializer.Serialize(rows, jsonOptions)); break; }
                Console.WriteLine(SafeFrame.Core.Benchmarking.BenchmarkReport.Markdown(caps[0].Application, caps.Take(1).ToList(), caps.Skip(1).ToList(), rows,
                    SafeFrame.Core.Benchmarking.FrameComparer.GpuBoundHint(caps.SelectMany(c => c.Segments))));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Couldn't analyze: " + ex.Message);
            return 1;
        }
        break;
    }
    case "emergency-recovery":
    {
        if (!args.Contains("--confirm"))
        {
            Console.Error.WriteLine("This restores every setting SafeFrame changed to its original value. Re-run with --confirm.");
            return 2;
        }
        var r = services.Changes.EmergencyRecovery();
        Console.WriteLine(r.Count == 0 ? "Nothing to restore." : string.Join(Environment.NewLine, r.Select(s => $"{s.Title}: {s.Status}")));
        services.Recovery?.Unregister();
        break;
    }
    default:
        Console.WriteLine("""
            SafeFrame CLI (safeframe-cli)
              scan [--json]                 Read-only system analysis and recommendations
              sample [--json]               3-second CPU/memory/process sample (not FPS)
              history [--json]              Show the change journal
              undo <session-id>             Undo one session
              games                         List detected games and saved profiles (read-only)
              presentmon <PresentMon.exe>   Check that SafeFrame can use this PresentMon (no capture)
              analyze <file.csv> [--json]   Frame-time statistics from a PresentMon CSV
              compare <base.csv> <after.csv> Before/after comparison with 95% confidence intervals
              recover                       Roll back interrupted/temporary changes
              emergency-recovery --confirm  Restore everything SafeFrame changed
              uninstall-cleanup [--restore-all]  Pre-uninstall: restore temporary changes, archive journal
              --data-dir <path>             Use a different data folder
            """);
        break;
}
return 0;

static void PrintSnapshot(SystemSnapshot s)
{
    Console.WriteLine($"Windows : {s.Os.ProductName} {s.Os.DisplayVersion} (build {s.Os.Build}, {s.Os.Edition})");
    Console.WriteLine($"CPU     : {s.Cpu.Name} — {s.Cpu.PhysicalCores} cores / {s.Cpu.LogicalProcessors} threads");
    foreach (var g in s.Gpus) Console.WriteLine($"GPU     : {g.Name} — driver {g.DriverVersion} ({g.DriverDate:d})");
    Console.WriteLine($"Memory  : {s.Memory.TotalGiB:0.0} GB, {s.Memory.LoadPercent}% in use");
    foreach (var d in s.Drives) Console.WriteLine($"Drive   : {d.Name} {d.Media} {d.Format} — {d.FreeBytes / 1e9:0} GB free of {d.TotalBytes / 1e9:0} GB{(d.IsSystemDrive ? " (system)" : "")}");
    Console.WriteLine($"Power   : {s.Power.ActiveScheme?.Name} (available: {string.Join(", ", s.Power.AvailableSchemes.Select(p => p.Name))})");
    var e = s.Environment;
    Console.WriteLine($"Env     : admin={e.IsAdmin} battery={e.HasBattery} onBattery={e.OnBattery} vm={e.IsVirtualMachine} managed={e.IsManagedDevice} supported={e.IsSupportedOs} sMode={e.IsSMode} powerPolicy={e.PowerSchemePolicyControlled}");
    Console.WriteLine($"Startup : {s.StartupItems.Count} items | Services: {s.Services.Total} ({s.Services.Running} running) | Processes: {s.ProcessCount}");
    foreach (var w in s.ProbeWarnings) Console.WriteLine($"Warning : {w}");
}
