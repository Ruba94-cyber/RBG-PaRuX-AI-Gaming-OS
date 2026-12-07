using System;
using System.IO;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using PaRuX.UITests.Infrastructure;
using PaRuX.UITests.PageObjects;
using Xunit;

namespace PaRuX.UITests.Tests;

[Collection(UiTestCollection.Name)]
public sealed class LocalOnlyAndGamingHonestyCoverageTests
{
    private static void Run(string step, Action<UiTestApplication> action)
    {
        using var app = new UiTestApplication(step);
        try
        {
            action(app);
        }
        catch (Exception ex)
        {
            app.CaptureFailure(step, ex);
            throw;
        }
    }

    // The provider credential check sits below the fold of the Settings page and focusing its switch does not scroll it
    // into view. Step the enclosing ScrollViewer until the awaited text is on screen, bounded to 21 steps.
    private static void ScrollUntilOnScreen(AutomationElement anchor, Func<bool> isOnScreen, string description)
    {
        if (isOnScreen()) return;
        FlaUI.Core.Patterns.IScrollPattern? scroll = null;
        AutomationElement? current = anchor;
        for (int depth = 0; depth < 16 && scroll == null; depth++)
        {
            current = current?.Parent;
            if (current == null) break;
            scroll = current.Patterns.Scroll.PatternOrDefault;
        }
        if (scroll == null) return;

        // A second, slower sweep: in the full suite the page sometimes laid out after the 400 ms window had passed.
        foreach (int wait in new[] { 400, 1500 })
        for (int percent = 0; percent <= 100; percent += 5)
        {
            scroll.SetScrollPercent(-1, percent);
            try
            {
                UiWait.For(isOnScreen, description, TimeSpan.FromMilliseconds(wait));
                return;
            }
            catch (TimeoutException)
            {
                // Not on screen at this scroll position; try the next step.
            }
        }
    }

    [Fact, Trait("Category", "Smoke"), Trait("Category", "Settings"), Trait("Category", "Gaming")]
    public void Gaming_status_in_privacy_settings_is_reachable_and_shows_ready_state_word() => Run(
        nameof(Gaming_status_in_privacy_settings_is_reachable_and_shows_ready_state_word), app =>
        {
            var page = new LocalOnlyAndGamingHonestyPage(app.MainWindow, app);
            page.OpenSettings();
            page.SelectCategory("Settings_Category_PrivacyNetwork_Button");

            AutomationElement? gamingHeading = null;
            UiWait.For(() =>
            {
                gamingHeading = page.FindTextElement("GAMING");
                return gamingHeading != null && !gamingHeading.Properties.IsOffscreen.ValueOrDefault;
            }, "GAMING section heading in Privacy & Network");
            Assert.NotNull(gamingHeading);

            var statusText = page.GetGamingStatusText();
            Assert.NotNull(statusText);
            Assert.Contains("Ready", statusText.Name, StringComparison.Ordinal);
            Assert.Contains("heavy AI stays unloaded until requested", statusText.Name, StringComparison.Ordinal);

            var enterButton = page.GetEnterGamingButton();
            UiWait.AssertEnabled(enterButton, "Enter Gaming Mode button should be enabled when not gaming");

            var exitButton = page.GetExitGamingButton();
            Assert.False(exitButton.IsEnabled, "Exit Gaming Mode button should be disabled when not gaming");
        });

    [Fact, Trait("Category", "Smoke"), Trait("Category", "Settings"), Trait("Category", "Gaming")]
    public void Gaming_orchestrator_status_control_in_settings_is_reachable_and_shows_state_word() => Run(
        nameof(Gaming_orchestrator_status_control_in_settings_is_reachable_and_shows_state_word), app =>
        {
            var page = new LocalOnlyAndGamingHonestyPage(app.MainWindow, app);
            page.OpenSettings();
            page.SelectCategory("Settings_Category_GamingAISharing_Button");

            AutomationElement? orchestratorHeading = null;
            UiWait.For(() =>
            {
                orchestratorHeading = page.FindTextElement("GAMING & AI RESOURCE SHARING");
                return orchestratorHeading != null && !orchestratorHeading.Properties.IsOffscreen.ValueOrDefault;
            }, "GAMING & AI RESOURCE SHARING section heading");
            Assert.NotNull(orchestratorHeading);

            var refreshButton = UiWait.ById(app.MainWindow, "Settings_Gaming_Refresh_Button", ControlType.Button);
            UiWait.AssertEnabled(refreshButton, "Refresh status button must be enabled");

            var enterButton = UiWait.ById(app.MainWindow, "Settings_Gaming_Enter_Button", ControlType.Button);
            Assert.NotNull(enterButton);

            var exitButton = UiWait.ById(app.MainWindow, "Settings_Gaming_Exit_Button", ControlType.Button);
            Assert.NotNull(exitButton);

            var badge = page.GetGamingStatusBadge();
            Assert.NotNull(badge);
            Assert.False(string.IsNullOrWhiteSpace(badge.Name), "Gaming status badge should display a state word");
        });

