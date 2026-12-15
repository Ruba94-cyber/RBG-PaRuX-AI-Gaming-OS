using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TextComicStoryboardBatchSaveContractTests
{
    [Fact]
    public void Text_batch_builds_and_checks_exact_staging_under_the_existing_guarded_local_write()
    {
        const string path = "src/PaRuX.App/Services/HistoryStore.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, path));
        int start = source.IndexOf("internal static TextComicStoryboardBatchCommit? SaveTextComicStoryboardBatchAppend", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = source.IndexOf("internal static bool SaveNamedStoryboardSceneEdit", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string body = source[start..end];
        Assert.Contains("CloneConversation(owner)", body);
        Assert.Contains("staged.Messages.AddRange(rows)", body);
        Assert.DoesNotContain("owner.Messages.Add", body);
        Assert.Contains("SaveCore(staged, localCheckpoint: true, checkpoint", body);
        Assert.Contains("selection.MatchesPredecessor(durable)", body);
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: rows.Count)", body);
        Assert.Contains("ReadStoryboard(candidate) is null", body);
        Assert.Contains("ReadTextStoryboard(candidate)", body);
        Assert.Contains("board.ReopenedById == selection.ActivationId", body);
        Assert.Contains("board.Scenes.SequenceEqual(expected)", body);
        Assert.Contains("return saved ? new(rows.AsReadOnly(), staged.UpdatedUtc) : null;", body);
    }
}
