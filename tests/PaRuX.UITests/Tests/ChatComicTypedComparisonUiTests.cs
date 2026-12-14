using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using Microsoft.Data.Sqlite;
using PaRuX.UITests.Infrastructure;
using PaRuX.UITests.PageObjects;
using Xunit;

namespace PaRuX.UITests.Tests;

[Collection(UiTestCollection.Name)]
public sealed class ChatComicTypedComparisonUiTests
{
    private const string ReviewId = "Chat_ComicPanelPreviousText";
    private const string Command = "Compare the previous text of comic panel 2.";

    [Fact, Trait("Category", "Regression"), Trait("Category", "Chat"), Trait("Category", "FlaUI")]
    public void Typed_comic_comparison_reads_the_saved_panel_only_and_keeps_private_input_unsent()
    {
        const string testName = nameof(Typed_comic_comparison_reads_the_saved_panel_only_and_keeps_private_input_unsent);
        using var app = new UiTestApplication(testName, enableRuntimeActionRefusalFixture: true,
            uiLanguage: "en", seedComicComparisonHistory: true);
        try
        {
            UiWait.For(() => app.BootstrapIdentityRequestCount > 0, "the isolated refusing Core fixture");
            Assert.Equal(Environment.ProcessId, app.InitialBootstrapProcessId);
            AutomationElement? history = null;
            UiWait.For(() => (history = app.MainWindow.FindFirstDescendant(cf => cf
                .ByAutomationId("History_Conversation_Item").And(cf.ByName(SyntheticComicComparisonHistory.Title)))) is not null,
                "synthetic saved standalone comic in Recent");
            Activate(history!);
            UiWait.ForStable(() => HasVisibleText(app.MainWindow, SyntheticComicComparisonHistory.CurrentMarker),
                "saved comic reopened in the normal composer");
            string[] before = ReadHistory(app);
            int ordinaryPushes = app.BootstrapConversationPushRequestCount;

            var chat = new ChatPage(app.MainWindow);
            chat.SendPrompt(Command);
            AutomationElement review = UiWait.ById(app.MainWindow, ReviewId);
            UiWait.ForStable(() => HasVisibleText(review, SyntheticComicComparisonHistory.PreviousCaption)
                && HasVisibleText(review, SyntheticComicComparisonHistory.CurrentCaption)
                && HasVisibleText(review, SyntheticComicComparisonHistory.PreviousDescription)
                && HasVisibleText(review, SyntheticComicComparisonHistory.CurrentDescription), "exact before/after text for panel 2");
            Assert.False(HasVisibleText(review, SyntheticComicComparisonHistory.OtherPanel));
            Assert.Equal(before, ReadHistory(app));
            Activate(review.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button).And(cf.ByName("Close")))
                ?? throw new InvalidOperationException("The comic comparison has no Close button."));
            UiWait.ForStable(() => string.IsNullOrEmpty(chat.Prompt.Text) && FindReview(app) is null,
                "review closed and its unchanged command cleared");

            Assert.Equal(ordinaryPushes, app.BootstrapConversationPushRequestCount);
            Assert.Equal(before, ReadHistory(app));

            Activate(UiWait.ById(app.MainWindow, "MainWindow_NewIncognitoChat_Button", ControlType.Button));
            // Entering incognito checkpoints the outgoing ordinary conversation. Observe
            // that separate existing transition before attributing anything to the command.
            UiWait.For(() => app.BootstrapConversationPushRequestCount > ordinaryPushes,
                "the outgoing ordinary conversation checkpoint");
            string[] beforePrivateCommand = ReadHistory(app);
            int privatePushes = app.BootstrapConversationPushRequestCount;
            chat.SendPrompt(Command);
            UiWait.For(() => HasVisibleText(app.MainWindow, "Compare a panel in its saved comic chat"),
                "local refusal for the incognito composer");
            Assert.Equal(Command, chat.Prompt.Text);
            Assert.Null(FindReview(app));
            Assert.Equal(beforePrivateCommand, ReadHistory(app));
            Assert.Equal(0, app.BootstrapGenerationRequestCount);
            Assert.Equal(privatePushes, app.BootstrapConversationPushRequestCount);
        }
        catch (Exception ex) { app.CaptureFailure(testName, ex); throw; }
    }

    private static AutomationElement? FindReview(UiTestApplication app) =>
        app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(ReviewId));

    private static bool HasVisibleText(AutomationElement root, string text) =>
        root.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Any(element => !element.Properties.IsOffscreen.ValueOrDefault && element.Name?.Contains(text, StringComparison.Ordinal) == true);

    private static void Activate(AutomationElement element)
    {
        if (element.Patterns.Invoke.PatternOrDefault is { } invoke) invoke.Invoke();
        else if (element.Patterns.SelectionItem.PatternOrDefault is { } selection) selection.Select();
        else element.Click(moveMouse: false);
    }

    private static string[] ReadHistory(UiTestApplication app)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(app.DataRoot, "parux.db"), Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT document_json FROM conversations ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        Assert.Single(rows);
        return rows.ToArray();
    }
}
