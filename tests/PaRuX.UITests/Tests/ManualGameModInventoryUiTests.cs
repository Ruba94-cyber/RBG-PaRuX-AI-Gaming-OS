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
public sealed class ManualGameModInventoryUiTests
{
    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI"), Trait("Category", "Gaming")]
    public void PaRuX_mods_opens_a_scoped_empty_inventory_and_close_returns_focus()
    {
        const string testName = nameof(PaRuX_mods_opens_a_scoped_empty_inventory_and_close_returns_focus);
        const string fixtureName = "FlaUI mod inventory fixture";
        const string fixtureContents = "Disposable data, not a runnable executable.";
        const string statusId = "GameLibrary_CardMods_Status";
        const string closeId = "GameLibrary_CardMods_Close";
        UiTestApplication.WaitForCorePortReleased();
        UiTestApplication.AssertCorePortFree();
        using var app = new UiTestApplication(testName);
        try
        {
            // Under the test host's owned temporary data root. Never invoke Play/Launch.
            string marker = Path.Combine(app.DataRoot, "flaui-mod-inventory-data.exe");
            File.WriteAllText(marker, fixtureContents);
            var window = app.MainWindow;
            var page = new InstallProgressPage(app);
            page.Invoke(UiWait.ById(window, "Navigation_GameLibrary_Item", ControlType.ListItem));
            page.Invoke(UiWait.ById(window, "GamesToolsPage_InstallStage_Button", ControlType.Button));
            UiWait.ById(window, "GameLibrary_Section_Add");
            GamingSectionsPage.SelectSection(window, "Add");

            var add = UiWait.ById(window, "GameLibrary_Add_Button", ControlType.Button);
            UiWait.ForStable(() => add.Properties.IsEnabled.ValueOrDefault, "library ready for isolated add");
            UiWait.ById(window, "GameLibrary_Name_TextBox", ControlType.Edit).AsTextBox().Text = fixtureName;
            UiWait.ById(window, "GameLibrary_Path_TextBox", ControlType.Edit).AsTextBox().Text = marker;
            add.Patterns.Invoke.Pattern.Invoke();

            string library = Path.Combine(app.DataRoot, "server", "manual-games.json");
            UiWait.ForStable(() => File.Exists(library) && SharedFile.ReadAllText(library).Contains(fixtureName, StringComparison.Ordinal)
                && add.Properties.IsEnabled.ValueOrDefault, "isolated fixture saved and card refresh settled");
            using var data = JsonDocument.Parse(SharedFile.ReadAllText(library));
            var saved = Assert.Single(data.RootElement.GetProperty("Games").EnumerateArray(),
                entry => entry.GetProperty("Name").GetString() == fixtureName);
            Assert.Equal(marker, saved.GetProperty("ExecutablePath").GetString(), ignoreCase: true);
            string gameId = Assert.IsType<string>(saved.GetProperty("Id").GetString());
            string actionId = "GameLibrary_CardMods_" + gameId;
            var action = UiWait.ById(window, actionId, ControlType.Button);
            Assert.Contains(fixtureName, action.Name);
            Assert.True(action.Properties.IsKeyboardFocusable.ValueOrDefault);
            Assert.Null(window.FindFirstDescendant(cf => cf.ByAutomationId(statusId)));
            Assert.Null(window.FindFirstDescendant(cf => cf.ByAutomationId(closeId)));

            action.Patterns.Invoke.Pattern.Invoke();
            var status = UiWait.ById(window, statusId, ControlType.Text);
            UiWait.ForStable(() => status.Properties.Name.ValueOrDefault is
                "PaRuX found no tracked ZIP mods for this game. Other mods were not checked." or
                "PaRuX non ha trovato mod ZIP registrate per questo gioco. Le altre mod non sono state controllate.",
                "verified-empty tracked ZIP scope (not loading, unavailable, or all-mods empty)");

            var close = UiWait.ById(window, closeId, ControlType.Button);
            Assert.Contains(close.Name, new[] { "Close the PaRuX mod inventory", "Chiudi l'elenco delle mod PaRuX" });
            Assert.True(close.Properties.IsKeyboardFocusable.ValueOrDefault);
            close.Focus();
            UiWait.For(() => close.Properties.HasKeyboardFocus.ValueOrDefault, "inventory Close receives keyboard focus");
            Keyboard.Press(VirtualKeyShort.RETURN);
            UiWait.ForStable(() =>
                window.FindFirstDescendant(cf => cf.ByAutomationId(closeId)) == null &&
                window.FindFirstDescendant(cf => cf.ByAutomationId(statusId)) == null &&
                window.FindFirstDescendant(cf => cf.ByAutomationId(actionId))?.Properties.HasKeyboardFocus.ValueOrDefault == true,
                "inventory closes and focus returns to its exact game card action");

            UiWait.ById(window, "GameLibrary_Remove_" + gameId, ControlType.Button).Patterns.Invoke.Pattern.Invoke();
            UiWait.ById(window, "PrimaryButton", ControlType.Button).Patterns.Invoke.Pattern.Invoke();
            UiWait.ForStable(() => !SharedFile.ReadAllText(library).Contains(fixtureName, StringComparison.Ordinal) &&
                window.FindFirstDescendant(cf => cf.ByAutomationId(actionId)) == null, "only the fixture library entry is removed");
            Assert.Equal(fixtureContents, File.ReadAllText(marker));
        }
        catch (Exception ex)
        {
            app.CaptureFailure(testName, ex);
            throw;
        }
    }
}
