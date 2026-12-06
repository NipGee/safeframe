using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;
using FlaUI.UIA3;
using Microsoft.Win32;

namespace SafeFrame.App.UiTests;

/// <summary>
/// Launches the real SafeFrame.exe with SAFEFRAME_DATA pointing at a throwaway folder and walks the UI.
/// The tests never toggle "Allow changes" and never press Apply, Undo or any privileged button.
/// </summary>
[Trait("Category", "UI")]
public sealed class SmokeTests : IDisposable
{
    private static readonly string[] Tabs =
        { "Dashboard", "Recommendations", "Game Mode", "Game Profiles", "Services", "Startup", "Performance", "History", "Recovery" };

    private readonly string _data = Path.Combine(Path.GetTempPath(), "sf-ui-" + Guid.NewGuid().ToString("N"));
    private readonly Application _app;
    private readonly UIA3Automation _automation = new();
    private readonly Window _window;
    private readonly string[] _runBefore = RunValueNames();

    public SmokeTests()
    {
        Directory.CreateDirectory(_data);
        var psi = new System.Diagnostics.ProcessStartInfo(AppPath()) { UseShellExecute = false };
        psi.Environment["SAFEFRAME_DATA"] = _data;
        _app = Application.Launch(psi);
        _window = Retry.WhileNull(() => _app.GetMainWindow(_automation), TimeSpan.FromSeconds(30)).Result
                  ?? throw new InvalidOperationException("SafeFrame window did not appear.");
    }

    public void Dispose()
    {
        try { _app.Close(); } catch (Exception) { /* fall through to kill */ }
        for (var i = 0; i < 50 && !_app.HasExited; i++) Thread.Sleep(100);
        try { if (!_app.HasExited) _app.Kill(); } catch (InvalidOperationException) { }
        _app.Dispose();
        _automation.Dispose();
        try { Directory.Delete(_data, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string AppPath()
    {
        // <artifacts>\bin\SafeFrame.App.UiTests\<config>\ -> <artifacts>\bin\SafeFrame.App\<config>\SafeFrame.exe
        var here = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var path = Path.Combine(here.Parent!.Parent!.FullName, "SafeFrame.App", here.Name, "SafeFrame.exe");
        return File.Exists(path) ? path : throw new FileNotFoundException("Build the solution first.", path);
    }

    private static string[] RunValueNames()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        return k?.GetValueNames().OrderBy(n => n).ToArray() ?? Array.Empty<string>();
    }

    private Tab TabControl() => _window.FindFirstDescendant(cf => cf.ByControlType(ControlType.Tab)).AsTab();

    [Fact]
    public void Starts_in_analysis_only_mode()
    {
        Assert.StartsWith("SafeFrame", _window.Title);
        var banner = Retry.WhileNull(() => _window.FindFirstDescendant(cf => cf.ByAutomationId("ModeBanner")), TimeSpan.FromSeconds(10)).Result;
        Assert.NotNull(banner);
        Assert.Contains("Analysis-only", banner!.Name);
        var allow = _window.FindFirstDescendant(cf => cf.ByAutomationId("AllowChanges")).AsCheckBox();
        Assert.False(allow.IsChecked);
    }

    [Fact]
    public void Every_tab_opens_and_buttons_have_accessible_names()
    {
        var tab = TabControl();
        var names = tab.TabItems.Select(t => t.Name).ToArray();
        Assert.Equal(Tabs, names);

        foreach (var name in Tabs)
        {
            var item = tab.TabItems.Single(t => t.Name == name);
            item.Select();
            Retry.WhileFalse(() => item.IsSelected, TimeSpan.FromSeconds(5));
            Assert.True(item.IsSelected, name);
            Assert.False(_app.HasExited, $"App exited after opening {name}");

            // Screen readers announce buttons by name; an unnamed button is unusable for them.
            var unnamed = _window.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .Where(b => b.IsOffscreen == false && string.IsNullOrWhiteSpace(b.Name))
                // Scroll bar arrows/page regions are exposed through the ScrollBar control itself.
                .Where(b => b.Parent?.ControlType != ControlType.ScrollBar)
                .Select(b => b.AutomationId)
                .ToArray();
            Assert.True(unnamed.Length == 0, $"{name}: buttons without accessible names: {string.Join(", ", unnamed)}");
        }
    }

    private void OpenTab(string name)
    {
        var item = TabControl().TabItems.Single(t => t.Name == name);
        item.Select();
        Retry.WhileFalse(() => item.IsSelected, TimeSpan.FromSeconds(5));
    }

    private Button ButtonNamed(string name) =>
        Retry.WhileNull(() => _window.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName(name))), TimeSpan.FromSeconds(10)).Result?.AsButton()
        ?? throw new InvalidOperationException($"Button '{name}' not found.");

    /// <summary>Commands are disabled while the startup scan runs.</summary>
    private Button EnabledButton(string name)
    {
        var b = ButtonNamed(name);
        Assert.True(Retry.WhileFalse(() => b.IsEnabled, TimeSpan.FromSeconds(30)).Result, $"'{name}' never became enabled");
        return b;
    }

    [Fact]
    public void Development_build_reports_updates_disabled_and_cannot_install()
    {
        OpenTab("Recovery");
        EnabledButton("Check for updates").Invoke();
        var status = _window.FindFirstDescendant(cf => cf.ByAutomationId("UpdateStatus"));
        Assert.True(Retry.WhileFalse(() => status.Name.Contains("aren't configured"), TimeSpan.FromSeconds(10)).Result, status.Name);
        Assert.False(ButtonNamed("Download and install…").IsEnabled);
    }

    [Fact]
    public void Declining_prepare_to_uninstall_does_nothing()
    {
        OpenTab("Recovery");
        // Invoke via a pattern call on a worker thread: the confirmation is modal and blocks the UI thread.
        var button = EnabledButton("Prepare to uninstall…");
        _ = Task.Run(() => button.Invoke());
        var dialog = Retry.WhileNull(() => _window.ModalWindows.FirstOrDefault(), TimeSpan.FromSeconds(10)).Result;
        Assert.NotNull(dialog);
        Assert.Equal("Prepare to uninstall", dialog!.Title);
        var no = dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("No"))).AsButton();
        no.Invoke();
        Retry.WhileTrue(() => _window.ModalWindows.Length > 0, TimeSpan.FromSeconds(5));
        Assert.Empty(_window.ModalWindows);
        Assert.False(Directory.Exists(Path.Combine(_data, "recovery-log")));
    }

    [Fact]
    public void Browsing_the_app_changes_nothing()
    {
        foreach (var item in TabControl().TabItems) item.Select();
        Thread.Sleep(1500);

        var journal = Path.Combine(_data, "journal.json");
        if (File.Exists(journal))
            Assert.DoesNotContain("\"Applied\"", File.ReadAllText(journal));
        Assert.Equal(_runBefore, RunValueNames()); // no sign-in recovery entry was registered
        Assert.DoesNotContain(System.Diagnostics.Process.GetProcessesByName("SafeFrame.Broker"), _ => true);
    }
}
