using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryExportSelectionTests : IDisposable
{
    private const int ImageLimit = 1024;
    private static readonly string StartDigest = new('A', 64);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("story-export-selection-fixture-");

    [Fact]
    public async Task Valid_manifest_remains_current_and_report_does_not_expose_local_selection()
    {
        var fixture = await Story();
        Assert.True(Current(fixture));
        string report = JsonSerializer.Serialize(fixture.Manifest);
        Assert.DoesNotContain(_root.FullName, report);
        Assert.DoesNotContain("LocalSelection", report);
        Assert.DoesNotContain(fixture.Clips[0].Clip.Id, report);
    }

    [Fact]
    public async Task Moved_scene_retires_selection_even_when_both_original_clips_still_exist()
    {
        var fixture = await Story();
        Add(fixture.Chat, ChatCharacterReferencePolicy.StoryMove, "1").CharacterStorySceneId = fixture.Board.Scenes[1].Id;
        Assert.False(Current(fixture));
        Assert.All(fixture.Clips, clip => Assert.True(File.Exists(clip.Clip.LocalPath)));
    }

    [Fact]
    public async Task Changed_output_digest_job_state_or_attachment_reference_retires_selection()
    {
        var fixture = await Story();
        var (reply, clip) = fixture.Clips[0];
        string digest = reply.CharacterReferenceDigest!;
        reply.CharacterReferenceDigest = new string('B', 64);
        Assert.False(Current(fixture));
        reply.CharacterReferenceDigest = digest;
        Assert.True(Current(fixture));
        reply.MediaJobState = ChatMediaJobReconciler.Cancelled;
        Assert.False(Current(fixture));
        reply.MediaJobState = ChatMediaJobReconciler.Completed;
        Assert.True(Current(fixture));
        string old = clip.LocalPath;
        clip.LocalPath = fixture.Clips[1].Clip.LocalPath;
        Assert.False(Current(fixture));
        clip.LocalPath = old;
        Assert.True(File.Exists(old));
        clip.Id = Guid.NewGuid().ToString("N");
        Assert.False(Current(fixture));
    }

    [Fact]
    public async Task Current_selection_is_provenance_only_and_does_not_claim_a_fresh_hash()
    {
        var fixture = await Story();
        byte[] changed = await File.ReadAllBytesAsync(fixture.Clips[0].Clip.LocalPath);
        changed[^1]++;
        await File.WriteAllBytesAsync(fixture.Clips[0].Clip.LocalPath, changed);
        Assert.True(Current(fixture));
        var error = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(fixture.Chat, ImageLimit, _root.FullName, default));
        Assert.Equal("changed", error.Code);
    }

    [Theory]
    [InlineData("Export storyboard scenes 2 to 4 without audio.")]
    [InlineData("Esporta le scene dalla 2 alla 4 dello storyboard senza audio")]
    [InlineData("/character story assemble-range 2 4")]
    public void Exact_bilingual_range_requests_stay_in_the_same_chat_story_route(string text)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, prompt) = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, action);
            var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(prompt);
            Assert.Equal(("assemble-range", 2, 4), (parsed.Operation, parsed.Number, parsed.Destination));
        }
    }

    [Theory]
    [InlineData("Export storyboard scenes 3 to 2 without audio")]
    [InlineData("Esporta le scene dalla 0 alla 2 dello storyboard senza audio")]
    [InlineData("Export storyboard scenes 2 to 13 without audio")]
    [InlineData("/character story assemble-range 2 2")]
    [InlineData("/character story assemble-range 1 3 4")]
    [InlineData("/character story assemble-range 1	2")]
    public void Invalid_range_requests_cannot_start_an_unrelated_job(string text)
    {
        var (action, prompt) = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(prompt).Operation);
    }

    [Fact]
    public void A_question_about_range_export_stays_ordinary_chat() =>
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can I export storyboard scenes 2 to 4 without audio?", RouteKind.ChatNormal, true).Action);

    [Theory]
    [InlineData("Check storyboard scenes 2 to 4.")]
    [InlineData("Controlla le scene dalla 2 alla 4 dello storyboard")]
    [InlineData("/character story check-scenes 2 4")]
    public void Exact_range_check_routes_to_a_local_check_not_an_export(string text)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, prompt) = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, action);
            var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(prompt);
            Assert.Equal(("check-scenes", 2, 4), (parsed.Operation, parsed.Number, parsed.Destination));
        }
    }

    [Theory]
    [InlineData("Check storyboard scenes 3 to 2.")]
    [InlineData("Check storyboard scenes 2 to 2.")]
    [InlineData("Check storyboard scenes 02 to 3.")]
    [InlineData("Check storyboard scenes 1 to 13.")]
    [InlineData("Check storyboard scenes 2 to 4 then export it.")]
    [InlineData("Check storyboard scenes 2 to 4\nExport them")]
    [InlineData("Controlla le scene dalla 0 alla 2 dello storyboard")]
    [InlineData("/character story check-scenes 01 2")]
    public void Invalid_imperative_range_never_falls_back_to_inference_or_export(string text)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
    }

    [Theory]
    [InlineData("Can we check storyboard scenes 2 to 3?")]
    [InlineData("Check storyboard scenes 2 to 3?")]
    [InlineData("Controlla le scene dalla 2 alla 3 dello storyboard?")]
    public void Range_check_questions_stay_general_chat(string text) =>
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, true).Action);

    [Fact]
    public async Task Exact_range_exports_only_selected_verified_clips_between_unfinished_neighbors()
    {
        var fixture = RangeFixture();
        var range = new ChatCharacterReferencePolicy.StorySceneRange(2, 3);
        string before = JsonSerializer.Serialize(fixture.Chat);
        var originalBytes = fixture.Clips.Select(clip => File.ReadAllBytes(clip.Clip.LocalPath)).ToArray();

        var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(fixture.Chat, ImageLimit,
            _root.FullName, default, exportRange: range);

        Assert.Equal(new[] { 2, 3 }, manifest.Clips.Select(receipt => receipt.Order));
        Assert.Equal(fixture.Board.Scenes.Skip(1).Take(2).Select(scene => scene.RevisionId), manifest.Clips.Select(receipt => receipt.RevisionId));
        Assert.Equal(fixture.Clips.Select(clip => clip.Reply.MediaJobId), manifest.Clips.Select(receipt => receipt.JobId));
        Assert.True(ChatCharacterReferencePolicy.MatchesStoryExportSelection(fixture.Chat, fixture.Board, manifest, ImageLimit, range));
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryExportSelection(fixture.Chat, fixture.Board, manifest, ImageLimit));
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryExportSelection(fixture.Chat, fixture.Board, manifest, ImageLimit, new(1, 2)));
        Assert.Equal(before, JsonSerializer.Serialize(fixture.Chat));
        for (int i = 0; i < originalBytes.Length; i++)
            Assert.Equal(originalBytes[i], File.ReadAllBytes(fixture.Clips[i].Clip.LocalPath));

        var full = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(fixture.Chat, ImageLimit, _root.FullName, default));
        Assert.Equal(("missing", 1), (full.Code, full.Order));
    }

    [Fact]
    public async Task Range_refuses_out_of_board_conflicting_stale_or_foreign_selections()
    {
        var fixture = RangeFixture();
        var range = new ChatCharacterReferencePolicy.StorySceneRange(2, 3);
        var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(fixture.Chat, ImageLimit,
            _root.FullName, default, exportRange: range);
        var outside = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(fixture.Chat, ImageLimit, _root.FullName, default, exportRange: new(2, 5)));
        Assert.Equal(("range", 0), (outside.Code, outside.Order));
        var both = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(fixture.Chat, ImageLimit, _root.FullName, default,
                fixture.Board.Scenes[1].RevisionId, range));
        Assert.Equal("range", both.Code);

        Conversation newOwner = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(fixture.Chat))!;
        newOwner.Id = Guid.NewGuid().ToString("N");
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryExportSelection(newOwner, fixture.Board, manifest, ImageLimit, range));
        Add(fixture.Chat, ChatCharacterReferencePolicy.StoryMove, "1").CharacterStorySceneId = fixture.Board.Scenes[2].Id;
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryExportSelection(fixture.Chat, fixture.Board, manifest, ImageLimit, range));
    }

    [Theory]
    [InlineData("incomplete request")]
    [InlineData("unconfirmed reply")]
    [InlineData("same revision on another scope")]
    public async Task Current_export_never_backtracks_after_a_later_attempt_in_a_reopened_chat(string interruption)
    {
        var original = await Story(exact: true);
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(original.Chat))!;
        var board = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(reopened, ImageLimit,
            _root.FullName, default, exactLiveHandoff: true);
        Assert.True(ChatCharacterReferencePolicy.MatchesStoryExportSelection(reopened, board, manifest, ImageLimit,
            exactLiveHandoff: true));
        Assert.Equal(original.Manifest.Clips, manifest.Clips);
        var scene = board.Scenes[0];
        var request = Add(reopened, ChatCharacterReferencePolicy.Video, scene.Motion, scene: scene.RevisionId);
        request.CharacterStoryScopeId = interruption == "same revision on another scope" ? Guid.NewGuid().ToString("N") : board.ScopeId;
        if (interruption == "unconfirmed reply")
        {
            var reply = Add(reopened, ChatCharacterReferencePolicy.VideoRender, "Unconfirmed", role: "assistant", scene: scene.RevisionId);
            reply.CharacterStoryScopeId = board.ScopeId;
            reply.MediaJobState = ChatMediaJobReconciler.StoryboardUnconfirmed;
        }
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryExportSelection(reopened, board, manifest, ImageLimit,
            exactLiveHandoff: true));
        var error = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(reopened, ImageLimit, _root.FullName, default, exactLiveHandoff: true));
        Assert.Equal(("missing", 1), (error.Code, error.Order));
        Assert.All(original.Clips, clip => Assert.True(File.Exists(clip.Clip.LocalPath)));
    }

    [Fact]
    public void Desktop_passes_the_range_only_to_the_existing_silent_route_after_verification()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        int command = view.IndexOf("if (command.Operation == \"assemble-range\")", StringComparison.Ordinal);
        Assert.True(command >= 0);
        string dispatch = view[command..view.IndexOf("if (command.Operation is \"check\"", command, StringComparison.Ordinal)];
        Assert.Contains("CheckCharacterStoryAsync(assemble: true, narrated: false", dispatch);
        Assert.Contains("StorySceneRange(command.Number, command.Destination)", dispatch);
        int start = view.IndexOf("private async Task CheckCharacterStoryAsync", StringComparison.Ordinal);
        int end = view.IndexOf("internal async Task ProvisionStoryRuntimeFromPickerAsync", start, StringComparison.Ordinal);
        string verify = view[start..end];
        Assert.Contains("cts.Token, reviewedScene?.RevisionId, exportRange", verify);
        Assert.Contains("owner, reviewedBoard, manifest, CharacterImageLimit, exportRange, exactLiveHandoff: true", verify);
        Assert.Contains("cts.Token, reviewedScene?.RevisionId, exportRange, exactLiveHandoff: assemble", verify);
        Assert.Contains("await StoryMediaClient.AssembleAsync(exportPeer, selection, OwnsStoryVisit, CanCommitExport, CommitResult, cts.Token)", verify);
        Assert.DoesNotContain("StoryMediaClient.ProvisionRuntimeAsync", verify);
        Assert.DoesNotContain("SendCharacterTurnAsync", verify);
        Assert.DoesNotContain("File.Delete(movie.LocalPath)", verify);
    }

    [Fact]
    public void Desktop_rechecks_both_export_variants_and_retires_results_without_deleting_paths()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int begin = view.IndexOf("private async Task CheckCharacterStoryAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int start = view.IndexOf("var reviewedBoard = ", begin, StringComparison.Ordinal);
        int manifest = view.IndexOf("BuildClipManifestAsync", begin, StringComparison.Ordinal);
        int guard = view.IndexOf("MatchesStoryExportSelection(", begin, StringComparison.Ordinal);
        int narrated = view.IndexOf("await StoryMediaClient.AssembleNarratedAsync(", begin, StringComparison.Ordinal);
        int silent = view.IndexOf("await StoryMediaClient.AssembleAsync(", begin, StringComparison.Ordinal);
        int attach = view.IndexOf("HistoryStore.SaveStoryboardExport(", guard, StringComparison.Ordinal);
        Assert.True(start > begin && manifest > start && guard > manifest && attach > guard && narrated > attach && silent > narrated);
        Assert.True(view.LastIndexOf("CheckExportSelection();", narrated, StringComparison.Ordinal) > guard);
        Assert.True(view.LastIndexOf("CheckExportSelection();", silent, StringComparison.Ordinal) > narrated);
        Assert.Contains("CheckExportSelection();", view[guard..attach]);
        Assert.DoesNotContain("EnsureRunningAsync", view[guard..silent]);
        Assert.DoesNotContain("File.Delete(movie.LocalPath)", view[begin..attach]);
    }

    [Fact]
    public void Montage_and_report_share_visit_retirement_and_only_a_saved_montage_is_displayed()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int begin = view.IndexOf("private async Task CheckCharacterStoryAsync", StringComparison.Ordinal);
        int end = view.IndexOf("internal async Task ProvisionStoryRuntimeFromPickerAsync", begin, StringComparison.Ordinal);
        string method = view[begin..end];
        Assert.Contains("ConversationRevision == ownerVisit", method);
        Assert.Contains("ConversationChanged += RetireReport;", method);
        Assert.Contains("gaming.StateChanged += RetireReportForGaming;", method);
        int checkpoint = method.IndexOf("CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)", StringComparison.Ordinal);
        int send = method.IndexOf("await StoryMediaClient.AssembleAsync", StringComparison.Ordinal);
        int commit = method.IndexOf("HistoryStore.SaveStoryboardExport(", StringComparison.Ordinal);
        int publication = method.IndexOf("owner.Messages.Add(result);", commit, StringComparison.Ordinal);
        int confirmation = method.IndexOf("MessageAdded?.Invoke(result!);", StringComparison.Ordinal);
        Assert.True(checkpoint >= 0 && commit > checkpoint && send > commit && publication > send && confirmation > publication);
        Assert.Contains("HistoryStore.MatchesNamedStoryboardEditableHistory(owner, exportCheckpoint)", method[checkpoint..send]);
        Assert.Contains("CanCommitExport", method[commit..publication]);
        Assert.Contains("if (!committed.HasValue) return false", method[commit..publication]);
        Assert.Contains("if (attached && !localCheckpoint && OwnsStoryVisit())", method[confirmation..]);
        Assert.DoesNotContain("HistoryStore.Save(owner, localCheckpoint)", method[commit..confirmation]);
    }

    [Fact]
    public void Montage_client_only_publishes_and_rolls_back_the_held_attempt_on_its_reviewed_core()
    {
        const string relative = "src/PaRuX.App/Services/StoryMediaClient.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        int begin = view.IndexOf("private static async Task AssembleCoreAsync", StringComparison.Ordinal);
        int end = view.IndexOf("internal static async Task ShareCommittedMovieAsync", begin, StringComparison.Ordinal);
        string method = view[begin..end];
        int sender = method.IndexOf("client.SendAsync", StringComparison.Ordinal);
        int receipt = method.IndexOf("StoryExportBody.ReadReceipt", StringComparison.Ordinal);
        int stage = method.IndexOf("OpenWindowsStage(staging, needRead: true)", StringComparison.Ordinal);
        int verify = method.IndexOf("StoryExportBody.TryCopyAsync(input, output", StringComparison.Ordinal);
        int rename = method.IndexOf("RenameWindowsStage(output.SafeFileHandle, final)", StringComparison.Ordinal);
        int commit = method.IndexOf("commit(movie, receipt.Digest, OwnsPeer)", StringComparison.Ordinal);
        int discard = method.IndexOf("if (!committed) DocumentFileIntake.DiscardWindowsStage(output.SafeFileHandle)", StringComparison.Ordinal);
        Assert.True(sender >= 0 && receipt > sender && stage > receipt && verify > stage
            && rename > verify && commit > rename && discard > commit);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", method[..sender]);
        Assert.Contains("peer.OwnerToken", method[..sender]);
        Assert.Contains("TryReadReviewedCoreIdentity() == peer", method[..sender]);
        Assert.Contains("if (!IsCurrent() || !commit", method);
        Assert.DoesNotContain("GetCurrentBootstrap", method);
        Assert.DoesNotContain("EnsureRunningAsync", method);
        Assert.DoesNotContain("File.Move", method);
        Assert.DoesNotContain("File.Delete", method);
    }

    [Fact]
    public void Montage_checkpoint_reserves_the_saved_predecessor_and_rechecks_ownership_before_commit()
    {
        const string relative = "src/PaRuX.App/Services/HistoryStore.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        string store = view.Split("internal static DateTime? SaveStoryboardExport", StringSplitOptions.None)[1]
            .Split("internal sealed record TrackedStoryboardClipCommit", StringSplitOptions.None)[0];
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", store);
        Assert.Contains("CloneConversation(owner)", store);
        Assert.Contains("candidate.Messages.Add(result);", store);
        Assert.Contains("SaveCore(candidate, localCheckpoint, checkpoint,", store);
        Assert.Contains("ownsSelection() && MatchesStoryboardEditableHistory(staged, durable, stagedSuffix: 1)", store);
        Assert.Contains("retainSupersededPath: false, confirmExactWrite: () => ownsSelection()", store);
        Assert.DoesNotContain("owner.Messages.Add(result);", store);
    }

    [Theory]
    [InlineData("Export storyboard clips in this order: 4, 2, 6.")]
    [InlineData("Esporta le clip dello storyboard in questo ordine: 4,2,6")]
    [InlineData("/character story assemble-ordered 4, 2, 6")]
    public void Ordered_export_uses_exact_user_order_in_the_local_story_route(string prompt)
    {
        var route = ChatCharacterReferencePolicy.Parse(prompt, RouteKind.ChatNormal, hasPin: false);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal(ChatCharacterReferencePolicy.ExportStoryboardInOrder, command.Operation);
        var selection = Assert.IsType<ChatCharacterReferencePolicy.StorySceneOrder>(
            ChatCharacterReferencePolicy.StorySceneOrder.Read(command.Text));
        Assert.Equal(new[] { 4, 2, 6 }, selection.Ordinals);
    }

    [Theory]
    [InlineData("Export storyboard clips in this order: 4, 2, 4")]
    [InlineData("Export storyboard clips in this order: 4")]
    [InlineData("Export storyboard clips in this order: 04, 2")]
    [InlineData("Export storyboard clips in this order: 4, +2")]
    [InlineData("Export storyboard clips in this order: 4, 13")]
    [InlineData("Export storyboard clips in this order: 4, 2 with narration")]
    [InlineData("Export storyboard clips in this order: 4,\n2")]
    [InlineData("Export storyboard clips in this order: 4, 2,")]
    [InlineData("/character story assemble-ordered 4,4")]
    public void Ambiguous_and_mixed_ordered_commands_never_materialize_any_other_route(string prompt)
    {
        var route = ChatCharacterReferencePolicy.Parse(prompt, RouteKind.Video, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
    }

    [Fact]
    public void Quoted_examples_or_questions_about_the_order_remain_ordinary_chat()
    {
        Assert.Null(ChatCharacterReferencePolicy.Parse("Export storyboard clips in this order: 4, 2?", RouteKind.ChatNormal, true).Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse("“Export storyboard clips in this order: 4, 2”", RouteKind.ChatNormal, true).Action);
    }

    [Fact]
    public async Task Ordered_subset_skips_unfinished_neighbors_and_keeps_montage_order_without_editing_the_board()
    {
        var fixture = OrderedFixture();
        string before = JsonSerializer.Serialize(fixture.Chat);
        var order = ChatCharacterReferencePolicy.StorySceneOrder.Read("4,2,6")!;
        var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(fixture.Chat, ImageLimit,
            _root.FullName, default, exactLiveHandoff: true, exportOrder: order, ownsOrderedRead: () => true);
        Assert.Equal(new[] { 4, 2, 6 }, manifest.Clips.Select(row => row.Order));
        Assert.Equal(new[] { fixture.Clips[1].Clip.LocalPath, fixture.Clips[0].Clip.LocalPath, fixture.Clips[2].Clip.LocalPath },
            manifest.LocalSelection.Select(row => row.Path));
        Assert.True(ChatCharacterReferencePolicy.MatchesStoryExportSelection(fixture.Chat, fixture.Board, manifest, ImageLimit,
            exactLiveHandoff: true, exportOrder: order));
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryExportSelection(fixture.Chat, fixture.Board, manifest, ImageLimit,
            exactLiveHandoff: true, exportOrder: ChatCharacterReferencePolicy.StorySceneOrder.Read("2,4,6")));
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryExportSelection(fixture.Chat, fixture.Board, manifest, ImageLimit,
            exactLiveHandoff: true));
        Assert.Equal(before, JsonSerializer.Serialize(fixture.Chat));
    }

    [Theory]
    [InlineData("missing", 3)]
    [InlineData("changed", 4)]
    [InlineData("later", 4)]
    [InlineData("fork", 0)]
    [InlineData("retired", 0)]
    [InlineData("no-ownership", 0)]
    [InlineData("conflicting-range", 0)]
    public async Task Ordered_export_refuses_stale_or_ambiguous_scope_without_trying_a_different_clip(string scenario, int ordinal)
    {
        var fixture = OrderedFixture();
        var order = ChatCharacterReferencePolicy.StorySceneOrder.Read(scenario == "missing" ? "4,3,2" : "4,2,6")!;
        if (scenario == "changed")
            await File.WriteAllBytesAsync(fixture.Clips[1].Clip.LocalPath, [.. (await File.ReadAllBytesAsync(fixture.Clips[1].Clip.LocalPath))[..^1], 0]);
        if (scenario == "later")
            Add(fixture.Chat, ChatCharacterReferencePolicy.Video, "unconfirmed", scene: fixture.Board.Scenes[3].RevisionId)
                .CharacterStoryScopeId = fixture.Board.ScopeId;
        if (scenario == "fork") fixture.Chat.ParentConversationId = Guid.NewGuid().ToString("N");
        int visits = 0;
        var error = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(fixture.Chat, ImageLimit, _root.FullName, default,
                exportRange: scenario == "conflicting-range" ? new(2, 3) : null, exactLiveHandoff: true, exportOrder: order,
                ownsOrderedRead: scenario == "no-ownership" ? null : () => scenario != "retired" || ++visits < 6));
        Assert.Equal(ordinal, error.Order);
        Assert.Equal(scenario switch { "fork" or "conflicting-range" => "range", "retired" or "no-ownership" => "selection-changed",
            "later" => "missing", _ => scenario }, error.Code);
    }

    [Theory]
    [InlineData("Export storyboard clips with narration in this order: 4, 2, 6.", "assemble-narrated-ordered")]
    [InlineData("Esporta le clip dello storyboard con narrazione in questo ordine: 4,2,6", "assemble-narrated-ordered")]
    [InlineData("/character story assemble-narrated-ordered 4, 2, 6", "assemble-narrated-ordered")]
    [InlineData("Export storyboard clips with narration in this order: 4, 4", "invalid")]
    [InlineData("Export storyboard clips with narration in this order: 4, 02", "invalid")]
    [InlineData("Export storyboard clips with narration in this order: 4, 2 without audio", "invalid")]
    [InlineData("Export storyboard clips with narration in this order: 4, 2?", null)]
    public void Narrated_order_has_its_own_local_command_and_never_switches_to_silent(string text, string? action)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        if (action is null) { Assert.Null(route.Action); return; }
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal(action, command.Operation);
        if (action != "invalid")
            Assert.Equal(new[]{4,2,6}, ChatCharacterReferencePolicy.StorySceneOrder.Read(command.Text)!.Ordinals);
    }

    [Theory]
    [InlineData("vacant", true)]
    [InlineData("current-voice", true)]
    [InlineData("explicit-detach", true)]
    [InlineData("unselected-corrupt", true)]
    [InlineData("no-selected-track", false)]
    [InlineData("orphan-detach", false)]
    [InlineData("orphaned-voice-receipt", false)]
    [InlineData("duplicate", false)]
    [InlineData("foreign-current", false)]
    [InlineData("corrupt", false)]
    [InlineData("previous-revision-voice", false)]
    [InlineData("previous-undo-revision-voice", false)]
    [InlineData("protected", false)]
    [InlineData("fork", false)]
    public void Narrated_order_requires_a_positive_current_voice_or_genuine_silence(string scenario, bool allowed)
    {
        var (chat, board, _) = OrderedFixture();
        var order = ChatCharacterReferencePolicy.StorySceneOrder.Read("4,2,6")!;
        var placeholder = new PaRuX.Models.StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        if (scenario != "no-selected-track") Attach(chat, board, 4, placeholder);
        if (scenario is "current-voice" or "explicit-detach" or "duplicate" or "foreign-current" or "protected")
        {
            var attached = Attach(chat, board, 2, placeholder);
            if (scenario == "duplicate") Attach(chat, board, 2, placeholder).MessageId = attached.MessageId;
            if (scenario == "foreign-current") attached.CharacterReferenceOwnerId = Guid.NewGuid().ToString("N");
            if (scenario == "protected") attached.SwitchedToUncensored = true;
        }
        if (scenario is "explicit-detach" or "orphan-detach")
            Attach(chat, board, 2, null).CharacterReferenceAction = ChatCharacterReferencePolicy.StoryNarrationClear;
        if (scenario == "orphaned-voice-receipt")
            Attach(chat, board, 2, placeholder).CharacterReferenceAction = "unknown";
        if (scenario is "corrupt" or "unselected-corrupt")
            Attach(chat, board, scenario == "corrupt" ? 2 : 1, null);
        if (scenario is "previous-revision-voice" or "previous-undo-revision-voice")
        {
            string stableId = board.Scenes[1].Id;
            if (scenario == "previous-undo-revision-voice")
            {
                var provisional = Add(chat, ChatCharacterReferencePolicy.StoryEdit, "Second | Provisional still | Move", scene: stableId);
                provisional.CharacterStoryScopeId = board.ScopeId;
                var undo = Add(chat, ChatCharacterReferencePolicy.StoryUndoPromptEdit, "undo-prompt-edit", digest: StartDigest, scene: stableId);
                undo.CharacterStoryScopeId = board.ScopeId;
                undo.CharacterStoryLifecycleParentId = board.ScopeId;
                undo.CharacterStoryPromptEditId = provisional.MessageId;
                board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
                Assert.Equal(undo.MessageId, board.Scenes[1].RevisionId);
            }
            Attach(chat, board, 2, placeholder);
            Add(chat, ChatCharacterReferencePolicy.StoryEdit, "Second | Revised still | Move", scene: stableId)
                .CharacterStoryScopeId = board.ScopeId;
            board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
            Assert.NotEqual(board.Scenes[1].Id, board.Scenes[1].RevisionId);
        }
        if (scenario == "fork") chat.ParentConversationId = Guid.NewGuid().ToString("N");
        string before = JsonSerializer.Serialize(chat);
        var selection = ChatCharacterReferencePolicy.CaptureNarrationExport(chat, board, exportOrder: order);
        Assert.Equal(allowed, selection is not null);
        if (selection is not null)
        {
            var revisions = new[] { board.Scenes[3].RevisionId, board.Scenes[1].RevisionId, board.Scenes[5].RevisionId };
            Assert.Equal(revisions, selection.Select(entry => entry.Target.RevisionId));
            Assert.Equal(scenario == "current-voice", selection[1].Receipt is not null);
            Assert.Null(selection[2].Receipt);
            Assert.True(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, selection, exportOrder: order));
            Assert.True(ChatCharacterReferencePolicy.MatchesNarratedClipOrder(board, revisions, null, order));
            Assert.False(ChatCharacterReferencePolicy.MatchesNarratedClipOrder(board, revisions.Reverse(), null, order));
            Assert.False(ChatCharacterReferencePolicy.MatchesNarratedClipOrder(board, revisions, new(2, 4), order));
            Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, selection,
                exportOrder: ChatCharacterReferencePolicy.StorySceneOrder.Read("2,4,6")));
            Assert.Equal(before, JsonSerializer.Serialize(chat));
            Attach(chat, board, 6, placeholder);
            Assert.False(ChatCharacterReferencePolicy.MatchesNarrationExport(chat, board, selection, exportOrder: order));
        }
    }

    internal static ChatMessage Attach(Conversation chat, ChatCharacterReferencePolicy.Storyboard board, int ordinal,
        PaRuX.Models.StoryNarrationReceipt? receipt)
    {
        var row = Add(chat, ChatCharacterReferencePolicy.StoryNarration, "Local voice", scene: board.Scenes[ordinal - 1].RevisionId);
        row.Role = "assistant";
        row.CharacterStoryScopeId = board.ScopeId;
        row.CharacterStoryNarration = receipt;
        return row;
    }

    internal string Root => _root.FullName;

    internal (Conversation Chat, ChatCharacterReferencePolicy.Storyboard Board, (ChatMessage Reply, ChatAttachment Clip)[] Clips) OrderedFixture()
    {
        var chat = new Conversation();
        var pin = Image();
        Add(chat, ChatCharacterReferencePolicy.Pin, "Pin", pin, StartDigest);
        Add(chat, ChatCharacterReferencePolicy.StoryStart, "Local ordered fixture");
        for (int i = 1; i <= 6; i++)
            Add(chat, ChatCharacterReferencePolicy.StoryScene, $"Scene {i} | Still | Move");
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var clips = new[] { MakeClip(chat, board.Scenes[1].RevisionId, pin, 2, board),
            MakeClip(chat, board.Scenes[3].RevisionId, pin, 4, board),
            MakeClip(chat, board.Scenes[5].RevisionId, pin, 6, board) };
        return (chat, board, clips);
    }

    private sealed record Fixture(Conversation Chat, ChatCharacterReferencePolicy.Storyboard Board,
        ChatCharacterReferencePolicy.StoryClipManifest Manifest, (ChatMessage Reply, ChatAttachment Clip)[] Clips);

    private bool Current(Fixture fixture) =>
        ChatCharacterReferencePolicy.MatchesStoryExportSelection(fixture.Chat, fixture.Board, fixture.Manifest, ImageLimit);

    private async Task<Fixture> Story(bool exact = false)
    {
        var chat = new Conversation();
        var pin = Image();
        Add(chat, ChatCharacterReferencePolicy.Pin, "Pin", pin, StartDigest);
        Add(chat, ChatCharacterReferencePolicy.StoryStart, "Local fixture");
        var first = Add(chat, ChatCharacterReferencePolicy.StoryScene, "First | Still | Motion").MessageId!;
        var second = Add(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Dawn | Walk").MessageId!;
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var clips = new[] { MakeClip(chat, first, pin, 1, exact ? board : null),
            MakeClip(chat, second, pin, 2, exact ? board : null) };
        var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(chat, ImageLimit, _root.FullName, default,
            exactLiveHandoff: exact);
        return new(chat, board, manifest, clips);
    }

    private (Conversation Chat, ChatCharacterReferencePolicy.Storyboard Board, (ChatMessage Reply, ChatAttachment Clip)[] Clips) RangeFixture()
    {
        var chat = new Conversation();
        var pin = Image();
        Add(chat, ChatCharacterReferencePolicy.Pin, "Pin", pin, StartDigest);
        Add(chat, ChatCharacterReferencePolicy.StoryStart, "Local range fixture");
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "First unfinished | Still | Wait");
        var second = Add(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Dawn | Walk").MessageId!;
        var third = Add(chat, ChatCharacterReferencePolicy.StoryScene, "Third | Noon | Run").MessageId!;
        Add(chat, ChatCharacterReferencePolicy.StoryScene, "Fourth unfinished | Dark | Stop");
        var clips = new[] { MakeClip(chat, second, pin, 2), MakeClip(chat, third, pin, 3) };
        return (chat, ChatCharacterReferencePolicy.ReadStoryboard(chat)!, clips);
    }

    private ChatAttachment Image()
    {
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10];
        string path = Path.Combine(_root.FullName, Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(path, bytes);
        return new() { LocalPath = path, FileName = "fixture.png", MediaType = "image/png", SizeBytes = bytes.Length };
    }

    private (ChatMessage, ChatAttachment) MakeClip(Conversation chat, string revision, ChatAttachment pin, byte suffix,
        ChatCharacterReferencePolicy.Storyboard? exact = null)
    {
        var still = Image();
        var scene = exact?.Scenes.Single(item => item.RevisionId == revision);
        Add(chat, ChatCharacterReferencePolicy.Edit, scene?.Still ?? "Still", pin, StartDigest, scene: revision)
            .CharacterStoryScopeId = exact?.ScopeId;
        var rendered = Add(chat, ChatCharacterReferencePolicy.Render, "Rendered", digest: StartDigest,
            role: "assistant", scene: revision);
        rendered.CharacterStoryScopeId = exact?.ScopeId;
        ChatMediaJobReconciler.BeginStep(rendered, "edit", chainVideoPending: false);
        ChatMediaJobReconciler.SetJobId(rendered, Guid.NewGuid().ToString("N"));
        ChatMediaJobReconciler.ApplyCompleted(rendered, still, rendered.MediaJobId!, "scene");

        Add(chat, ChatCharacterReferencePolicy.Video, scene?.Motion ?? "Motion", still, StartDigest, scene: revision)
            .CharacterStoryScopeId = exact?.ScopeId;
        byte[] bytes = [0, 0, 0, 12, 102, 116, 121, 112, 105, 115, 111, suffix];
        string path = Path.Combine(_root.FullName, Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllBytes(path, bytes);
        var clip = new ChatAttachment { LocalPath = path, FileName = "fixture.mp4", MediaType = "video/mp4", SizeBytes = bytes.Length };
        var reply = Add(chat, ChatCharacterReferencePolicy.VideoRender, "Clip",
            digest: Convert.ToHexString(SHA256.HashData(bytes)), role: "assistant", scene: revision);
        reply.CharacterStoryScopeId = exact?.ScopeId;
        ChatMediaJobReconciler.BeginStep(reply, "video", chainVideoPending: false);
        ChatMediaJobReconciler.SetJobId(reply, Guid.NewGuid().ToString("N"));
        ChatMediaJobReconciler.ApplyCompleted(reply, clip, reply.MediaJobId!, "scene");
        return (reply, clip);
    }

    private static ChatMessage Add(Conversation chat, string action, string content, ChatAttachment? attachment = null,
        string? digest = null, string role = "user", string? scene = null)
    {
        var item = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = role, Content = content,
            CharacterReferenceAction = action, CharacterReferenceOwnerId = chat.Id, CharacterReferenceDigest = digest,
            CharacterStorySceneId = scene, Attachments = attachment is null ? [] : [attachment] };
        chat.Messages.Add(item);
        return item;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
