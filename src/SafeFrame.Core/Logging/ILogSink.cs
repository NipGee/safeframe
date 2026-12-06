using System.Text.Json;

namespace SafeFrame.Core.Logging;

/// <summary>Structured, local-only event log. Never sent anywhere.</summary>
public interface ILogSink
{
    void Write(string eventName, IReadOnlyDictionary<string, object?>? properties = null);
}

public sealed class NullLogSink : ILogSink
{
    public static readonly NullLogSink Instance = new();
    public void Write(string eventName, IReadOnlyDictionary<string, object?>? properties = null) { }
}

/// <summary>
/// JSON-lines log with redaction of the user's profile path and account name so logs can be
/// shared for support without exposing personal information.
/// </summary>
public sealed class JsonlLogSink : ILogSink
{
    private readonly string _directory;
    private readonly object _gate = new();

    public JsonlLogSink(string directory)
    {
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    public void Write(string eventName, IReadOnlyDictionary<string, object?>? properties = null)
    {
        var record = new Dictionary<string, object?>
        {
            ["ts"] = DateTimeOffset.Now.ToString("O"),
            ["event"] = eventName,
        };
        if (properties is not null)
            foreach (var (k, v) in properties)
                record[k] = v is string s ? Redactor.Redact(s) : v;

        var line = JsonSerializer.Serialize(record);
        var file = Path.Combine(_directory, $"safeframe-{DateTime.Now:yyyyMMdd}.jsonl");
        lock (_gate)
        {
            try { File.AppendAllText(file, line + Environment.NewLine); }
            catch (IOException) { /* logging must never break the app */ }
        }
    }
}

public static class Redactor
{
    public static string Redact(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
            value = value.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        var user = Environment.UserName;
        if (!string.IsNullOrEmpty(user) && user.Length >= 3)
            value = value.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
        return value;
    }
}
