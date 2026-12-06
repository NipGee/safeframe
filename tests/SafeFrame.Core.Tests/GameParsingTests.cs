using SafeFrame.Core.GameMode;
using SafeFrame.Core.Games;

namespace SafeFrame.Core.Tests;

public class LauncherParserTests
{
    private const string LibraryFolders = """
        "libraryfolders"
        {
            "0"
            {
                "path"		"C:\\Program Files (x86)\\Steam"
                "apps" { "730" "123" }
            }
            "1"
            {
                "path"		"D:\\SteamLibrary"
            }
        }
        """;

    [Fact]
    public void Steam_library_paths_parsed_with_escapes()
    {
        var paths = SteamLibraryParser.LibraryPaths(LibraryFolders);
        Assert.Equal(new[] { @"C:\Program Files (x86)\Steam", @"D:\SteamLibrary" }, paths);
    }

    [Fact]
    public void Steam_app_manifest_parsed()
    {
        var acf = """
            "AppState"
            {
                "appid"		"1808500"
                "name"		"ARC Raiders"
                "installdir"		"ARC Raiders"
            }
            """;
        var g = SteamLibraryParser.ParseAppManifest(acf, @"D:\SteamLibrary\steamapps")!;
        Assert.Equal("steam:1808500", g.Id);
        Assert.Equal(@"D:\SteamLibrary\steamapps\common\ARC Raiders", g.InstallDirectory);
        Assert.Null(g.ExecutablePath);
    }

    [Theory]
    [InlineData("228980", "Steamworks Common Redistributables", "Steamworks Shared")]
    [InlineData("1", "Proton 9.0", "Proton 9.0")]
    [InlineData("2", "Evil", "..\\..\\Windows")]
    [InlineData("3", "Evil", "C:\\Windows")]
    public void Steam_tools_and_path_escapes_rejected(string id, string name, string dir)
    {
        var acf = $"\"AppState\" {{ \"appid\" \"{id}\" \"name\" \"{name}\" \"installdir\" \"{dir.Replace("\\", "\\\\")}\" }}";
        Assert.Null(SteamLibraryParser.ParseAppManifest(acf, @"D:\Lib\steamapps"));
    }

    [Fact]
    public void Malformed_vdf_does_not_throw() =>
        Assert.Empty(SteamLibraryParser.LibraryPaths("\"libraryfolders\" { \"0\" { \"path\" "));

    [Fact]
    public void Epic_manifest_parsed()
    {
        var json = """{"DisplayName":"Fortnite","InstallLocation":"D:\\Epic\\Fortnite","AppName":"Fortnite","LaunchExecutable":"FortniteGame/Binaries/Win64/FortniteLauncher.exe"}""";
        var g = EpicManifestParser.Parse(json)!;
        Assert.Equal("epic:Fortnite", g.Id);
        Assert.Equal(@"D:\Epic\Fortnite\FortniteGame\Binaries\Win64\FortniteLauncher.exe", g.ExecutablePath);
    }

    [Theory]
    [InlineData("""{"DisplayName":"X","InstallLocation":"D:\\X","AppName":"X","LaunchExecutable":"..\\..\\evil.exe"}""", false)]
    [InlineData("""{"DisplayName":"X","InstallLocation":"D:\\X","AppName":"X","LaunchExecutable":"C:\\evil.exe"}""", false)]
    public void Epic_launch_executable_cannot_escape_install_folder(string json, bool expectExe)
    {
        var g = EpicManifestParser.Parse(json)!;
        Assert.Equal(expectExe, g.ExecutablePath is not null);
    }

    [Fact]
    public void Epic_incomplete_or_invalid_ignored()
    {
        Assert.Null(EpicManifestParser.Parse("""{"DisplayName":"X","InstallLocation":"D:\\X","AppName":"X","bIsIncompleteInstall":true}"""));
        Assert.Null(EpicManifestParser.Parse("{ not json"));
        Assert.Null(EpicManifestParser.Parse("""{"DisplayName":"X"}"""));
    }
}

public class PathAndProcessSafetyTests
{
    private static bool Exists(string _) => true;

    [Theory]
    [InlineData(@"D:\Games\Game\game.exe", true)]
    [InlineData(@"""D:\Games\Game\game.exe""", true)]
    [InlineData(@"\\server\share\game.exe", false)]
    [InlineData(@"\\?\D:\game.exe", false)]
    [InlineData(@"\\.\PhysicalDrive0", false)]
    [InlineData(@"game.exe", false)]
    [InlineData(@"D:game.exe", false)]
    [InlineData(@"D:\Games\game.bat", false)]
    [InlineData(@"D:\Games\game.exe:evil", false)]
    [InlineData(@"D:\Games\*.exe", false)]
    [InlineData(@"C:\Windows\System32\cmd.exe", false)]
    [InlineData("", false)]
    public void Executable_path_validation(string input, bool ok)
    {
        Assert.Equal(ok, PathSafety.TryValidateExecutable(input, Exists, out var full, out var err));
        if (ok) Assert.Equal(@"D:\Games\Game\game.exe", full);
        else Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void Missing_file_rejected() =>
        Assert.False(PathSafety.TryValidateExecutable(@"D:\Games\game.exe", _ => false, out _, out _));

    [Fact]
    public void Traversal_is_normalized_before_checks()
    {
        Assert.True(PathSafety.TryValidateExecutable(@"D:\Games\x\..\Game\game.exe", Exists, out var full, out _));
        Assert.Equal(@"D:\Games\Game\game.exe", full);
        Assert.False(PathSafety.TryValidateExecutable(@"C:\Games\..\Windows\notepad.exe", Exists, out _, out _));
    }

    [Theory]
    [InlineData("EasyAntiCheat")]
    [InlineData("BEService")]
    [InlineData("vgc")]
    [InlineData("MsMpEng")]
    [InlineData("lsass")]
    [InlineData("audiodg")]
    [InlineData("explorer")]
    [InlineData("csrss")]
    [InlineData("SafeFrame")]
    public void Protected_processes(string name) => Assert.True(ProcessSafety.IsProtectedName(name));

    [Theory]
    [InlineData("OneDrive")]
    [InlineData("Discord")]
    [InlineData("chrome")]
    public void Ordinary_apps_not_protected(string name) => Assert.False(ProcessSafety.IsProtectedName(name));

    [Fact]
    public void Process_target_round_trips_and_rejects_garbage()
    {
        var start = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var t = ProcessTarget.Format(1234, start, @"D:\G\game.exe");
        Assert.True(ProcessTarget.TryParse(t, out var pid, out var s, out var p));
        Assert.Equal((1234, start, @"D:\G\game.exe"), (pid, s, p));
        Assert.False(ProcessTarget.TryParse("4|1|x", out _, out _, out _));
        Assert.False(ProcessTarget.TryParse("abc", out _, out _, out _));
        Assert.False(ProcessTarget.TryParse("100|-5|D:\\a.exe", out _, out _, out _));
    }
}
