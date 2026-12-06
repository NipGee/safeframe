using System.Text;
using System.Text.Json;

namespace SafeFrame.Core.Games;

/// <summary>
/// Minimal reader for Valve's text KeyValues (".vdf"/".acf") format: quoted keys/values and nested
/// { } blocks. Read-only; malformed input yields a partial tree, never an exception escaping to callers.
/// </summary>
public sealed class VdfNode
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, VdfNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;
    public VdfNode? Child(string key) => Children.TryGetValue(key, out var c) ? c : null;

    public static VdfNode Parse(string text)
    {
        var root = new VdfNode();
        var stack = new Stack<VdfNode>();
        stack.Push(root);
        string? pendingKey = null;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '{')
            {
                var node = new VdfNode();
                if (pendingKey is not null) stack.Peek().Children[pendingKey] = node;
                stack.Push(node);
                pendingKey = null;
                i++;
                continue;
            }
            if (c == '}')
            {
                if (stack.Count > 1) stack.Pop();
                pendingKey = null;
                i++;
                continue;
            }
            if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                        sb.Append(text[i] switch { 'n' => '\n', 't' => '\t', _ => text[i] });
                    }
                    else sb.Append(text[i]);
                    i++;
                }
                i++; // closing quote
                var token = sb.ToString();
                if (pendingKey is null) pendingKey = token;
                else { stack.Peek().Values[pendingKey] = token; pendingKey = null; }
                continue;
            }
            i++; // unquoted junk: skip
        }
        return root;
    }
}

public static class SteamLibraryParser
{
    /// <summary>Returns the "path" of every library in libraryfolders.vdf.</summary>
    public static IReadOnlyList<string> LibraryPaths(string libraryFoldersVdf)
    {
        var root = VdfNode.Parse(libraryFoldersVdf);
        var folders = root.Child("libraryfolders") ?? root.Child("LibraryFolders");
        if (folders is null) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var (_, node) in folders.Children)
            if (node.Get("path") is { Length: > 0 } p) list.Add(p);
        // Very old format: "1" "D:\\SteamLibrary" as plain values
        foreach (var (k, v) in folders.Values)
            if (int.TryParse(k, out _) && v.Length > 2) list.Add(v);
        return list;
    }

    /// <summary>Parses one appmanifest_*.acf. Returns null for tools/redistributables or incomplete installs.</summary>
    public static DetectedGame? ParseAppManifest(string acfText, string steamappsDirectory)
    {
        var state = VdfNode.Parse(acfText).Child("AppState");
        if (state is null) return null;
        var appId = state.Get("appid");
        var name = state.Get("name");
        var dir = state.Get("installdir");
        if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dir)) return null;
        if (appId == "228980") return null; // Steamworks Common Redistributables
        if (name.Contains("Redistributable", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase)) return null;
        // installdir must be a single folder name: never let manifest content escape the library.
        if (dir.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 || dir.Contains("..")) return null;
        return new DetectedGame
        {
            Id = "steam:" + appId,
            Name = name,
            Source = GameSource.Steam,
            InstallDirectory = Path.Combine(steamappsDirectory, "common", dir),
        };
    }
}

public static class EpicManifestParser
{
    /// <summary>Parses one Epic Games Launcher ".item" manifest (JSON).</summary>
    public static DetectedGame? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string? S(string p) => r.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var name = S("DisplayName");
            var location = S("InstallLocation");
            var app = S("AppName") ?? S("MainGameAppName");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(location) || string.IsNullOrWhiteSpace(app)) return null;
            if (r.TryGetProperty("bIsIncompleteInstall", out var inc) && inc.ValueKind == JsonValueKind.True) return null;
            var launch = S("LaunchExecutable");
            string? exe = null;
            if (!string.IsNullOrWhiteSpace(launch) && !launch.Contains("..") && !Path.IsPathRooted(launch))
                exe = Path.Combine(location, launch.Replace('/', '\\'));
            return new DetectedGame { Id = "epic:" + app, Name = name, Source = GameSource.Epic, InstallDirectory = location, ExecutablePath = exe };
        }
        catch (JsonException) { return null; }
    }
}
