using System;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using PaRuX.UITests.Infrastructure;
using PaRuX.UITests.PageObjects;
using Xunit;

namespace PaRuX.UITests.Tests;

/// <summary>Model Hub media section: Standard / Uncensored lane tabs for the media catalogue. Observes controls only;
/// no download or install is invoked. Compile-checked; run on a desktop session when UI coverage is exercised.</summary>
[Collection(UiTestCollection.Name)]
public sealed class ModelHubMediaCatalogueCoverageTests
{
    private static void Run(string step, Action<UiTestApplication> action, bool enableMediaSearchFixture = false)
    {
        using var app = new UiTestApplication(step, enableMediaSearchFixture: enableMediaSearchFixture);
        try { action(app); }
        catch (Exception ex) { app.CaptureFailure(step, ex); throw; }
    }

    [Fact, Trait("Category", "Regression"), Trait("Category", "Models")]
    public void Media_section_offers_standard_and_uncensored_lanes() => Run(
        nameof(Media_section_offers_standard_and_uncensored_lanes), app =>
        {
            new MainWindowPage(app.MainWindow).OpenModelHub();
            // The media catalogue lives on the Media tab of the Model Hub selector bar.
            AutomationElement? mediaTab = null;
            UiWait.For(() => (mediaTab = app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("ModelHub_Tab_Media"))) != null,
                "Model Hub Media tab");
            if (mediaTab!.Patterns.SelectionItem.PatternOrDefault != null) mediaTab.Patterns.SelectionItem.Pattern.Select();
            else mediaTab.Click();
            UiWait.ById(app.MainWindow, "ModelHub_MediaLane_Standard", ControlType.Button);
            UiWait.ById(app.MainWindow, "ModelHub_MediaLane_Uncensored", ControlType.Button);
            UiWait.ById(app.MainWindow, "ModelHub_MediaDiscovery_Search", ControlType.Edit);
            UiWait.ById(app.MainWindow, "ModelHub_MediaDiscovery_Search_Button", ControlType.Button);
        });

    [Fact, Trait("Category", "Regression"), Trait("Category", "Models")]
    public void Media_search_uses_selected_lane_and_requires_consent_before_download() => Run(
        nameof(Media_search_uses_selected_lane_and_requires_consent_before_download), app =>
        {
            new MainWindowPage(app.MainWindow).OpenModelHub();
            AutomationElement mediaTab = UiWait.ById(app.MainWindow, "ModelHub_Tab_Media");
            if (mediaTab.Patterns.SelectionItem.PatternOrDefault != null) mediaTab.Patterns.SelectionItem.Pattern.Select();
            else mediaTab.Click();

            AutomationElement query = UiWait.ById(app.MainWindow, "ModelHub_MediaDiscovery_Search", ControlType.Edit);
            AutomationElement search = UiWait.ById(app.MainWindow, "ModelHub_MediaDiscovery_Search_Button", ControlType.Button);
            query.Patterns.Value.Pattern.SetValue("fixture");
            search.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            UiWait.For(() => search.Properties.IsEnabled.ValueOrDefault && !search.Properties.IsOffscreen.ValueOrDefault,
                "media search button ready and on screen");
            search.Click(moveMouse: false);
            UiWait.For(() => Array.Exists(app.MediaSearchLanes, lane => string.Equals(lane, "standard", StringComparison.OrdinalIgnoreCase)), "standard media search request");
            UiWait.For(() => app.MainWindow.FindFirstDescendant(cf => cf.ByName("Fixture standard checkpoint")) != null,
                "standard search result card");

            AutomationElement uncensored = UiWait.ById(app.MainWindow, "ModelHub_MediaLane_Uncensored", ControlType.Button);
            uncensored.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            UiWait.For(() => !uncensored.Properties.IsOffscreen.ValueOrDefault, "uncensored lane button on screen");
            uncensored.Click(moveMouse: false);
            UiWait.For(() => app.MainWindow.FindFirstDescendant(cf => cf.ByName("Fixture standard checkpoint")) == null,
                "standard result removed after lane switch");
            query = UiWait.ById(app.MainWindow, "ModelHub_MediaDiscovery_Search", ControlType.Edit);
            search = UiWait.ById(app.MainWindow, "ModelHub_MediaDiscovery_Search_Button", ControlType.Button);
            query.Patterns.Value.Pattern.SetValue("fixture");
            search.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            UiWait.For(() => search.Properties.IsEnabled.ValueOrDefault && !search.Properties.IsOffscreen.ValueOrDefault,
                "uncensored search button ready and on screen");
            search.Click(moveMouse: false);
            UiWait.For(() => Array.Exists(app.MediaSearchLanes, lane => string.Equals(lane, "uncensored", StringComparison.OrdinalIgnoreCase)), "uncensored media search request");
            UiWait.For(() => app.MainWindow.FindFirstDescendant(cf => cf.ByName("Fixture uncensored checkpoint")) != null,
                "uncensored search result card");

            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByName("Install Fixture uncensored checkpoint for automatic use")));
            AutomationElement? download = null;
            UiWait.For(() => (download = app.MainWindow.FindFirstDescendant(cf => cf.ByName("Download Fixture uncensored checkpoint").And(cf.ByControlType(ControlType.Button)))) != null,
                "uncensored result download button");
            download!.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            UiWait.For(() => !download.Properties.IsOffscreen.ValueOrDefault, "download button on screen");
            download!.Click(moveMouse: false);
            UiWait.ById(app.MainWindow, "ModelLicenseConsent_Dialog");
            AutomationElement? cancel = null;
            UiWait.For(() => (cancel = app.MainWindow.FindFirstDescendant(cf => cf.ByName("Cancel").And(cf.ByControlType(ControlType.Button)))) != null,
                "licence consent cancel button");
            cancel!.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            UiWait.For(() => !cancel.Properties.IsOffscreen.ValueOrDefault, "licence cancel button on screen");
            cancel!.Click(moveMouse: false);
            UiWait.For(() => app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("ModelLicenseConsent_Dialog")) == null,
                "licence consent cancelled");
            Assert.Equal(0, app.MediaDownloadPostCount);
        }, enableMediaSearchFixture: true);
}
