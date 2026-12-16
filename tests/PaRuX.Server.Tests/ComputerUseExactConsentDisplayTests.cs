using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComputerUseExactConsentDisplayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shows_the_full_exact_multiline_task_and_its_trailing_restriction(bool italian)
    {
        string task = "  Inspect Calculator only. " + new string('x', 255) + "\r\n\tDo not type anything. 🔍  ";
        string? body = ComputerUseConsentText.Body(task, italian);
        Assert.NotNull(body);
        Assert.EndsWith((italian ? "Attività:\n" : "Task:\n") + task, body);
        Assert.DoesNotContain("...", body);
    }

    [Theory]
    [InlineData(240)]
    [InlineData(241)]
    [InlineData(4096)]
    public void Includes_the_last_character_at_each_admitted_length(int length)
    {
        string task = new string('a', length - 1) + "!";
        Assert.EndsWith(task, ComputerUseConsentText.Body(task));
    }

    [Fact]
    public void Oversized_empty_and_unrenderable_tasks_have_no_approval_body()
    {
        Assert.Null(ComputerUseConsentText.Body(new string('x', 4097)));
        Assert.Null(ComputerUseConsentText.Body(null));
        Assert.Null(ComputerUseConsentText.Body(" \r\n "));
        foreach (string task in new[] { "Inspect\0Calculator", "Inspect\u202eCalculator", "Inspect\ud800", "Inspect\ufffd",
            "Inspect\uE000Calculator" })
            Assert.Null(ComputerUseConsentText.Body(task));
    }

    [Fact]
    public void Invalid_review_never_opens_a_modal_and_stale_or_unapproved_review_never_grants_consent()
    {
        string view = Method(Read("Views/ChatView.xaml.cs"), "private Task<bool> ShowComputerUseConsentAsync(",
            "private static Button? FindDialogButton(");
        InOrder(view, "if (!OwnsReview())", "ComputerUseConsentText.BodyText(task) is not { } exactBody",
            "completion.TrySetResult(false);", "return;", "Text = exactBody", "CreateComicTextReviewScroll(body",
            "DefaultButton = ContentDialogButton.Close", "if (!OwnsReview())", "await dialog.ShowAsync()",
            "result == ContentDialogResult.Primary && OwnsReview() && body.Text == exactBody");
        Assert.Contains("OwnsComposerVisit(owner, visit) && !GamingManager.Current.IsActive && ownsTurn()", view);
        Assert.Contains("IsTextSelectionEnabled = false", view);
        Assert.Contains("Chat_ComputerUse_Consent_Task_Scroll", view);
        string scroll = Method(Read("Views/ChatView.ComicBrief.cs"), "private ScrollViewer CreateComicTextReviewScroll(",
            "private async Task ShowPreviousComicPanelComparisonAsync(");
        Assert.Contains("IsTabStop = true", scroll);
        Assert.Contains("VerticalScrollMode = ScrollMode.Enabled", scroll);
        Assert.Contains("AutomationProperties.SetName(scroll, label)", scroll);
        string session = Read("Services/ChatSession.cs");
        string consent = Method(session, "private async Task<bool> AskComputerUseConsentAsync(", "public Task SendAsync(");
        InOrder(consent, "bool StillCurrent() => OwnsComputerUseConsentTurn(",
            "if (prompt is null || task is null || user is null || !StillCurrent()) return false;",
            "await prompt(task, owner, StillCurrent).ConfigureAwait(false) && StillCurrent()",
            "!ct.IsCancellationRequested", "ConversationRevision == turnRevision && user.Content == task");
        string turn = Method(session, "if (!incognito && ModalityIntent.IsComputerUse(modalityTask))",
            "if (reply.Content.Length == 0)");
        InOrder(turn, "AskComputerUseConsentAsync(turnUser, modalityTask, turnConversation, computerUseTurnRevision, cts.Token)",
            "computerUseDeclined = !computerUseConsent", "if (computerUseDeclined)", "else",
            "computerUseConsent && !OwnsComputerUseConsentTurn(turnUser, modalityTask, turnConversation",
            "await ChatClient.Current.StreamAsync(",
            "computerUseConsent: computerUseConsent", "catch (ModalityRefusalException refused)",
            "AskComputerUseConsentAsync(turnUser, modalityTask, turnConversation, computerUseTurnRevision, cts.Token)",
            "if (!computerUseConsent)", "break;");
    }

    private static string Method(string source, string start, string end)
    {
        int from = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0);
        int to = source.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to > from);
        return source[from..to];
    }

    private static void InOrder(string content, params string[] snippets)
    {
        int position = 0;
        foreach (string snippet in snippets)
        {
            int found = content.IndexOf(snippet, position, StringComparison.Ordinal);
            Assert.True(found >= 0, $"Missing or out of order: {snippet}");
            position = found + snippet.Length;
        }
    }

    private static string Read(string name)
    {
        string path = Path.Combine("src", "PaRuX.App", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
