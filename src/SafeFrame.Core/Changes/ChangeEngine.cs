using SafeFrame.Core.Logging;
using SafeFrame.Core.Recommendations;
using SafeFrame.Core.Safety;

namespace SafeFrame.Core.Changes;

public sealed class ChangeRejectedException(string message) : Exception(message);

/// <summary>
/// Transactional, journaled application of changes.
/// <list type="number">
/// <item>Safety policy is re-checked (never trust the UI).</item>
/// <item>Each step: live value is compared with the previewed value (abort on drift), a Pending
/// entry holding the before-value is persisted (write-ahead), the change is applied and verified.</item>
/// <item>Any failure reverts all completed steps in reverse order.</item>
/// </list>
/// </summary>
public sealed class ChangeEngine
{
    private readonly IReadOnlyDictionary<string, IChangeHandler> _handlers;
    private readonly IJournalStore _journal;
    private readonly ILogSink _log;
    private readonly Privileged.IRestorePointService? _restorePoints;

    public ChangeEngine(IEnumerable<IChangeHandler> handlers, IJournalStore journal, ILogSink? log = null,
        Privileged.IRestorePointService? restorePoints = null)
    {
        _handlers = handlers.ToDictionary(h => h.Kind, StringComparer.Ordinal);
        _journal = journal;
        _log = log ?? NullLogSink.Instance;
        _restorePoints = restorePoints;
    }

    public IReadOnlyList<ChangeSession> History() =>
        _journal.LoadAll().OrderByDescending(s => s.StartedAt).ToList();

    /// <summary>Applies a recommendation after the user confirmed its preview.</summary>
    public ChangeSession Apply(Recommendation recommendation, SafetyContext context, bool userConfirmedExtraRisk = false)
    {
        var decision = SafetyPolicy.Evaluate(recommendation, context);
        if (decision.Verdict == SafetyVerdict.Blocked)
            throw new ChangeRejectedException(decision.Reason);
        if (decision.Verdict == SafetyVerdict.RequiresExtraConfirmation && !userConfirmedExtraRisk)
            throw new ChangeRejectedException("This medium-risk change needs explicit extra confirmation.");

        return ApplyChanges(recommendation.ProposedChanges, recommendation.Id, recommendation.Title);
    }

