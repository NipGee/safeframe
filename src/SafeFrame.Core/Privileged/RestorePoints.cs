namespace SafeFrame.Core.Privileged;

public enum RestorePointOutcome
{
    Created,
    /// <summary>Windows skipped it because one was created recently (default: 24 hours).</summary>
    SkippedRecent,
    /// <summary>System Protection is off for the system drive.</summary>
    Disabled,
    /// <summary>The user declined the administrator prompt.</summary>
    Declined,
    Failed,
}

public sealed record RestorePointResult(RestorePointOutcome Outcome, string Message)
{
    public string Note => Outcome switch
    {
        RestorePointOutcome.Created => "A Windows restore point was created first.",
        RestorePointOutcome.SkippedRecent => "Windows skipped a new restore point because one was created recently; that one still covers this change.",
        RestorePointOutcome.Disabled => "No restore point: System Protection is turned off on this PC. SafeFrame's own Undo still works.",
        RestorePointOutcome.Declined => "No restore point: administrator approval was declined.",
        _ => "No restore point could be created (" + Message + "). SafeFrame's own Undo still works.",
    };
}

public interface IRestorePointService
{
    RestorePointResult Create(string description);
}

/// <summary>Marker for handlers whose changes deserve a Windows restore point first (e.g. services).</summary>
public interface IRestorePointWorthyHandler { }
