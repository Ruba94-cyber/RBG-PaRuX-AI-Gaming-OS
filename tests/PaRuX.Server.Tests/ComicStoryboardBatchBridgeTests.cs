using System.Reflection;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ComicStoryboardBatchBridgeTests
{
    [Theory]
    [InlineData("Add comic panels 2 to 4 as storyboard scenes.", 2, 4)]
    [InlineData("Aggiungi le vignette dalla 2 alla 4 come scene dello storyboard", 2, 4)]
    [InlineData("Add comic panels 4 to 2 as storyboard scenes", 0, 0)]
    [InlineData("Add comic panels 02 to 4 as storyboard scenes", 0, 0)]
    [InlineData("Add comic panels 2 to 13 as storyboard scenes", 0, 0)]
    public void A_bilingual_local_range_is_exact(string text, int first, int last)
    {
        object range = Assert.IsAssignableFrom<object>(Call("AppendPanelsFromComposer", text));
        Assert.Equal(first, range.GetType().GetProperty("First")!.GetValue(range));
        Assert.Equal(last, range.GetType().GetProperty("Last")!.GetValue(range));
    }

    [Fact]
    public void A_question_does_not_open_the_local_review()
    {
        Assert.Null(Call("AppendPanelsFromComposer", "Add comic panels 2 to 4 as storyboard scenes?"));
        Assert.Null(Call("AppendPanelsFromComposer", "How do I add comic panels 2 to 4 as storyboard scenes?"));
    }

    [Fact]
    public void The_batch_adds_exact_ordered_text_and_never_copies_prior_media()
    {
        var (owner, board, draft, range) = Fixture();
        object review = Assert.IsAssignableFrom<object>(Call("SelectBatchAppend", draft, board, range,
            new (string, string)[] { ("New title", "Move right"), ("Last title", "Hold") }));
        string[] ids = [Id(), Id()];
        var expected = Assert.IsType<Storyboard>(Call("ExpectedAfterBatchAppend", board, review, ids));
        Assert.Equal(board.Scenes[0], expected.Scenes[0]);
        Assert.Equal(new Scene(ids[0], ids[0], "New title", "A distant hill", "Move right"), expected.Scenes[1]);
        Assert.Equal(new Scene(ids[1], ids[1], "Last title", "A bright window", "Hold"), expected.Scenes[2]);
        Assert.Single(ReadStoryboard(owner)!.Scenes);
    }

    [Fact]
    public void One_unrepresentable_input_or_insufficient_capacity_refuses_the_entire_review()
    {
        var (_, board, draft, range) = Fixture();
        Assert.Null(Call("SelectBatchAppend", draft, board, range, new (string, string)[] { ("One", "Move right") }));
        Assert.Null(Call("SelectBatchAppend", draft, board, range, new (string, string)[] { ("One", "Move right"), ("Two", "") }));
        var unsafePanel = draft with { Panels = [draft.Panels[0], draft.Panels[1], new(3, "Caption", "Unusable | delimiter")] };
        Assert.Null(Call("SelectBatchAppend", unsafePanel, board, range, new (string, string)[] { ("One", "Move right"), ("Two", "Hold") }));
        var full = board with { Scenes = Enumerable.Repeat(board.Scenes[0], MaximumScenes - 1).ToArray() };
        Assert.Null(Call("SelectBatchAppend", draft, full, range, new (string, string)[] { ("One", "Move right"), ("Two", "Hold") }));
    }

    [Fact]
    public void The_exact_batch_suffix_refuses_partial_reordered_foreign_or_media_bearing_rows()
    {
        var (durable, board, draft, range) = Fixture();
        object review = Assert.IsAssignableFrom<object>(Call("SelectBatchAppend", draft, board, range,
            new (string, string)[] { ("One", "Move right"), ("Two", "Hold") }));
        var candidate = new Conversation { Id = durable.Id, Messages = durable.Messages.ToList() };
        ChatMessage a = Row("user", StoryScene, "One|A distant hill|Move right", board.ScopeId);
        ChatMessage b = Row("user", StoryScene, "Two|A bright window|Hold", board.ScopeId);
        ChatMessage summary = Row("assistant", StorySummary, "Two scenes added.", null);
        string[] ids = [a.MessageId!, b.MessageId!];
        bool Matches() => (bool)Call("MatchesBatchSuffix", candidate, durable, board, review, ids)!;
        candidate.Messages.AddRange([a, summary]);
        Assert.False(Matches());
        candidate.Messages.Insert(candidate.Messages.Count - 1, b);
        Assert.True(Matches());
        (candidate.Messages[^3], candidate.Messages[^2]) = (b, a);
        Assert.False(Matches());
        (candidate.Messages[^3], candidate.Messages[^2]) = (a, b);
        b.CharacterReferenceOwnerId = Id();
        Assert.False(Matches());
        b.CharacterReferenceOwnerId = candidate.Id;
        b.Attachments.Add(new ChatAttachment());
        Assert.False(Matches());
        b.Attachments.Clear();
        Assert.True(Matches());
        candidate.Messages.Insert(durable.Messages.Count, Row("assistant", StorySummary, "Transient local notice.", null));
        Assert.True(Matches()); // The separate durable-prefix guard admits only exact benign notices.

        ChatMessage Row(string role, string action, string content, string? scope) => new()
        {
            Role = role, CharacterReferenceAction = action, CharacterReferenceOwnerId = candidate.Id,
            Content = content, CharacterStoryScopeId = scope, MessageId = Id()
        };
    }

    [Fact]
    public void Confirmation_and_SQLite_checkpoint_are_single_batch_and_never_infer()
    {
        string session = Source("Services", "ChatSession.ComicStoryboardBridge.cs");
        Assert.Contains("!ReferenceEquals(selection.DraftMessage, LatestComicDraft(owner))", session);
        Assert.Contains("HistoryStore.SaveComicStoryboardBatchAppend(owner, checkpoint, selection.Board, review, ids)", session);
        Assert.Contains("foreach (ChatMessage edit in edits) owner.Messages.Remove(edit);", session);
        string store = Source("Services", "HistoryStore.cs");
        Assert.Contains("stagedSuffix: ids.Count + 1", store);
        Assert.Contains("ComicStoryboardBridge.MatchesBatchSuffix(candidate, durable, reviewed, batch, ids)", store);
        string dialog = Source("Views", "ChatView.ComicStoryboardBridge.cs");
        Assert.Contains("!ReferenceEquals(confirmed, shown)", dialog);
        Assert.Contains("session.SaveComicStoryboardBatchAppend(selection, confirmed, OwnsReview)", dialog);
        Assert.Contains("ComicStoryboardBridge.AppendPanelsFromComposer(text) is not null", Source("Services", "ChatSession.cs"));
    }

    private static string Source(string folder, string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", folder, file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }

    private static (Conversation, Storyboard, ComicStoryDraft, object) Fixture()
    {
        var owner = new Conversation();
        Add(Pin, "Reference", null).CharacterReferenceDigest = new string('a', 64);
        string scope = Add(StoryStart, "Storyboard", null).MessageId!;
        Add(StoryScene, "Existing|Existing image|Stay", scope);
        var board = Assert.IsType<Storyboard>(ReadStoryboard(owner));
        var draft = new ComicStoryDraft("Comic", "Script", "Continuity",
            [new(1, "First", "A silhouetted tree"), new(2, "Next", "A distant hill"), new(3, "Ending", "A bright window")]);
        object range = Assert.IsAssignableFrom<object>(Call("AppendPanelsFromComposer", "Add comic panels 2 to 3 as storyboard scenes"));
        return (owner, board, draft, range);

        ChatMessage Add(string action, string content, string? scope)
        {
            var row = new ChatMessage
            {
                Role = "user", CharacterReferenceAction = action, CharacterReferenceOwnerId = owner.Id,
                Content = content, CharacterStoryScopeId = scope, MessageId = Id()
            };
            owner.Messages.Add(row);
            return row;
        }
    }

    private static string Id() => Guid.NewGuid().ToString("N");

    private static object? Call(string operation, params object[] args)
    {
        var method = typeof(ComicStoryboardBridge).GetMethod(operation, BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return method.Invoke(null, args);
    }
}
