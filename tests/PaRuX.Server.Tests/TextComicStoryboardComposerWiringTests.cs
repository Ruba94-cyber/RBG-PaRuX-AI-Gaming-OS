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

    private static string Read(string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