    /// <summary>
    /// Lower-level apply, also used for "Restore defaults". Callers outside this class must go
    /// through <see cref="Apply"/> or an equally gated path.
    /// </summary>
    internal ChangeSession ApplyChanges(IReadOnlyList<ProposedChange> changes, string source, string title)
    {
        if (changes.Count == 0) throw new ChangeRejectedException("Nothing to apply.");

        // Validate everything up front so we never start a session we know will fail.
        foreach (var c in changes)
        {
            var handler = GetHandler(c.Kind);
            if (!handler.IsAllowed(c.Target, c.NewValue, out var why))
                throw new ChangeRejectedException($"{c.DisplayName}: {why}");
        }

        // Restore point first for system-level changes (e.g. services). Declining the admin prompt
        // means the change itself can't be made either, so stop before touching anything.
        Privileged.RestorePointResult? restorePoint = null;
        if (_restorePoints is not null && changes.Any(c => GetHandler(c.Kind) is Privileged.IRestorePointWorthyHandler))
        {
            restorePoint = _restorePoints.Create("SafeFrame: " + title);
            if (restorePoint.Outcome == Privileged.RestorePointOutcome.Declined)
                throw new ChangeRejectedException("Administrator approval was declined. Nothing was changed.");
        }

        var session = new ChangeSession
        {
            Source = source,
            Title = title,
            IsTemporary = changes.Any(c => c.IsTemporary),
        };
        if (restorePoint is not null) session.Notes.Add(restorePoint.Note);
        _journal.Save(session);
        _log.Write("session.start", new Dictionary<string, object?> { ["session"] = session.Id, ["source"] = source });

        var completed = new List<ChangeEntry>();
        try
        {
            foreach (var change in changes)
            {
                var handler = GetHandler(change.Kind);
                var live = handler.ReadCurrent(change.Target);
                if (!string.Equals(live, change.CurrentValue, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"{change.DisplayName} changed since the scan (now '{handler.Describe(change.Target, live)}'). Please rescan and review again.");

                var entry = new ChangeEntry
                {
                    Kind = change.Kind,
                    Target = change.Target,
                    DisplayName = change.DisplayName,
                    Before = live,
                    BeforeDisplay = handler.Describe(change.Target, live),
                    After = change.NewValue,
                    AfterDisplay = handler.Describe(change.Target, change.NewValue),
                };
                session.Entries.Add(entry);

                if (string.Equals(live, change.NewValue, StringComparison.OrdinalIgnoreCase))
                {
                    entry.State = EntryState.AlreadyInDesiredState;
                    _journal.Save(session);
                    continue;
                }

                _journal.Save(session); // write-ahead: before-value is durable before we touch the OS
                try
                {
                    handler.Apply(change.Target, change.NewValue);
                    // Count it as completed immediately so a failed verify still gets reverted.
                    completed.Add(entry);
                    var verify = handler.ReadCurrent(change.Target);
                    if (!string.Equals(verify, change.NewValue, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"{change.DisplayName} did not take effect (Windows reports '{handler.Describe(change.Target, verify)}').");
                    entry.State = EntryState.Applied;
                    entry.AppliedAt = DateTimeOffset.Now;
                    _journal.Save(session);
                }
                catch (Exception ex)
                {
                    entry.State = EntryState.Failed;
                    entry.Error = ex.Message;
                    throw;
                }
            }

            session.Status = SessionStatus.Applied;
            session.CompletedAt = DateTimeOffset.Now;
            if (session.Entries.All(e => e.State == EntryState.AlreadyInDesiredState))
                session.Notes.Add("Everything was already set as proposed; nothing was changed.");
            _journal.Save(session);
            _log.Write("session.applied", new Dictionary<string, object?> { ["session"] = session.Id });
            return session;
        }
        catch (Exception ex)
        {
            session.Notes.Add("Apply failed: " + ex.Message);
            var allReverted = RevertEntries(Enumerable.Reverse(completed), force: true, session);
            session.Status = allReverted ? SessionStatus.RolledBack : SessionStatus.RollbackFailed;
            session.CompletedAt = DateTimeOffset.Now;
            _journal.Save(session);
            _log.Write("session.rolledback", new Dictionary<string, object?>
            {
                ["session"] = session.Id, ["ok"] = allReverted, ["error"] = ex.Message,
            });
            return session;
        }
    }

    /// <summary>
    /// Undo one session. Entries whose live value no longer matches what SafeFrame set are skipped
    /// (something else changed them since) unless <paramref name="force"/> is true.
    /// </summary>
    public ChangeSession Undo(Guid sessionId, bool force = false)
    {
        var session = _journal.LoadAll().FirstOrDefault(s => s.Id == sessionId)
            ?? throw new ChangeRejectedException("Session not found in the change journal.");
        if (!session.CanUndo)
            throw new ChangeRejectedException("This session has nothing left to undo.");

        var targets = session.Entries
            .Where(e => e.State is EntryState.Applied or EntryState.RevertFailed or EntryState.RevertSkipped)
            .Reverse();
        var ok = RevertEntries(targets, force, session);
        session.Status = ok ? SessionStatus.Undone : SessionStatus.PartiallyUndone;
        _journal.Save(session);
        _log.Write("session.undo", new Dictionary<string, object?> { ["session"] = session.Id, ["ok"] = ok, ["force"] = force });
        return session;
    }

    /// <summary>
    /// Emergency recovery: restore every change SafeFrame still has in effect, newest first,
    /// regardless of later modifications, so the original pre-SafeFrame values win.
    /// </summary>
    public IReadOnlyList<ChangeSession> EmergencyRecovery()
    {
        var results = new List<ChangeSession>();
        foreach (var s in _journal.LoadAll().Where(s => s.CanUndo || s.Status == SessionStatus.InProgress)
                                             .OrderByDescending(s => s.StartedAt))
        {
            if (s.Status == SessionStatus.InProgress)
                results.Add(RecoverInterrupted(s));
            else
                results.Add(Undo(s.Id, force: true));
        }
        _log.Write("recovery.emergency", new Dictionary<string, object?> { ["sessions"] = results.Count });
        return results;
    }

    /// <summary>
    /// Startup recovery: roll back sessions interrupted by a crash or power loss, and restore
    /// temporary (Game Mode) sessions still in effect. Safe to call on every launch.
    /// </summary>
    public IReadOnlyList<ChangeSession> RecoverOnStartup()
    {
        var results = new List<ChangeSession>();
        foreach (var s in _journal.LoadAll().OrderByDescending(s => s.StartedAt))
        {
            if (s.Status == SessionStatus.InProgress)
                results.Add(RecoverInterrupted(s));
            else if (s.IsTemporary && s.CanUndo)
                results.Add(Undo(s.Id, force: false));
        }
        if (results.Count > 0)
            _log.Write("recovery.startup", new Dictionary<string, object?> { ["sessions"] = results.Count });
        return results;
    }

    private ChangeSession RecoverInterrupted(ChangeSession session)
    {
        // Pending entries may or may not have reached the OS; restoring the before-value is correct either way.
        var targets = session.Entries
            .Where(e => e.State is EntryState.Pending or EntryState.Applied or EntryState.Failed)
            .Reverse();
        session.Notes.Add("SafeFrame closed unexpectedly while applying this; rolling back.");
        var ok = RevertEntries(targets, force: true, session);
        session.Status = ok ? SessionStatus.RolledBack : SessionStatus.RollbackFailed;
        session.CompletedAt ??= DateTimeOffset.Now;
        _journal.Save(session);
        return session;
    }

    private bool RevertEntries(IEnumerable<ChangeEntry> entries, bool force, ChangeSession session)
    {
        bool allOk = true;
        foreach (var entry in entries.ToList())
        {
            try
            {
                var handler = GetHandler(entry.Kind);
                if (handler is IEphemeralTargetHandler eph && !eph.TargetExists(entry.Target))
                {
                    entry.State = EntryState.Reverted;
                    entry.RevertedAt = DateTimeOffset.Now;
                    entry.Error = null;
                    session.Notes.Add($"{entry.DisplayName}: no longer running, nothing to restore.");
                    continue;
                }
                if (!handler.IsAllowed(entry.Target, entry.Before, out var why))
                    throw new InvalidOperationException("Refusing to restore an unsupported value: " + why);

                var live = handler.ReadCurrent(entry.Target);
                if (string.Equals(live, entry.Before, StringComparison.OrdinalIgnoreCase))
                {
                    entry.State = EntryState.Reverted;
                    entry.RevertedAt = DateTimeOffset.Now;
                    continue;
                }
                if (!force && !string.Equals(live, entry.After, StringComparison.OrdinalIgnoreCase))
                {
                    entry.State = EntryState.RevertSkipped;
                    entry.Error = $"Skipped: it was changed to '{handler.Describe(entry.Target, live)}' after SafeFrame's change. Use Emergency Recovery to force the original value.";
                    allOk = false;
                    continue;
                }

                handler.Apply(entry.Target, entry.Before);
                var verify = handler.ReadCurrent(entry.Target);
                if (!string.Equals(verify, entry.Before, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Windows did not accept the original value.");
                entry.State = EntryState.Reverted;
                entry.RevertedAt = DateTimeOffset.Now;
                entry.Error = null;
            }
            catch (Exception ex)
            {
                entry.State = EntryState.RevertFailed;
                entry.Error = "Restore failed: " + ex.Message;
                allOk = false;
            }
            finally
            {
                _journal.Save(session);
            }
        }
        return allOk;
    }

    private IChangeHandler GetHandler(string kind) =>
        _handlers.TryGetValue(kind, out var h) ? h : throw new ChangeRejectedException($"Unsupported change type '{kind}'.");
}
