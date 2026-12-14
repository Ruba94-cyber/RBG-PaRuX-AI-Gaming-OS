using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardReopenCheckpointTests
{
    [Fact]
    public void Reopen_binds_saved_predecessor_and_publishes_only_after_its_checkpoint()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryWholeSceneEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);

        string routing = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        Assert.Contains("CommitStoryboardReopen(Conversation, ConversationRevision)", routing);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("private void CommitStoryboardReopen", StringComparison.Ordinal);
        int end = source.IndexOf("private void CommitStoryboardSceneDuplicate", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string reopen = source[start..end];
        Assert.Contains("revision == ConversationRevision", reopen);
        Assert.Contains("!owner.IsIncognito && !GamingManager.Current.IsActive", reopen);
        Assert.Contains("PrepareStoryboardReopen(saved) != closed", reopen);
        Assert.Contains("CharacterStoryLifecycleParentId = closed.CloseId", reopen);
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", reopen);
        Assert.Contains("owner.Messages.Remove(marker)", reopen);
        Assert.DoesNotContain("AddCharacterMessage", reopen);
        Assert.DoesNotContain("MessageAdded?.Invoke", reopen);
        int save = reopen.IndexOf("committed = HistoryStore.SaveStoryboardReopen(owner, localCheckpoint, checkpoint, closed, marker.MessageId!)", StringComparison.Ordinal);
        int publish = reopen.IndexOf("PublishWholeSceneEditRow(", StringComparison.Ordinal);
        Assert.True(save >= 0 && publish > save);
    }
    [Fact]
    public void Reopen_rechecks_the_full_history_under_the_same_reservation_as_the_write()
    {
        const string relative = "src/PaRuX.App/Services/HistoryStore.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int reopen = source.IndexOf("internal static bool SaveStoryboardReopen", StringComparison.Ordinal);
        int core = source.IndexOf("private static bool SaveCore", StringComparison.Ordinal);
        Assert.True(reopen >= 0 && core > reopen);
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)", source[reopen..core]);
        int reservation = source.IndexOf("connection.BeginTransaction(deferred: false)", core, StringComparison.Ordinal);
        int identity = source.IndexOf("durable.Identity != checkpoint.Identity", reservation, StringComparison.Ordinal);
        int fullHistory = source.IndexOf("!matchesCheckpoint(candidate, durable.Conversation)", identity, StringComparison.Ordinal);
        int write = source.IndexOf("command.ExecuteNonQuery()", fullHistory, StringComparison.Ordinal);
        int commit = source.IndexOf("guardedWrite?.Commit()", write, StringComparison.Ordinal);
        Assert.True(core < reservation && reservation < identity && identity < fullHistory && fullHistory < write && write < commit);
    }

}
