namespace SafeFrame.Core.Changes;

public interface IJournalStore
{
    IReadOnlyList<ChangeSession> LoadAll();
    /// <summary>Inserts or replaces a session and persists durably before returning.</summary>
    void Save(ChangeSession session);
}