    private const string ProviderCheckHeading = "PROVIDER CREDENTIAL CHECK (OPTIONAL)";
    private const string ProviderCheckOff = "Provider check is off. Chat remains local.";
    private const string ProviderCheckDisclosure =
        "Chat runs locally. This optional check sends your API key to the selected provider over HTTPS and reads its model list. "
        + "It does not send chats, files, or prompts, and it cannot enable cloud chat.";

    private static bool Hidden(AutomationElement? element) =>
        element == null || element.Properties.IsOffscreen.ValueOrDefault;

    [Fact, Trait("Category", "Smoke"), Trait("Category", "Settings"), Trait("Category", "Models")]
    public void Provider_credential_check_is_optional_off_by_default_and_does_not_enable_cloud_chat() => Run(
        nameof(Provider_credential_check_is_optional_off_by_default_and_does_not_enable_cloud_chat), app =>
        {
            var page = new LocalOnlyAndGamingHonestyPage(app.MainWindow, app);
            page.OpenSettings();
            page.SelectCategory("Settings_Category_Models_Button");

            UiWait.For(() => page.FindExactTextElement(ProviderCheckHeading) != null,
                "exact provider credential check heading");
            UiWait.For(() => page.FindExactTextElement(ProviderCheckDisclosure) != null,
                "exact disclosure of key-only HTTPS check, no chat/file/prompt egress and no cloud chat");

            var toggle = page.GetCloudFallbackToggle();
            var togglePattern = Assert.IsAssignableFrom<FlaUI.Core.Patterns.ITogglePattern>(
                toggle.Patterns.Toggle.PatternOrDefault);
            Assert.Equal(ToggleState.Off, togglePattern.ToggleState.Value);

            ScrollUntilOnScreen(toggle, () => !Hidden(page.FindExactTextElement(ProviderCheckOff)),
                "provider credential check off and local chat status on screen");
            UiWait.For(() => !Hidden(page.FindExactTextElement(ProviderCheckOff)),
                "provider credential check off and local chat status visible");
            Assert.True(Hidden(page.GetSaveCloudFallbackButton()), "Save must be unavailable while the check is off.");
            Assert.True(Hidden(page.GetTestCloudFallbackButton()), "Provider check action must be unavailable while off.");
        });

