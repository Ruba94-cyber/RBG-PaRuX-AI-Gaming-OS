using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using PaRuX.UITests.Infrastructure;
using PaRuX.UITests.PageObjects;
using Xunit;

namespace PaRuX.UITests.Tests;

[Collection(UiTestCollection.Name)]
public sealed class SignInAppListUiTests
{
    private const string Prefix = "Settings_SignInApps_";
    private const string FixtureName = "FlaUI inert sign-in fixture";
    private const string FixtureContent = "This is fixture text, not an executable program.";

    // Real WinUI and isolated Core only: the list stays OFF, the .exe path points to non-executable
    // fixture text, and this test never invokes Run now, Console, or the Windows registration toggle.
    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI")]
    public void Disabled_sign_in_list_adds_edits_and_removes_an_inert_fixture()
    {
        const string testName = nameof(Disabled_sign_in_list_adds_edits_and_removes_an_inert_fixture);
        UiTestApplication.WaitForCorePortReleased();
        using var app = new UiTestApplication(testName);
        try
        {
            string flagFile = Path.Combine(app.DataRoot, "sign-in-inert-fixture.exe");
            File.WriteAllText(flagFile, FixtureContent);
            string store = Path.Combine(app.DataRoot, "server", "sign-in-apps.json");

            var controls = new InstallProgressPage(app);
            controls.Invoke(UiWait.ById(app.MainWindow, "Navigation_GameLibrary_Item"));
            controls.Invoke(UiWait.ById(app.MainWindow, "GamesToolsPage_SignInApps_Button"));
            _ = Find(app, "Section");
            UiWait.For(() =>
                app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(Prefix + "Run_Text"))
                    ?.Properties.Name.ValueOrDefault is { Length: > 0 },
                "the isolated Core after-sign-in list to load");
            AssertListOff(app);
            Assert.False(File.Exists(store));

            Find(app, "Name_TextBox").Patterns.Value.Pattern.SetValue(FixtureName);
            Find(app, "Path_TextBox").Patterns.Value.Pattern.SetValue(flagFile);
            controls.Invoke(Find(app, "Add_Button"));
            UiWait.For(() => SavedListMatches(store, flagFile, skipConsole: false), "saving the disabled fixture row");
            UiWait.For(() => FindRemove(app) is not null, "the added row to appear in Settings");
            AssertListOff(app);

            // Space on the actual checkbox exercises the WinUI Click handler that saves the row.
            AutomationElement skip = Find(app, "Skip_0");
            app.MainWindow.SetForeground();
            skip.Focus();
            Keyboard.Press(VirtualKeyShort.SPACE);
            UiWait.For(() => SavedListMatches(store, flagFile, skipConsole: true), "saving the row's Console skip flag");
            UiWait.For(() =>
                app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(Prefix + "Skip_0"))
                    ?.Patterns.Toggle.PatternOrDefault?.ToggleState.ValueOrDefault == ToggleState.On,
                "the saved skip flag to render");
            AssertListOff(app);

            controls.Invoke(Find(app, "Remove_0"));
            UiWait.For(() => SavedListMatches(store, flagFile, skipConsole: null), "removing the persisted fixture row");
            UiWait.ForStable(() => FindRemove(app) is null, "the removed row to disappear");
            AssertListOff(app);
            Assert.Equal(FixtureContent, File.ReadAllText(flagFile));
        }
        catch (Exception ex) { app.CaptureFailure(testName, ex); throw; }
    }

    private static AutomationElement Find(UiTestApplication app, string suffix) =>
        UiWait.ById(app.MainWindow, Prefix + suffix);

    private static AutomationElement? FindRemove(UiTestApplication app) =>
        app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(Prefix + "Remove_0"));

    private static void AssertListOff(UiTestApplication app) =>
        Assert.Equal(ToggleState.Off, Find(app, "Enabled_Toggle").Patterns.Toggle.Pattern.ToggleState.Value);

    private static bool SavedListMatches(string store, string path, bool? skipConsole)
    {
        try
        {
            // Share DELETE so polling cannot obstruct the production store's atomic replacement.
            using var file = new FileStream(store, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using JsonDocument document = JsonDocument.Parse(file);
            JsonElement root = document.RootElement;
            Assert.False(root.GetProperty("enabled").GetBoolean());
            Assert.False(root.TryGetProperty("lastRunSessionKey", out _));
            JsonElement rows = root.GetProperty("apps");
            if (skipConsole is null) return rows.GetArrayLength() == 0;
            if (rows.GetArrayLength() != 1) return false;
            JsonElement item = rows[0];
            return item.GetProperty("name").GetString() == FixtureName
                && item.GetProperty("path").GetString() == path
                && item.GetProperty("skipInConsole").GetBoolean() == skipConsole;
        }
        catch (IOException) { return false; }
    }
}
