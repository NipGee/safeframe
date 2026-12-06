namespace SafeFrame.Core.Changes;

/// <summary>
/// Applies one kind of documented, reversible setting. A handler must be able to revert using
/// only the strings stored in the journal, so recovery works after a crash or restart.
/// </summary>
public interface IChangeHandler
{
    string Kind { get; }

    /// <summary>Reads the live value of <paramref name="target"/>.</summary>
    string ReadCurrent(string target);

    /// <summary>Human-readable form of a stored value (e.g. power plan name for a GUID).</summary>
    string Describe(string target, string value);

    /// <summary>
    /// Re-validates a value against the handler's own allowlist. Called before every apply AND every
    /// revert, so a tampered journal cannot be used to push an unsupported value.
    /// </summary>
    bool IsAllowed(string target, string value, out string reason);

    void Apply(string target, string value);
}

/// <summary>
/// Implemented by handlers whose targets can disappear on their own (e.g. a process that exited).
/// When the target no longer exists there is nothing left to restore, so revert counts as done.
/// </summary>
public interface IEphemeralTargetHandler
{
    bool TargetExists(string target);
}
