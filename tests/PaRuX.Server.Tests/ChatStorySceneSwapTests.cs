using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStorySceneSwapTests
{
    [Theory]
    [InlineData("Swap storyboard scenes 1 and 4.", "swap", 1, 4)]
    [InlineData("Scambia le scene 4 e 1 dello storyboard", "swap", 4, 1)]
    [InlineData("Swap storyboard scenes 2 and 2", "invalid", 0, 0)]
    public void Normal_chat_names_two_exact_positions(string text, string operation, int a, int b)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal((operation, a, b), (command.Operation, command.Number, command.Destination));
        Assert.Null(ChatCharacterReferencePolicy.Parse("Explain how to " + text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void Reopened_swap_moves_only_two_scenes_and_exact_undo_keeps_revisions_and_narration()
    {
        var story = new Story();
        var original = story.Board;
        var narrationTarget = ChatCharacterReferencePolicy.MakeNarrationTarget(story.Chat, 1)!;
        var narration = story.Append(ChatCharacterReferencePolicy.StoryNarration, "WAV evidence",
            scene: narrationTarget.RevisionId, role: "assistant");
        narration.CharacterStoryNarration = new(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        var marker = story.Swap();
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(story.Chat))!;
        var swapped = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(new[] { original.Scenes[3], original.Scenes[1], original.Scenes[2], original.Scenes[0] }, swapped.Scenes);
        Assert.Equal(narrationTarget, ChatCharacterReferencePolicy.MakeNarrationTarget(reopened, 4));
        Assert.Equal(narration.CharacterStoryNarration,
            ChatCharacterReferencePolicy.ActiveNarration(reopened, narrationTarget)?.CharacterStoryNarration);

        reopened.Messages.Add(story.UndoMarker(marker));
        reopened.Messages.Add(marker); // Replay cannot apply the old swap again.
        var restored = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(original.Scenes, restored.Scenes);
        Assert.Null(restored.UndoMove);
        Assert.Equal(narrationTarget, ChatCharacterReferencePolicy.MakeNarrationTarget(reopened, 1));
    }

    [Fact]
    public void A_stale_partner_revision_scope_and_position_cannot_substitute_another_scene()
    {
        var story = new Story();
        var before = story.Board;
        var marker = story.Swap(append: false);
        var wrongScope = story.Swap(append: false);
        wrongScope.CharacterStoryScopeId = Guid.NewGuid().ToString("N");
        story.Chat.Messages.Add(wrongScope);
        Assert.Equal(before.Scenes, story.Board.Scenes);
        story.Append(ChatCharacterReferencePolicy.StoryEdit, "Four | Revised | Sit", scene: before.Scenes[3].Id);
        story.Chat.Messages.Add(marker);
        Assert.Equal(before.Scenes.Select(s => s.Id), story.Board.Scenes.Select(s => s.Id));
        Assert.Null(story.Board.UndoMove);

        var fresh = story.Swap(append: false);
        story.Append(ChatCharacterReferencePolicy.StoryMove, "2", scene: before.Scenes[3].Id);
        var reordered = story.Board;
        story.Chat.Messages.Add(fresh);
        Assert.Equal(reordered.Scenes, story.Board.Scenes);
    }

    [Fact]
    public void Missing_position_and_busy_or_stale_boards_fail_before_writing_a_marker()
    {
        var story = new Story();
        var board = story.Board;
        Assert.Null(ChatCharacterReferencePolicy.PrepareSceneSwap(story.Chat, board, 1, 5, null, null, null).Receipt);
        var active = story.Append(ChatCharacterReferencePolicy.Render, "Pending", scene: board.Scenes[0].RevisionId, role: "assistant");
        active.IsStreaming = true;
        Assert.Equal((ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy, (StorySceneSwapReceipt?)null),
            ChatCharacterReferencePolicy.PrepareSceneSwap(story.Chat, board, 1, 4, null, null, null));
        Assert.Equal((ChatCharacterReferencePolicy.StoryboardChangeAdmission.ChangedBoard, (StorySceneSwapReceipt?)null),
            ChatCharacterReferencePolicy.PrepareSceneSwap(ConversationBranching.Duplicate(story.Chat), board, 1, 4, null, null, null));
    }

    [Fact]
    public void Matching_saved_render_keeps_its_reviewed_order_and_ordinary_move_is_still_undoable()
    {
        var story = new Story();
        var board = story.Board;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-swap-pin-");
        try
        {
            string path = Path.Combine(temp.FullName, "synthetic.png");
            byte[] header = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];
            File.WriteAllBytes(path, header); // Shape fixture only; no decoder.
            var pin = new ChatAttachment { LocalPath = path, FileName = "synthetic.png", MediaType = "image/png", SizeBytes = header.Length };
            string digest = story.Chat.Messages[0].CharacterReferenceDigest!;
            story.Chat.Messages[0].Attachments.Add(pin);
            var ticket = Assert.IsType<StoryRenderResumeTicket>(ChatCharacterReferencePolicy.SelectStoryRenderResume(
                story.Chat, board, pin, digest, 1, nextOnly: true, 1024));
            Assert.Equal((ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume, (StorySceneSwapReceipt?)null),
                ChatCharacterReferencePolicy.PrepareSceneSwap(story.Chat, board, 1, 4, pin, digest, ticket));
        }
        finally { temp.Delete(recursive: true); }

        var move = story.Append(ChatCharacterReferencePolicy.StoryMove, "4", scene: board.Scenes[0].Id);
        Assert.Equal(new[] { board.Scenes[1], board.Scenes[2], board.Scenes[3], board.Scenes[0] }, story.Board.Scenes);
        story.Chat.Messages.Add(story.UndoMarker(move));
        Assert.Equal(board.Scenes, story.Board.Scenes);
    }

    private sealed class Story
    {
        internal Conversation Chat { get; } = new();
        private string? Scope { get; }
        internal ChatCharacterReferencePolicy.Storyboard Board => ChatCharacterReferencePolicy.ReadStoryboard(Chat)!;

        internal Story()
        {
            Append(ChatCharacterReferencePolicy.Pin, "Pin").CharacterReferenceDigest = new string('a', 64);
            Scope = Append(ChatCharacterReferencePolicy.StoryStart, "Local story").MessageId!;
            foreach (string title in new[] { "One", "Two", "Three", "Four" })
                Append(ChatCharacterReferencePolicy.StoryScene, title + " | Dawn | Walk");
        }

        internal ChatMessage Swap(bool append = true)
        {
            var board = Board;
            var (admission, receipt) = ChatCharacterReferencePolicy.PrepareSceneSwap(Chat, board, 1, 4, null, null, null);
            Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed, admission);
            Assert.NotNull(receipt);
            var marker = Marker(ChatCharacterReferencePolicy.StoryMove, "Swap storyboard scenes 1 and 4", board.Scenes[0].Id);
            marker.CharacterStorySwap = receipt;
            if (append) Chat.Messages.Add(marker);
            return marker;
        }

        internal ChatMessage UndoMarker(ChatMessage move)
        {
            var marker = Marker(ChatCharacterReferencePolicy.StoryUndoMove, "Undo", move.CharacterStorySceneId);
            marker.CharacterStoryMoveId = move.MessageId;
            return marker;
        }

        internal ChatMessage Append(string action, string content, string? scene = null, string role = "user")
        {
            var marker = Marker(action, content, scene, role);
            Chat.Messages.Add(marker);
            return marker;
        }

        private ChatMessage Marker(string action, string content, string? scene, string role = "user") =>
            new() { MessageId = Guid.NewGuid().ToString("N"), CharacterReferenceOwnerId = Chat.Id,
                Role = role, Content = content, CharacterReferenceAction = action,
                CharacterStoryScopeId = Scope, CharacterStorySceneId = scene };
    }
}