    [Fact, Trait("Category", "Smoke"), Trait("Category", "Settings"), Trait("Category", "Models")]
    public void Provider_check_requires_explicit_save_and_can_be_turned_off_without_contacting_a_provider() => Run(
        nameof(Provider_check_requires_explicit_save_and_can_be_turned_off_without_contacting_a_provider), app =>
        {
            var page = new LocalOnlyAndGamingHonestyPage(app.MainWindow, app);
            page.OpenSettings();
            page.SelectCategory("Settings_Category_Models_Button");

            var toggle = page.GetCloudFallbackToggle();
            ScrollUntilOnScreen(toggle, () => !toggle.Properties.IsOffscreen.ValueOrDefault,
                "provider credential check switch on screen");
            page.ToggleSwitch(toggle);
            const string guidance = "Choose a provider, paste an API key and a model id, then Save.";
            AutomationElement? guidanceText = null;
            UiWait.For(() => (guidanceText = page.FindExactTextElement(guidance)) != null,
                "explicit setup guidance instead of an enabled credential check");
            page.ScrollSettingsContentUntilOnScreen(guidanceText!, "provider setup guidance on screen");

            AutomationElement? saveButton = null;
            UiWait.For(() => (saveButton = page.GetSaveCloudFallbackButton()) != null,
                "Save button in provider check form");
            page.ScrollSettingsContentUntilOnScreen(saveButton!, "provider Save button on screen");
            Assert.Equal("Save", saveButton!.Name);
            UiWait.AssertEnabled(saveButton, "Save remains an explicit action.");

            var testButton = page.GetTestCloudFallbackButton();
            Assert.NotNull(testButton);
            Assert.Equal("Check saved key and model list", testButton.Name);
            Assert.False(testButton.IsEnabled, "An unsaved form must not be able to contact a provider.");
            Assert.NotNull(page.GetCloudFallbackApiKeyBox());
            Assert.NotNull(page.FindExactTextElement(ProviderCheckDisclosure));
            Assert.NotNull(page.FindExactTextElement(
                "The saved key is encrypted for your Windows account. Turning this setting off removes the saved key."));

            // No credentials are entered and the test never presses Save or Check. Turning it off is
            // the explicit UI action; the service regression tests independently check key deletion and no inference egress.
            page.ToggleSwitch(toggle);
            ScrollUntilOnScreen(toggle, () => !Hidden(page.FindExactTextElement(ProviderCheckOff)),
                "returned to provider check off state");
            UiWait.For(() => !Hidden(page.FindExactTextElement(ProviderCheckOff)),
                "turning off collapses setup and preserves local chat");
            Assert.True(Hidden(page.GetSaveCloudFallbackButton()));
            Assert.True(Hidden(page.GetTestCloudFallbackButton()));
        });

