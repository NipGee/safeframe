namespace SafeFrame.Core.Changes;

/// <summary>Registry of change kinds the engine understands. Anything else is rejected.</summary>
public static class ChangeKinds
{
    public const string PowerScheme = "PowerScheme";
    /// <summary>Priority class of one specific process instance (temporary, Game Mode only).</summary>
    public const string ProcessPriority = "ProcessPriority";
    /// <summary>Start type of an allowlisted Windows service (admin; via broker).</summary>
    public const string ServiceStartType = "ServiceStartType";
    /// <summary>StartupApproved state of one startup entry (exact raw bytes are restored).</summary>
    public const string StartupApproval = "StartupApproval";
}

/// <summary>A change shown to the user in the preview before anything is applied.</summary>
public sealed record ProposedChange
{
    public required string Kind { get; init; }
    public required string Target { get; init; }
    public required string DisplayName { get; init; }
    /// <summary>Value observed at scan time. Apply aborts if the live value drifted.</summary>
    public required string CurrentValue { get; init; }
    public required string CurrentDisplay { get; init; }
    public required string NewValue { get; init; }
    public required string NewDisplay { get; init; }
    public bool IsTemporary { get; init; }
}

public enum SessionStatus
{
    /// <summary>Apply in progress. If seen at startup, the app crashed mid-apply.</summary>
    InProgress,
    Applied,
    /// <summary>A step failed and all completed steps were reverted.</summary>
    RolledBack,
    /// <summary>A step failed and at least one revert also failed. Needs attention.</summary>
    RollbackFailed,
    /// <summary>User pressed Undo / Emergency Recovery and every entry was restored.</summary>
    Undone,
    /// <summary>Undo skipped some entries (value changed by something else) or failed.</summary>
    PartiallyUndone,
}

public enum EntryState { Pending, Applied, AlreadyInDesiredState, Failed, Reverted, RevertSkipped, RevertFailed }

public sealed class ChangeEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Kind { get; set; } = "";
    public string Target { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Before { get; set; } = "";
    public string BeforeDisplay { get; set; } = "";
    public string After { get; set; } = "";
    public string AfterDisplay { get; set; } = "";
    public EntryState State { get; set; } = EntryState.Pending;
    public DateTimeOffset? AppliedAt { get; set; }
    public DateTimeOffset? RevertedAt { get; set; }
    public string? Error { get; set; }
}

public sealed class ChangeSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? CompletedAt { get; set; }
    public string Source { get; set; } = "";
    public string Title { get; set; } = "";
    public bool IsTemporary { get; set; }
    public SessionStatus Status { get; set; } = SessionStatus.InProgress;
    public List<ChangeEntry> Entries { get; set; } = new();
    public List<string> Notes { get; set; } = new();

    /// <summary>True when the session still has changes in effect that Undo could restore.</summary>
    public bool CanUndo =>
        Status is SessionStatus.Applied or SessionStatus.PartiallyUndone or SessionStatus.RollbackFailed &&
        Entries.Any(e => e.State is EntryState.Applied or EntryState.RevertFailed or EntryState.RevertSkipped);
}
