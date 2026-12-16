using System;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;
using PaRuX.UITests.Infrastructure;
using PaRuX.UITests.PageObjects;
using Xunit;

namespace PaRuX.UITests.Tests;

/// <summary>Model Hub audio handoff against an isolated in-app fixture. No engine or download is used.</summary>
[Collection(UiTestCollection.Name)]
public sealed class AudioModelHubNavigationTests
{
    private static void Run(string step, Action<UiTestApplication> action)
    {
        using var app = new UiTestApplication(step, enableAudioModelHubFixture: true);
        try { action(app); }
        catch (Exception ex) { app.CaptureFailure(step, ex); throw; }
    }

    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI"), Trait("Category", "Accessibility")]
    public void Discover_task_selection_keeps_keyboard_focus_and_does_not_uncheck_the_selected_task()
        => Run(nameof(Discover_task_selection_keeps_keyboard_focus_and_does_not_uncheck_the_selected_task), app =>
        {
            var main = new MainWindowPage(app.MainWindow);
            main.OpenModelHub();
            main.SelectModelHubTab("ModelHub_Tab_Discover");
            const string filterId = "ModelHub_Discover_Filter_Audio";
            var filter = UiWait.ById(app.MainWindow, filterId, ControlType.Button);
            filter.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            filter.Focus();

            var keys = new KeyboardTraversalPage(app.MainWindow, app);
            UiWait.ForStable(() => keys.GetFocusedElementSafe()?.Properties.AutomationId.ValueOrDefault == filterId,
                "audio filter initially focused");
            Assert.Equal(ToggleState.Off, filter.Patterns.Toggle.Pattern.ToggleState.Value);
            keys.Tap(VirtualKeyShort.SPACE);
            VerifySelectionAndFocus();
            keys.Tap(VirtualKeyShort.SPACE);
            VerifySelectionAndFocus();

            void VerifySelectionAndFocus() => UiWait.ForStable(() =>
                keys.GetFocusedElementSafe()?.Properties.AutomationId.ValueOrDefault == filterId
                && filter.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On,
                "same audio filter selected and keyboard focused");
        });

    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI"), Trait("Category", "Models")]
    public void Music_card_opens_create_music()
        => Run(nameof(Music_card_opens_create_music), app =>
        {
            var main = new MainWindowPage(app.MainWindow);
            main.OpenModelHub();
            main.SelectModelHubTab("ModelHub_Tab_Discover");
            var action = UiWait.ById(app.MainWindow, "ModelHub_Discover_Action_audio:audio.music:engine:ace-step-1.5-turbo", ControlType.Button);
            action.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            action.Patterns.Invoke.PatternOrDefault?.Invoke();
            UiWait.ById(app.MainWindow, "Create_Mode_Music", ControlType.ListItem);
        });

    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI"), Trait("Category", "Models")]
    public void Speech_cards_open_media_generation_settings()
        => Run(nameof(Speech_cards_open_media_generation_settings), app =>
        {
            var main = new MainWindowPage(app.MainWindow);
            main.OpenModelHub();
            main.SelectModelHubTab("ModelHub_Tab_Discover");
            var tts = UiWait.ById(app.MainWindow, "ModelHub_Discover_Action_audio:audio.speak:engine:kokoro-tts", ControlType.Button);
            tts.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            tts.Patterns.Invoke.PatternOrDefault?.Invoke();
            UiWait.ById(app.MainWindow, "Settings_Category_MediaGeneration_Button", ControlType.Button);
        });
}
