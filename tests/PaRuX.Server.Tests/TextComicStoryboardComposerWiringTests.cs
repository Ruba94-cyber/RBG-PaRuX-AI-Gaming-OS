using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TextComicStoryboardComposerWiringTests
{
    [Fact]
    public void Exact_range_reuses_one_contextual_confirmation_without_redirecting_the_pinned_route()
    {
        string composer = Read("Views/ChatView.xaml.cs");
        int start = composer.IndexOf("ComicStoryboardBridge.AppendPanelsFromComposer(slash.stripped)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string branch = composer[start..].Split("ComicStoryboardBridge.AppendPanelFromComposer(text)", StringSplitOptions.None)[0];
        Assert.Contains("owner.IsIncognito || _pendingAttachments.Count != 0 || slash.skillId is not null", branch);
        Assert.Contains("PrepareCurrentComicStoryboardAppend(owner, batch.First)", branch);
        Assert.Contains("PrepareTextComicStoryboardBatchAppend(owner, batch)", branch);
        Assert.True(branch.IndexOf("ShowComicStoryboardBatchAppendAsync(selection", StringComparison.Ordinal)
            < branch.IndexOf("ShowTextComicStoryboardBatchAppendAsync(textSelection", StringComparison.Ordinal));
        string review = Read("Views/ChatView.ComicStoryboardBridge.cs");
        Assert.Contains("session.SaveComicStoryboardBatchAppend(selection, confirmed, OwnsReview)", review);
        Assert.Contains("SaveTextComicStoryboardBatchAppend(context, confirmed, ownsReview)", review);
        Assert.Contains("range.First, range.Last - range.First + 1", review);
        Assert.Contains("!ReferenceEquals(confirmed, shown)", review);
        Assert.Contains("save(confirmed, OwnsReview) && OwnsReview()", review);
        string session = Read("Services/ChatSession.TextComicStoryboardBatch.cs");
        Assert.Contains("ConversationRevision == visit", session);
        Assert.Contains("HistoryStore.MatchesNamedStoryboardEditableHistory(owner, context.Checkpoint)", session);
        Assert.True(session.IndexOf("if (saved is null) return false;", StringComparison.Ordinal)
            < session.IndexOf("owner.Messages.AddRange(saved.Rows);", StringComparison.Ordinal));
    }

    [Fact]
    public void Single_comic_to_storyboard_review_has_one_named_keyboard_scroll_region_for_fields_and_preview()
    {
        string helper = Read("Views/ChatView.ComicBrief.cs").Split(
            "private async Task ShowPreviousComicPanelComparisonAsync", StringSplitOptions.None)[0];
        Assert.Contains("IsTabStop = true", helper);
        Assert.Contains("VerticalScrollMode = ScrollMode.Enabled", helper);
        Assert.Contains("VerticalScrollBarVisibility = ScrollBarVisibility.Auto", helper);
        Assert.Contains("HorizontalScrollMode = ScrollMode.Disabled", helper);
        Assert.Contains("HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled", helper);
        Assert.Contains("AutomationProperties.SetAutomationId(scroll, automationId)", helper);
        Assert.Contains("AutomationProperties.SetName(scroll, label)", helper);

        string single = Read("Views/ChatView.ComicStoryboardBridge.cs").Split(
            "private Task ShowComicStoryboardBatchAppendAsync", StringSplitOptions.None)[0];
        string dialog = single.Split("var dialog = new ContentDialog", StringSplitOptions.None)[1]
            .Split("int retired = 0;", StringSplitOptions.None)[0];
        Assert.Contains("Content = CreateComicTextReviewScroll(new StackPanel", dialog);
        Assert.Contains("Children = { panel, scene, title, motion, preview }", dialog);
        Assert.Contains("T(\"Comic to storyboard review\", \"Riepilogo da fumetto a storyboard\")", dialog);
        Assert.Contains("Chat_ComicStoryboard_ReviewScroll", dialog);
        Assert.Contains("Chat_ComicStoryboard_Dialog", dialog);
        Assert.DoesNotContain("new ScrollViewer", single);
        Assert.DoesNotContain(".Focus(", single);
        Assert.Contains("TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false", single);
        Assert.Contains("!gaming.IsActive && OwnsComposerVisit(owner, visit)", single);
        Assert.Contains("result != ContentDialogResult.Primary || !OwnsReview()", single);
        Assert.Contains("SaveComicStoryboardAppend(selection, appendConfirmed, OwnsReview)", single);
        Assert.Contains("SaveComicStoryboardCopy(selection, confirmed, OwnsReview)", single);
    }

    private static string Read(string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
