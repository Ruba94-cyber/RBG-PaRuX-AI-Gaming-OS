using FlaUI.Core.Definitions;
using PaRuX.UITests.Infrastructure;
using PaRuX.UITests.PageObjects;
using Xunit;

namespace PaRuX.UITests.Tests;

[Collection(UiTestCollection.Name)]
public sealed class PlayniteLauncherFocusUiTests
{
    [Fact, Trait("Category", "FlaUI"), Trait("Category", "Regression"), Trait("Category", "Accessibility")]
    public void Back_restores_focus_to_the_Playnite_launcher_entry_that_opened_each_subpage()
    {
        using var app = new UiTestApplication(nameof(Back_restores_focus_to_the_Playnite_launcher_entry_that_opened_each_subpage));
        new MainWindowPage(app.MainWindow).OpenSettings();
        new SettingsCategoriesPage(app.MainWindow).SelectCategory("Gaming & AI Sharing");
        var keys = new KeyboardTraversalPage(app.MainWindow, app);

        // These are view navigation controls only; no Console, Desktop or Streaming action is invoked.
        Invoke("Settings_Playnite_OpenLauncher_Button");
        Invoke("PlayniteLauncher_Settings_Button");
        Invoke("PlayniteLauncher_Shortcuts_Button");
        Invoke("PlayniteLauncher_ShortcutsBack_Button");
        VerifyFocus("PlayniteLauncher_Shortcuts_Button");
        Invoke("PlayniteLauncher_Back_Button");
        VerifyFocus("PlayniteLauncher_Settings_Button");

        void Invoke(string id) =>
            UiWait.ById(app.MainWindow, id, ControlType.Button).Patterns.Invoke.Pattern.Invoke();

        void VerifyFocus(string id) => UiWait.ForStable(
            () => keys.GetFocusedElementSafe()?.Properties.AutomationId.ValueOrDefault == id, $"focus returned to {id}");
    }
}
