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

    [Theory]
    [InlineData("Export the storyboard in portrait with narration.")]
    [InlineData("Esporta lo storyboard in verticale con narrazione")]
    [InlineData("/character story assemble-narrated-portrait")]
    public void Whole_board_narrated_portrait_has_a_distinct_exact_local_command(string input)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal(ChatCharacterReferencePolicy.ExportNarratedPortraitStoryboard, ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
    }

    [Fact]
    public void Strict_portrait_narration_preserves_real_vacancy_but_refuses_stale_or_ambiguous_audio()
    {
        var (chat, board) = Story();
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board, exactCurrent: true));
        Set(chat, board, 0, Receipt());
        var frozen = ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board, exactCurrent: true)!;
        Assert.NotNull(frozen);
        Assert.Null(frozen[1].Receipt);
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen, exactCurrent: true));

        var orphan = Set(chat, board, 1, Receipt());
        orphan.CharacterStoryScopeId = Guid.NewGuid().ToString("N");
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen, exactCurrent: true));
        orphan.CharacterStoryScopeId = board.ScopeId;
        orphan.CharacterReferenceOwnerId = Guid.NewGuid().ToString("N");
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen, exactCurrent: true));
        orphan.CharacterReferenceOwnerId = chat.Id;
        Assert.NotNull(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board, exactCurrent: true));

        Add(chat, ChatCharacterReferencePolicy.StoryEdit, "Second | West | Walk", board.ScopeId)
            .CharacterStorySceneId = board.Scenes[1].Id;
        var revised = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.NotEqual(board.Scenes[1].RevisionId, revised.Scenes[1].RevisionId);
        Assert.NotNull(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, revised));
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, revised, exactCurrent: true));
    }

    [Theory]
    [InlineData("Export storyboard scenes 2 to 4 with narration.")]
    [InlineData("Esporta le scene dalla 2 alla 4 dello storyboard con narrazione")]
    [InlineData("/character story assemble-narrated-range 2 4")]
    public void Bilingual_narrated_range_has_an_exact_local_command(string input)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal(("assemble-narrated-range", 2, 4), (command.Operation, command.Number, command.Destination));
    }

    [Theory]
    [InlineData("assemble-narrated-range 1 1")]
    [InlineData("assemble-narrated-range 4 2")]
    [InlineData("assemble-narrated-range 1 13")]
    [InlineData("assemble-narrated-range 1 3 except 2")]
    public void Ambiguous_or_invalid_ranges_cannot_export(string command) =>
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(command).Operation);

    [Fact]
    public void Narrated_excerpt_ignores_outside_tracks_but_retires_changed_inside_markers()
    {
        var (chat, _) = Story();
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "Third | Noon | Rest");
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "Fourth | Dusk | Return");
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Set(chat, board, 0, null); // An incomplete association outside the chosen interval.
        Set(chat, board, 3, Receipt()); // An attached outside track does not license a silent excerpt.
        var range = new ChatCharacterReferencePolicy.StorySceneRange(2, 3);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board, range));
        var inside = Set(chat, board, 1, Receipt());
        var frozen = ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board, range)!;
        Assert.Equal(2, frozen.Count);
        Assert.Same(inside, frozen[0].Marker);
        Assert.Null(frozen[1].Receipt);
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board));
        string[] exact = [board.Scenes[1].RevisionId, board.Scenes[2].RevisionId];
        Assert.True(ChatCharacterReferencePolicy.MatchesNarratedClipOrder(board, exact, range));
        Assert.False(ChatCharacterReferencePolicy.MatchesNarratedClipOrder(board, exact.Reverse(), range));
        Assert.False(ChatCharacterReferencePolicy.MatchesNarratedClipOrder(board, exact, null));
        Assert.False(ChatCharacterReferencePolicy.MatchesNarratedClipOrder(board, exact, new(3, 5)));
        Set(chat, board, 3, null, ChatCharacterReferencePolicy.StoryNarrationClear);
        Assert.True(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen, range));
        inside.CharacterStoryNarration = Receipt();
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, frozen, range));
        Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(new Conversation(), board, frozen, range));
    }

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
        int freeze = view.IndexOf("CaptureNarrationExport(owner, reviewedBoard, exportRange)", begin, StringComparison.Ordinal);
        int preflight = view.IndexOf("await ChatCharacterReferencePolicy.BuildClipManifestAsync", begin, StringComparison.Ordinal);
        int guard = view.IndexOf("MatchesNarrationExport(owner, reviewedBoard, reviewedNarration, exportRange)", begin, StringComparison.Ordinal);
        int read = view.IndexOf("await ReadNarratedStoryExportAsync(owner, selection, reviewedNarration!", begin, StringComparison.Ordinal);
        int encoder = view.IndexOf("await StoryMediaClient.AssembleNarratedAsync", begin, StringComparison.Ordinal);
        int attach = view.IndexOf("HistoryStore.SaveStoryboardExport(", guard, StringComparison.Ordinal);
        Assert.True(freeze > begin && preflight > freeze && guard > preflight && attach > guard && read > attach && encoder > read);
        Assert.Contains("narrated: true,\n                    exportRange:",
            view.Replace("\r\n", "\n"));
        Assert.Contains("reviewedNarration!, cts.Token, omitted, exportRange", view[read..encoder]);
        Assert.Contains("CheckExportSelection();", view[read..encoder]);
        Assert.Contains("CheckExportSelection();", view[guard..attach]);
        Assert.DoesNotContain("File.Delete", view[guard..attach]);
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
        Assert.Contains("ReadNarratedStoryExportAsync(owner, selection, reviewedNarration!, cts.Token, omitted, exportRange)", session);
        string reading = File.ReadAllText(Path.Combine(services, "ChatSession.StoryNarration.cs"))
            .Split("private async Task<StoryNarratedExportRequest> ReadNarratedStoryExportAsync")[1]
            .Split("private async Task RestoreStoryNarrationAsync")[0];
        int select = reading.IndexOf("NarrationForExport(entry, omitted) is not { } receipt) continue;", StringComparison.Ordinal);
        int bytes = reading.IndexOf("await ReadStoryNarrationAsync(marker, ct)", StringComparison.Ordinal);
        Assert.True(select >= 0 && bytes > select);
        Assert.Contains("omissions != (omitted is null ? 0 : 1)", reading);
        Assert.Contains("exportRange.HasValue && omitted is not null", reading);
        Assert.Contains("MatchesNarratedClipOrder(board, selection.Clips.Select(clip => clip.RevisionId), exportRange)", reading);
    }

}
