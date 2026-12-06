using System.Text.Json;
using System.Text.Json.Serialization;

namespace SafeFrame.Core.Persistence;

/// <summary>Small JSON document stored with temp-file + replace so a crash never leaves it half-written.</summary>
public sealed class AtomicJsonFile<T> where T : class, new()
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly object _gate = new();

    public AtomicJsonFile(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    }

    public string FilePath => _path;

    public T Load()
    {
        lock (_gate)
        {
            foreach (var candidate in new[] { _path, _path + ".bak" })
            {
                if (!File.Exists(candidate)) continue;
                try { return JsonSerializer.Deserialize<T>(File.ReadAllText(candidate), Options) ?? new T(); }
                catch (JsonException) { /* try backup */ }
            }
            return new T();
        }
    }

    public void Save(T value)
    {
        lock (_gate)
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
            if (File.Exists(_path)) File.Replace(tmp, _path, _path + ".bak", ignoreMetadataErrors: true);
            else File.Move(tmp, _path);
        }
    }
}
