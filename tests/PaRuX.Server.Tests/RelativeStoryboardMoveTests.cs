using System.Globalization;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class RelativeStoryboardMoveTests
{
    [Theory]
    [InlineData("Move storyboard scene 1 before scene 4.", 1, 4, 3, false)]
    [InlineData("Sposta la scena 4 dello storyboard prima della scena 2", 4, 2, 2, false)]
    [InlineData("Move storyboard scene named “Pier” before scene named “Home”.", 1, 4, 3, false)]
    [InlineData("Sposta la scena dello storyboard intitolata «Home» prima della scena intitolata «Caffe\u0300»", 4, 2, 2, false)]
    [InlineData("Move storyboard scene 1 after scene 4", 1, 4, 4, true)]
    [InlineData("Sposta la scena 4 dello storyboard dopo la scena 2", 4, 2, 3, true)]
    [InlineData("Move storyboard scene named “Pier” after scene named “Home”.", 1, 4, 4, true)]
    [InlineData("Sposta la scena dello storyboard intitolata «Home» dopo la scena intitolata «Caffe\u0300»", 4, 2, 3, true)]
    public void Relative_position_does_not_displace_the_anchor_and_preserves_known_scene_revisions(
        string request, int from, int anchor, int destination, bool afterAnchor)
    {
        var owner = Board(pinned: true);
        var before = Assert.IsType<Storyboard>(ReadStoryboard(owner));
        var parsed = Parse(request, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(Story, parsed.Action);
        var move = Assert.IsType<RelativeSceneMove>(BindStoryboardRelativeMove(before, ParseStoryCommand(parsed.Prompt)));
        Assert.Equal((from, anchor, destination), (move.From, move.AnchorPosition, move.Destination));
        string moveId = AddPinnedMove(owner, before, move);
        var after = Assert.IsType<Storyboard>(ReadStoryboard(owner));
        Assert.True(MatchesRelativeMoveProjection(before, after, move, moveId));
        Assert.False(MatchesRelativeMoveProjection(before, after, move with { AfterAnchor = !afterAnchor }, moveId));
        Assert.Equal(move.Source, after.Scenes[destination - 1]);
        Assert.Equal(move.Anchor, after.Scenes[afterAnchor ? destination - 2 : destination]);
        Assert.Equal(before.Scenes.OrderBy(scene => scene.Id), after.Scenes.OrderBy(scene => scene.Id));
        var reloaded = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        reloaded.Messages.Add(new ChatMessage
        {
            Role = "user", MessageId = Id(), CharacterReferenceOwnerId = reloaded.Id, CharacterReferenceAction = StoryUndoMove,
            CharacterStoryScopeId = before.ScopeId, CharacterStorySceneId = move.Source.Id, CharacterStoryMoveId = moveId
        });
        Assert.Equal(before.Scenes, ReadStoryboard(reloaded)!.Scenes);
        Assert.Equal("original.mp4", reloaded.Messages.Single(row => row.Attachments.Any(a => a.FileName == "original.mp4")).Attachments.Single().FileName);
    }

    [Theory]
    [InlineData("Move storyboard scene 1 before scene 2", false)]
    [InlineData("Move storyboard scene 1 before scene 1", false)]
    [InlineData("Move storyboard scene 2 after scene 1", false)]
    [InlineData("Move storyboard scene named “Home” after scene named “Pier”", true)]
    [InlineData("Move storyboard scene 0 before scene 2", false)]
    [InlineData("Move storyboard scene 3 before scene 8", false)]
    [InlineData("Move storyboard scene named “Pier” before scene named “Unknown”", false)]
    [InlineData("Move storyboard scene named “Home” before scene named “Pier”", true)]
    public void Ambiguous_missing_or_noop_positions_produce_no_operation(string request, bool duplicate)
    {
        var owner = Board(pinned: true, duplicate);
        var parsed = Parse(request, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(Story, parsed.Action);
        Assert.Null(BindStoryboardRelativeMove(ReadStoryboard(owner)!, ParseStoryCommand(parsed.Prompt)));
    }

    [Theory]
    [InlineData("Move storyboard scene 4 before scene 2", 0, 3, 1, 2)]
    [InlineData("Move storyboard scene 1 after scene 4", 1, 2, 3, 0)]
    public void Text_only_board_uses_its_separate_guarded_projection_and_standard_undo(string request, int a, int b, int c, int d)
    {
        var owner = Board(pinned: false);
        var before = Assert.IsType<Storyboard>(ReadTextStoryboard(owner).Active);
        var routed = Parse(request, RouteKind.ChatNormal, hasTextStoryboard: true);
        var command = ParseStoryCommand(routed.Prompt);
        var review = Assert.IsType<TextStoryboardPlanning.Mutation>(TextStoryboardPlanning.Prepare(owner, command, Id()));
        Assert.True(TextStoryboardPlanning.MatchesPredecessor(owner, review));
        owner.Messages.Add(review.Marker);
        owner.Messages.Add(new() { Role = "assistant", CharacterReferenceAction = StorySummary, CharacterReferenceOwnerId = owner.Id, Content = "Moved." });
        Assert.True(TextStoryboardPlanning.MatchesSuccessor(owner, review));
        Assert.Null(ReadStoryboard(owner));
        Assert.Equal(new[] { before.Scenes[a], before.Scenes[b], before.Scenes[c], before.Scenes[d] }, ReadTextStoryboard(owner).Active!.Scenes);
        var undo = Assert.IsType<TextStoryboardPlanning.Mutation>(TextStoryboardPlanning.Prepare(owner, new("undo-move", ""), Id()));
        owner.Messages.Add(undo.Marker);
        Assert.Equal(before.Scenes, ReadTextStoryboard(owner).Active!.Scenes);
    }

    [Fact]
    public void Relative_move_is_a_local_visit_with_exact_saved_append_and_no_render()
    {
        string dispatch = Source("ChatSession.cs");
        Assert.Contains("IsStoryboardRelativeMoveCommand(character.Prompt)", dispatch);
        Assert.Contains("MoveCharacterStoryboardSceneRelative(boardOwner, boardVisit, board, command)", dispatch);
        string handler = Source("ChatSession.StoryboardRelativeMove.cs");
        Assert.Contains("ConversationRevision == visit", handler);
        Assert.Contains("CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)", handler);
        Assert.Contains("ReadStoryRenderResume(owner, readOnly: true)", handler);
        Assert.Contains("owner.Messages.Remove(marker)", handler);
        Assert.DoesNotContain("RunTurn", handler);
        Assert.DoesNotContain("RenderCharacterStory", handler);
        string store = Source("HistoryStore.cs");
        int save = store.IndexOf("internal static bool SaveRelativeStoryboardMove", StringComparison.Ordinal);
        int next = store.IndexOf("internal static bool SaveStoryboardDirectionCopy", save, StringComparison.Ordinal);
        Assert.True(save >= 0 && next > save);
        string exact = store[save..next];
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)", exact);
        Assert.Contains("requireNoStoryRenderResume: true, retainSupersededPath: false, confirmExactWrite: ownsWrite", exact);
        string text = Source("ChatSession.TextStoryboard.cs");
        Assert.Contains("or MoveStoryboardSceneBefore or MoveStoryboardSceneAfter or MoveNamedStoryboardSceneRelative;", text);
        Assert.Contains("requiresExactCheckpoint && (checkpoint is null || !HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint))", text);
        Assert.Contains("requiresExactCheckpoint ? HistoryStore.SaveTextStoryboardPlan(owner, checkpoint, review, Current)", text);
    }

    internal static Conversation Board(bool pinned, bool duplicate = false)
    {
        var owner = new Conversation();
        if (pinned)
            owner.Messages.Add(new ChatMessage
            {
                Role = "user", MessageId = Id(), CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = Pin,
                CharacterReferenceDigest = new string('a', 64),
                Attachments = [new() { LocalPath = "reference.png", FileName = "reference.png", SizeBytes = 80 }]
            });
        string scope = Id();
        owner.Messages.Add(new() { Role = "user", MessageId = scope, CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceAction = pinned ? StoryStart : StoryTextStart, Content = "Lighthouse" });
        foreach (string title in new[] { "Pier", "Caffè", duplicate ? "Pier" : "Light", "Home" })
            owner.Messages.Add(new() { Role = "user", MessageId = Id(), CharacterReferenceOwnerId = owner.Id,
                CharacterReferenceAction = StoryScene, CharacterStoryScopeId = scope, Content = title + " | Still | Motion" });
        if (pinned)
            owner.Messages.Add(new() { Role = "assistant", MessageId = Id(), CharacterReferenceOwnerId = owner.Id,
                CharacterStoryScopeId = scope, CharacterStorySceneId = ReadStoryboard(owner)!.Scenes[0].RevisionId,
                Attachments = [new() { LocalPath = "original.mp4", FileName = "original.mp4", SizeBytes = 100, MediaType = "video/mp4" }] });
        return owner;
    }

    internal static string AddPinnedMove(Conversation owner, Storyboard before, RelativeSceneMove move)
    {
        string id = Id();
        owner.Messages.Add(new() { Role = "user", MessageId = id, CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceAction = StoryMove, CharacterStoryScopeId = before.ScopeId, CharacterStorySceneId = move.Source.Id,
            Content = move.Destination.ToString(CultureInfo.InvariantCulture) });
        owner.Messages.Add(new() { Role = "assistant", CharacterReferenceAction = StorySummary,
            CharacterReferenceOwnerId = owner.Id, Content = "Moved." });
        return id;
    }

    internal static string Id() => Guid.NewGuid().ToString("N");
    private static string Source(string file)
    {
        string path = Path.Combine("src", "PaRuX.App", "Services", file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
