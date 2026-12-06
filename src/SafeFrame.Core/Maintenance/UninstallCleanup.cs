using SafeFrame.Core.Changes;
using SafeFrame.Core.GameMode;

namespace SafeFrame.Core.Maintenance;

public sealed record UninstallReport(
    IReadOnlyList<ChangeSession> Recovered,
    IReadOnlyList<ChangeSession> RestoredByEmergency,
    IReadOnlyList<ChangeSession> StillInEffect,
    string? ArchiveFolder,
    string Summary);

/// <summary>
/// Runs before SafeFrame's files are removed. Always: roll back interrupted sessions and temporary
/// (Game Mode) changes, remove the sign-in recovery entry, and archive the journal and logs.
/// Persistent changes are restored only when the user asked for it (<paramref name="restoreAll"/>);
/// otherwise they are listed so the user knows exactly what SafeFrame left changed.
/// </summary>
public static class UninstallCleanup
{
    public static UninstallReport Run(ChangeEngine engine, IRecoveryRegistration? recovery, string dataDirectory, bool restoreAll, DateTimeOffset now)
    {
        var recovered = engine.RecoverOnStartup();
        var emergency = restoreAll ? engine.EmergencyRecovery() : Array.Empty<ChangeSession>();
        try { recovery?.Unregister(); } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }

        var remaining = engine.History().Where(s => s.CanUndo || s.Status is SessionStatus.InProgress or SessionStatus.RollbackFailed).ToList();
        var summary = BuildSummary(recovered, emergency, remaining, now);
        var archive = Archive(dataDirectory, summary, now);
        return new UninstallReport(recovered, emergency, remaining, archive, summary);
    }

    private static string BuildSummary(IReadOnlyList<ChangeSession> recovered, IReadOnlyList<ChangeSession> emergency, IReadOnlyList<ChangeSession> remaining, DateTimeOffset now)
    {
        var lines = new List<string> { $"SafeFrame uninstall summary — {now:yyyy-MM-dd HH:mm}", "" };
        lines.Add(recovered.Count == 0 ? "No temporary or interrupted changes needed restoring." : $"Restored {recovered.Count} temporary/interrupted session(s):");
        lines.AddRange(recovered.Select(s => $"  • {s.Title}: {s.Status}"));
        if (emergency.Count > 0)
        {
            lines.Add($"Emergency Recovery processed {emergency.Count} session(s):");
            lines.AddRange(emergency.Select(s => $"  • {s.Title}: {s.Status}"));
        }
        lines.Add("");
        if (remaining.Count == 0) lines.Add("Nothing changed by SafeFrame is still in effect.");
        else
        {
            lines.Add("Still in effect (SafeFrame did not undo these; change them back in Windows Settings if you want):");
            foreach (var s in remaining)
                foreach (var e in s.Entries.Where(e => e.State == EntryState.Applied || e.State == EntryState.RevertFailed))
                    lines.Add($"  • {e.DisplayName}: originally {e.BeforeDisplay}, now {e.AfterDisplay}  ({s.Title}, {s.StartedAt:yyyy-MM-dd})");
        }
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Copies journal + logs + summary to recovery-log\&lt;timestamp&gt;. Never deletes anything.</summary>
    private static string? Archive(string dataDirectory, string summary, DateTimeOffset now)
    {
        try
        {
            var dir = Path.Combine(dataDirectory, "recovery-log", now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "summary.txt"), summary);
            foreach (var name in new[] { "journal.json", "games.json", "benchmarks.json" })
            {
                var src = Path.Combine(dataDirectory, name);
                if (File.Exists(src)) File.Copy(src, Path.Combine(dir, name), overwrite: false);
            }
            var logs = Path.Combine(dataDirectory, "logs");
            if (Directory.Exists(logs))
            {
                var dest = Directory.CreateDirectory(Path.Combine(dir, "logs")).FullName;
                foreach (var f in Directory.EnumerateFiles(logs)) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), overwrite: false);
            }
            return dir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
