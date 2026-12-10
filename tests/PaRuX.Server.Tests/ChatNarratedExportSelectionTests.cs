using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatNarratedExportSelectionTests
{
    private static StoryNarrationReceipt Receipt() =>
        new(Guid.NewGuid().ToString("N"), new string('A', 64), 76, 16, 16000, 1);

    private static (Conversation Chat, ChatCharacterReferencePolicy.Storyboard Board) Story()
    {
        var chat = new Conversation();
        var pin = Add(chat, ChatCharacterReferencePolicy.Pin, "Pin");
        pin.CharacterReferenceDigest = new string('A', 64);
        pin.Attachments = [new ChatAttachment { LocalPath = "fixture.png", FileName = "fixture.png", MediaType = "image/png", SizeBytes = 8 }];
        Add(chat, ChatCharacterReferencePolicy.StoryStart, "Local fixture");
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "First | Still | Motion");
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Dawn | Walk");
        return (chat, ChatCharacterReferencePolicy.ReadStoryboard(chat)!);
    }

    private static ChatMessage Add(Conversation chat, string action, string content, string? scope = null, string? revision = null, StoryNarrationReceipt? receipt = null)
    {
        var marker = new ChatMessage
        {
            MessageId = Guid.NewGuid().ToString("N"),
            Role = revision is null ? "user" : "assistant",
            Content = content,
            CharacterReferenceAction = action,
            CharacterReferenceOwnerId = chat.Id,
            CharacterStoryScopeId = scope,
            CharacterStorySceneId = revision,
            CharacterStoryNarration = receipt,
        };
        chat.Messages.Add(marker);
        return marker;
    }

    private static ChatMessage Set(Conversation chat, ChatCharacterReferencePolicy.Storyboard board, int i, StoryNarrationReceipt? receipt,
        string action = ChatCharacterReferencePolicy.StoryNarration) =>
        Add(chat, action, "Fixture narration", board.ScopeId, board.Scenes[i].RevisionId, receipt);

    [Fact]
    public void One_narrated_scene_with_an_explicitly_silent_scene_is_a_valid_snapshot()
    {
        var (chat, board) = Story();
        var spoken = Set(chat, board, 0, Receipt());
        Set(chat, board, 1, Receipt());
        var cleared = Set(chat, board, 1, null, ChatCharacterReferencePolicy.StoryNarrationClear);
        var frozen = ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board)!;
        Assert.Same(spoken, frozen[0].Marker);
        Assert.Same(cleared, frozen[1].Marker);
        Assert.Null(frozen[1].Receipt);
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
        Add(chat, ChatCharacterReferencePolicy.StorySummary, "Unrelated local notice");
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
    }

    [Fact]
    public void Missing_malformed_or_contradictory_latest_attachment_does_not_turn_into_silence()
    {
        var (chat, board) = Story();
        Set(chat, board, 0, Receipt());
        Set(chat, board, 1, Receipt());
        var frozen = ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board)!;
        var corrupted = Set(chat, board, 1, null);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board));
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
        corrupted.CharacterStoryNarration = Receipt() with { Sha256 = "bad" };
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board));
        corrupted.CharacterReferenceAction = ChatCharacterReferencePolicy.StoryNarrationClear;
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board));
    }

    [Fact]
    public void Changes_to_committed_narration_or_previously_silent_scene_retire_old_export()
    {
        var (chat, board) = Story();
        var original = Set(chat, board, 0, Receipt());
        var frozen = ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board)!;
        // A failed/uncommitted proposal is not present in the conversation.
        var proposal = Receipt();
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
        var attached = Set(chat, board, 1, proposal);
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
        chat.Messages.Remove(attached);
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
        original.CharacterStoryNarration = Receipt();
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
    }

    [Fact]
    public void Narrated_export_does_not_accept_all_silent_or_reordered_scenes()
    {
        var (chat, board) = Story();
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board));
        Set(chat, board, 0, Receipt());
        var frozen = ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board)!;
        Add(chat, ChatCharacterReferencePolicy.StoryMove, "1", board.ScopeId, board.Scenes[1].Id).Role = "user";
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
    }
    [Fact]
    public void Desktop_freezes_narration_before_async_preflight_and_rechecks_before_attach()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int begin = view.IndexOf("private async Task CheckCharacterStoryAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int freeze = view.IndexOf("CaptureNarrationExport(owner, reviewedBoard)", begin, StringComparison.Ordinal);
        int preflight = view.IndexOf("await ChatCharacterReferencePolicy.BuildClipManifestAsync", begin, StringComparison.Ordinal);
        int guard = view.IndexOf("MatchesNarrationExport(owner, reviewedBoard, reviewedNarration)", begin, StringComparison.Ordinal);
        int read = view.IndexOf("await ReadNarratedStoryExportAsync(owner, selection, reviewedNarration!", begin, StringComparison.Ordinal);
        int encoder = view.IndexOf("await StoryMediaClient.AssembleNarratedAsync", begin, StringComparison.Ordinal);
        int attach = view.IndexOf("AddCharacterMessage", encoder, StringComparison.Ordinal);
        Assert.True(freeze > begin && preflight > freeze && guard > preflight && read > guard && encoder > read && attach > encoder);
        Assert.Contains("CheckExportSelection();", view[read..encoder]);
        Assert.Contains("CheckExportSelection();", view[encoder..attach]);
        Assert.DoesNotContain("File.Delete", view[encoder..attach]);
    }
    [Theory]
    [InlineData("Export the storyboard with narration except scene 2.")]
    [InlineData("Esporta lo storyboard con narrazione tranne la scena 2")]
    [InlineData("/character story assemble-narrated-except 2")]
    public void Explicit_export_can_address_one_exact_omitted_scene(string input)
    {
        var request = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(request.Prompt);
        Assert.Equal(ChatCharacterReferencePolicy.Story, request.Action);
        Assert.Equal(("assemble-narrated-except", 2), (command.Operation, command.Number));
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("assemble-narrated-except 2 3").Operation);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("assemble-narrated-except 13").Operation);
    }

    [Fact]
    public void Omission_keeps_exact_clip_order_and_skips_only_the_chosen_track_receipt()
    {
        var (chat, board) = Story();
        var first = Set(chat, board, 0, Receipt());
        var second = Set(chat, board, 1, Receipt());
        var frozen = ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board)!;
        var omit = ChatCharacterReferencePolicy.SelectNarrationOmission(frozen, 2);
        Assert.Equal(frozen[1].Target, omit);
        var selected = frozen.Select(entry => (entry.Target.RevisionId, Receipt: ChatCharacterReferencePolicy.NarrationForExport(entry, omit))).ToArray();
        Assert.Equal(board.Scenes.Select(scene => scene.RevisionId), selected.Select(entry => entry.RevisionId));
        Assert.Same(first.CharacterStoryNarration, selected[0].Receipt);
        Assert.Null(selected[1].Receipt);
        Assert.Same(second.CharacterStoryNarration, frozen[1].Receipt);
        Assert.Same(second, ChatCharacterReferencePolicy.ActiveNarration(chat, omit!));
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
        Set(chat, board, 1, Receipt());
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen));
    }

    [Fact]
    public void A_missing_invalid_or_last_track_cannot_turn_the_request_into_silent_or_full_export()
    {
        var (chat, board) = Story();
        Set(chat, board, 1, Receipt());
        var frozen = ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board)!;
        Assert.Null(ChatCharacterReferencePolicy.SelectNarrationOmission(frozen, 1));
        Assert.Null(ChatCharacterReferencePolicy.SelectNarrationOmission(frozen, 2));
        Assert.Null(ChatCharacterReferencePolicy.SelectNarrationOmission(frozen, 3));
        Set(chat, board, 0, null);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board));
    }

    [Fact]
    public void Only_remaining_tracks_enter_byte_verification_and_existing_assembly()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var services = Path.Combine(root.FullName, "src", "PaRuX.App", "Services");
        string session = File.ReadAllText(Path.Combine(services, "ChatSession.cs"));
        Assert.Contains("SelectNarrationOmission(reviewedNarration, omittedNarrationScene)", session);
        Assert.Contains("omittedNarrationScene != 0 && omitted is null", session);
        Assert.Contains("ReadNarratedStoryExportAsync(owner, selection, reviewedNarration!, cts.Token, omitted)", session);
        string reading = File.ReadAllText(Path.Combine(services, "ChatSession.StoryNarration.cs"))
            .Split("private async Task<StoryNarratedExportRequest> ReadNarratedStoryExportAsync")[1]
            .Split("private async Task RestoreStoryNarrationAsync")[0];
        int select = reading.IndexOf("NarrationForExport(entry, omitted) is not { } receipt) continue;", StringComparison.Ordinal);
        int bytes = reading.IndexOf("await ReadStoryNarrationAsync(marker, ct)", StringComparison.Ordinal);
        Assert.True(select >= 0 && bytes > select);
        Assert.Contains("omissions != (omitted is null ? 0 : 1)", reading);
    }

}
