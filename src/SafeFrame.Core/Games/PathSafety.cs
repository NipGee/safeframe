namespace SafeFrame.Core.Games;

/// <summary>
/// Validation for user-supplied executable paths. SafeFrame never passes these to a shell; it only
/// compares them with running processes. The checks still reject anything ambiguous.
/// </summary>
public static class PathSafety
{
    public static bool TryValidateExecutable(string? input, Func<string, bool> fileExists, out string fullPath, out string error)
    {
        fullPath = "";
        error = "";
        if (string.IsNullOrWhiteSpace(input)) { error = "No file was chosen."; return false; }
        var raw = input.Trim().Trim('"');
        if (raw.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || raw.Contains('*') || raw.Contains('?'))
        { error = "The path contains characters that are not allowed."; return false; }
        if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
        { error = "Network and device paths are not supported. Choose a game on a local drive."; return false; }
        if (!Path.IsPathFullyQualified(raw) || raw.Length < 4 || !char.IsLetter(raw[0]) || raw[1] != ':')
        { error = "Choose the game's .exe file on a local drive (for example D:\\Games\\Game\\game.exe)."; return false; }

        string normalized;
        try { normalized = Path.GetFullPath(raw); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { error = "The path is not valid."; return false; }

        if (!normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        { error = "Only .exe files can be added as games."; return false; }
        // Alternate data streams ("game.exe:evil") – reject any colon after the drive specifier.
        if (normalized.IndexOf(':', 2) >= 0)
        { error = "The path is not valid."; return false; }

        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(windir) &&
            normalized.StartsWith(windir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
        { error = "Programs inside the Windows folder can't be added as games."; return false; }

        if (!fileExists(normalized)) { error = "That file does not exist."; return false; }
        fullPath = normalized;
        return true;
    }
}