    [Fact, Trait("Category", "Smoke"), Trait("Category", "Chat"), Trait("Category", "Gaming")]
    public void Chat_header_paused_state_wording_is_consistent_with_settings_gaming_active_state() => Run(
        nameof(Chat_header_paused_state_wording_is_consistent_with_settings_gaming_active_state), app =>
        {
            string marker = Path.Combine(app.LocalAiStateRoot, "game-active.json");
            Directory.CreateDirectory(app.LocalAiStateRoot);
            File.WriteAllText(marker, "{\"started\":\"" + DateTime.UtcNow.ToString("o") + "\"}");

            AutomationElement? profileText = null;
            UiWait.For(() =>
            {
                profileText = app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("Chat_Header_Profile_Text"));
                return profileText != null && string.Equals(profileText.Name, "Paused for gaming", StringComparison.Ordinal);
            }, "Chat header ProfileText displaying 'Paused for gaming'");
            Assert.NotNull(profileText);
            Assert.Equal("Paused for gaming", profileText.Name);

            var returnButton = UiWait.ById(app.MainWindow, "Chat_Header_ReturnToAi_Button", ControlType.Button);
            Assert.Equal("Return to AI", returnButton.Name);
            Assert.False(returnButton.Properties.IsOffscreen.ValueOrDefault, "Return to AI button should be visible");

            var page = new LocalOnlyAndGamingHonestyPage(app.MainWindow, app);
            page.OpenSettings();
            page.SelectCategory("Settings_Category_PrivacyNetwork_Button");

            var statusText = page.GetGamingStatusText();
            Assert.Contains("ACTIVE", statusText.Name, StringComparison.Ordinal);
            Assert.Contains("AI jobs, coding agents, Computer Use, and the bubble are suspended", statusText.Name, StringComparison.Ordinal);

            var enterButton = page.GetEnterGamingButton();
            Assert.False(enterButton.IsEnabled, "Enter Gaming Mode button should be disabled when gaming is active");

            var exitButton = page.GetExitGamingButton();
            UiWait.AssertEnabled(exitButton, "Exit Gaming Mode button should be enabled when gaming is active");
        });

    [Fact, Trait("Category", "Smoke"), Trait("Category", "Chat"), Trait("Category", "Gaming")]
    public void Chat_header_and_settings_revert_to_ready_when_gaming_mode_cleared() => Run(
        nameof(Chat_header_and_settings_revert_to_ready_when_gaming_mode_cleared), app =>
        {
            string marker = Path.Combine(app.LocalAiStateRoot, "game-active.json");
            Directory.CreateDirectory(app.LocalAiStateRoot);
            File.WriteAllText(marker, "{\"started\":\"" + DateTime.UtcNow.ToString("o") + "\"}");

            UiWait.For(() =>
            {
                var btn = app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("Chat_Header_ReturnToAi_Button"));
                return btn != null && !btn.Properties.IsOffscreen.ValueOrDefault;
            }, "Chat_Header_ReturnToAi_Button visible while gaming active");

            File.Delete(marker);

            UiWait.For(() =>
            {
                var profileText = app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("Chat_Header_Profile_Text"));
                return profileText != null && string.Equals(profileText.Name, "Model idle", StringComparison.Ordinal);
            }, "Chat header ProfileText reverting to 'Model idle'");

            UiWait.For(() =>
            {
                var btn = app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("Chat_Header_ReturnToAi_Button"));
                return btn == null || btn.Properties.IsOffscreen.ValueOrDefault;
            }, "Chat_Header_ReturnToAi_Button hidden after gaming ends");

            var page = new LocalOnlyAndGamingHonestyPage(app.MainWindow, app);
            page.OpenSettings();
            page.SelectCategory("Settings_Category_PrivacyNetwork_Button");

            var statusText = page.GetGamingStatusText();
            Assert.Contains("Ready", statusText.Name, StringComparison.Ordinal);

            var enterButton = page.GetEnterGamingButton();
            UiWait.AssertEnabled(enterButton, "Enter Gaming Mode button should be enabled after gaming ends");

            var exitButton = page.GetExitGamingButton();
            Assert.False(exitButton.IsEnabled, "Exit Gaming Mode button should be disabled after gaming ends");
        });

    [Fact, Trait("Category", "Smoke"), Trait("Category", "Chat"), Trait("Category", "Models")]
    public void No_visible_text_in_chat_or_model_hub_claims_ai_runs_in_cloud_by_default() => Run(
        nameof(No_visible_text_in_chat_or_model_hub_claims_ai_runs_in_cloud_by_default), app =>
        {
            var profileText = UiWait.ById(app.MainWindow, "Chat_Header_Profile_Text", ControlType.Text);
            Assert.Equal("Model idle", profileText.Name);

            var routeReasonBtn = UiWait.ById(app.MainWindow, "Chat_SimpleMode_RouteReason_Button", ControlType.Button);
            Assert.StartsWith("Why this model?", routeReasonBtn.Name, StringComparison.Ordinal);

            var incognitoBtn = UiWait.ById(app.MainWindow, "MainWindow_NewIncognitoChat_Button", ControlType.Button);
            Assert.NotNull(incognitoBtn);

            var page = new LocalOnlyAndGamingHonestyPage(app.MainWindow, app);
            page.OpenModelHub();

            UiWait.ById(app.MainWindow, "ModelHub_Search_TextBox", ControlType.Edit);

            // The Model Hub no longer has a marketing intro; its local-only honesty lives in the suggestions disclosure,
            // which says candidates are public-feed metadata and nothing is downloaded or routed without review.
            AutomationElement? disclosure = null;
            UiWait.For(() =>
            {
                disclosure = page.FindTextElement("nothing is downloaded, validated or routed until you review it");
                return disclosure != null;
            }, "Model Hub no-automatic-download disclosure");
            Assert.NotNull(disclosure);
            Assert.Contains("Chosen from public model feeds by how well they fit this PC", disclosure.Name, StringComparison.Ordinal);
        });

    [Fact, Trait("Category", "Smoke"), Trait("Category", "Settings")]
    public void Settings_privacy_and_agent_sections_reinforce_local_only_honesty() => Run(
        nameof(Settings_privacy_and_agent_sections_reinforce_local_only_honesty), app =>
        {
            var page = new LocalOnlyAndGamingHonestyPage(app.MainWindow, app);
            page.OpenSettings();
            page.SelectCategory("Settings_Category_PrivacyNetwork_Button");

            AutomationElement? localNetworkNotice = null;
            UiWait.For(() =>
            {
                localNetworkNotice = page.FindTextElement("Off by default. When enabled, PaRuX binds only to the selected private IPv4 address over HTTPS. No cloud, UPnP, router changes, or Internet exposure.");
                return localNetworkNotice != null;
            }, "Local network privacy notice");
            Assert.NotNull(localNetworkNotice);

            page.SelectCategory("Settings_Category_Agents_Button");

            AutomationElement? agentNotice = null;
            UiWait.For(() =>
            {
                agentNotice = page.FindTextElement("entirely on this machine, no cloud involved.");
                return agentNotice != null;
            }, "Agent command center local execution notice");
            Assert.NotNull(agentNotice);
        });
}
