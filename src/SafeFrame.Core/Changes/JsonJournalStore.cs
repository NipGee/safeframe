using System.Text.Json;
using System.Text.Json.Serialization;

namespace SafeFrame.Core.Changes;

/// <summary>
/// Change journal stored as JSON. Writes go to a temp file that atomically replaces the journal,
/// keeping the previous copy as <c>.bak</c>, so a crash mid-write never corrupts history.
/// A named mutex serialises access between the UI and CLI processes.
/// </summary>
public sealed class JsonJournalStore : IJournalStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly string _mutexName;

    public JsonJournalStore(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // Mutex name derived from the path so tests using temp folders don't contend.
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(_path.ToUpperInvariant())))[..16];
        _mutexName = $"Local\\SafeFrame.Journal.{hash}";
    }

    public string FilePath => _path;

    public IReadOnlyList<ChangeSession> LoadAll() => WithLock(ReadUnlocked);

    public void Save(ChangeSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        WithLock(() =>
        {
            var all = ReadUnlocked();
            var idx = all.FindIndex(s => s.Id == session.Id);
            if (idx >= 0) all[idx] = session; else all.Add(session);
            WriteUnlocked(all);
            return 0;
        });
    }

    private List<ChangeSession> ReadUnlocked()
    {
        foreach (var candidate in new[] { _path, _path + ".bak" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var json = File.ReadAllText(candidate);
                if (string.IsNullOrWhiteSpace(json)) continue;
                return JsonSerializer.Deserialize<List<ChangeSession>>(json, Options) ?? new();
            }
            catch (JsonException)
            {
                // Fall through to the backup copy. Never silently discard: preserve the bad file.
                var quarantine = candidate + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                try { File.Copy(candidate, quarantine, overwrite: false); } catch (IOException) { }
            }
        }
        return new();
    }

    private void WriteUnlocked(List<ChangeSession> sessions)
    {
        var tmp = _path + ".tmp";
        var json = JsonSerializer.Serialize(sessions, Options);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(fs))
        {
            writer.Write(json);
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }
        if (File.Exists(_path))
            File.Replace(tmp, _path, _path + ".bak", ignoreMetadataErrors: true);
        else
            File.Move(tmp, _path);
    }

    private T WithLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, _mutexName);
        bool owned = false;
        try
        {
            try { owned = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw new TimeoutException("Timed out waiting for the change journal lock.");
            return action();
        }
        finally
        {
            if (owned) mutex.ReleaseMutex();
        }
    }
}
