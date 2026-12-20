using System.Buffers.Binary;
using System.Security.Cryptography;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class StoryboardStillComparisonTests
{
    private const int Limit = 1024;
    private static readonly string PinDigest = new('a', 64);
    // Complete bounded envelope, deliberately not used for a decoder claim.
    private static readonly byte[] Png = Convert.FromHexString(
        "89504E470D0A1A0A0000000D494844520000000100000001080200000000000000000000014944415401000000000000000049454E4400000000");
    private static readonly StoryboardStillComparison.Selection Both = new(1, 2);

    [Theory]
    [InlineData("Compare storyboard stills 2 and 1.", 2, 1)]
    [InlineData("Confronta le immagini delle scene 1 e 2 dello storyboard", 1, 2)]
    [InlineData("Compare storyboard stills", 0, 0)]
    [InlineData("Compare storyboard stills: 1 and 2", 0, 0)]
    [InlineData("Compare storyboard stills\t1 and 2", 0, 0)]
    [InlineData("Confronta le immagini delle scene: 1 e 2 dello storyboard", 0, 0)]
    [InlineData("Compare storyboard stillsheets for printing", -1, -1)]
    [InlineData("Confronta le immagini delle scene di un film", -1, -1)]
    [InlineData("Compare storyboard stills 1 and 1", 0, 0)]
    [InlineData("Compare storyboard stills 01 and 2", 0, 0)]
    [InlineData("Compare storyboard stills 1 and 2 and publish", 0, 0)]
    [InlineData("Compare storyboard stills 1 and 13", 0, 0)]
    [InlineData("Compare storyboard stills 1 and 2?", -1, -1)]
    [InlineData("Explain how to compare storyboard stills 1 and 2", -1, -1)]
    public void Only_explicit_whole_message_visual_commands_are_consumed_without_generation(string text, int first, int second)
    {
        var result = StoryboardStillComparison.Parse(text);
        Assert.Equal(first < 0 ? null : new StoryboardStillComparison.Selection(first, second), result);
        var route = Parse(text, RouteKind.ChatNormal);
        Assert.Equal(first < 0 ? null : Story, route.Action);
        if (first >= 0) Assert.Equal("invalid", ParseStoryCommand(route.Prompt).Operation);
    }

    [Fact]
    public void Comparison_keeps_the_order_of_two_exact_current_receipts_and_refuses_cross_chat_or_later_unfinished_work()
    {
        var (chat, a, b) = RecordPair();
        var checkedPair = Assert.IsType<StoryboardStillComparison.Pair>(StoryboardStillComparison.Capture(chat, new(2, 1), Limit));
        Assert.Equal((b.Id, a.Id), (checkedPair.First.Id, checkedPair.Second!.Id));
        Assert.Equal(("Boat", "Pier"), (checkedPair.First.Title, checkedPair.Second!.Title));
        Assert.Null(StoryboardStillComparison.Capture(ConversationBranching.Duplicate(chat), Both, Limit));
        var prior = Assert.IsType<StoryboardStillComparison.Pair>(StoryboardStillComparison.Capture(chat, Both, Limit));
        a.FileName = "renamed.png";
        Assert.NotEqual(prior, StoryboardStillComparison.Capture(chat, Both, Limit));
        var board = ReadStoryboard(chat)!;
        chat.Messages.Add(Row(chat, Edit, "Later pending", board.ScopeId, board.Scenes[1].RevisionId));
        Assert.Null(StoryboardStillComparison.Capture(chat, Both, Limit));
    }

    [Fact]
    public void Neither_stale_scope_nor_unbound_newer_still_can_make_a_pair()
    {
        var (chat, _, _) = RecordPair();
        chat.Messages[^1].CharacterStoryScopeId = Guid.NewGuid().ToString("N");
        Assert.Null(StoryboardStillComparison.Capture(chat, Both, Limit));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("same-size-substitution", false)]
    [InlineData("truncated", false)]
    [InlineData("wrong-envelope", false)]
    [InlineData("oversized-dimensions", false)]
    [InlineData("outside-managed-folder", false)]
    public async Task Only_exact_bounded_ordinary_local_png_bytes_can_reach_a_view(string scenario, bool accept)
    {
        var root = Directory.CreateTempSubdirectory("parux-still-review-");
        try
        {
            string local = Directory.CreateDirectory(Path.Combine(root.FullName, "generated")).FullName;
            string path = Path.Combine(scenario == "outside-managed-folder" ? root.FullName : local, Guid.NewGuid().ToString("N") + ".png");
            byte[] bytes = (byte[])Png.Clone();
            if (scenario == "wrong-envelope") bytes[0] = 0;
            if (scenario == "oversized-dimensions") BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), 20_000);
            var source = new StoryboardStillComparison.Source(1, "Pier", "revision", "asset", "still.png",
                path, "job", bytes.Length, Digest(bytes));
            if (scenario == "same-size-substitution") bytes[45] ^= 1;
            if (scenario == "truncated") bytes = bytes[..^1];
            await File.WriteAllBytesAsync(path, bytes);

            byte[]? admitted = await StoryboardStillComparison.ReadVerifiedAsync(source, local, local, default);
            if (accept) Assert.Equal(bytes, admitted);
            else Assert.Null(admitted);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_redirected_png_or_cancelled_visit_does_not_admit_bytes()
    {
        var root = Directory.CreateTempSubdirectory("parux-still-refused-");
        try
        {
            string target = Path.Combine(root.FullName, "target.png");
            string alias = Path.Combine(root.FullName, Guid.NewGuid().ToString("N") + ".png");
            await File.WriteAllBytesAsync(target, Png);
            var source = new StoryboardStillComparison.Source(1, "Pier", "revision", "asset", "still.png",
                alias, "job", Png.Length, Digest(Png));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                StoryboardStillComparison.ReadVerifiedAsync(source, root.FullName, root.FullName, new CancellationToken(canceled: true)));
            if (!OperatingSystem.IsWindows())
            {
                File.CreateSymbolicLink(alias, target);
                Assert.Null(await StoryboardStillComparison.ReadVerifiedAsync(source, root.FullName, root.FullName, default));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("Preview pinned character reference 2.", 2)]
    [InlineData("Mostra l’anteprima del riferimento fissato 3 del personaggio!", 3)]
    [InlineData("Mostra l'anteprima del riferimento fissato 1 del personaggio", 1)]
    [InlineData("Preview pinned character reference 4", 0)]
    [InlineData("Preview pinned character reference 01", 0)]
    [InlineData("Preview pinned character reference", 0)]
    [InlineData("Preview pinned character reference 2 and publish", 0)]
    [InlineData("Preview pinned character reference 2\n", 0)]
    [InlineData("Preview pinned character reference 2?", -1)]
    [InlineData("Why preview pinned character reference 2", -1)]
    public void Explicit_numbered_reference_preview_is_local_without_consuming_ordinary_questions(string command, int slot)
    {
        var selection = StoryboardStillComparison.Parse(command);
        Assert.Equal(slot < 0 ? null : new StoryboardStillComparison.Selection(0, slot,
            PreviewOnly: true, PreviewReference: true), selection);
    }

    [Fact]
    public async Task Reviews_inactive_reference_bytes_from_saved_chat_without_a_storyboard_or_switch()
    {
        var root = Directory.CreateTempSubdirectory("parux-pinned-preview-");
        try
        {
            var owner = new Conversation();
            string selectedPath = Path.Combine(root.FullName, Guid.NewGuid().ToString("N") + ".png");
            await File.WriteAllBytesAsync(selectedPath, Png);
            var active = new ChatAttachment { LocalPath = Path.Combine(root.FullName, Guid.NewGuid().ToString("N") + ".png"),
                FileName = "active.png", SizeBytes = Png.Length };
            var selected = new ChatAttachment { LocalPath = selectedPath, FileName = "second.png", SizeBytes = Png.Length };
            var pin = Row(owner, Pin, "Reference set");
            pin.Attachments = [active, selected];
            pin.CharacterReferenceIndex = 1;
            pin.CharacterReferenceDigest = PinDigest;
            pin.CharacterReferenceDigests = [PinDigest, Digest(Png)];
            owner.Messages.Add(pin);
            var selection = new StoryboardStillComparison.Selection(0, 2, PreviewOnly: true, PreviewReference: true);
            Conversation Saved() => System.Text.Json.JsonSerializer.Deserialize<Conversation>(
                System.Text.Json.JsonSerializer.Serialize(owner))!;
            var review = Assert.IsType<StoryboardStillComparison.Pair>(StoryboardStillComparison.Capture(owner, selection, Limit));
            Assert.Equal(selected.Id, review.First.Id);
            Assert.Equal(Digest(Png), review.First.Sha256);
            Assert.Null(review.Second);
            Assert.True(StoryboardStillComparison.MatchesSavedReferencePreview(owner, Saved(), selection, Limit, review));
            Assert.False(StoryboardStillComparison.MatchesSavedReferencePreview(owner, null, selection, Limit, review));
            var changed = Saved();
            changed.Messages[0].Attachments[1].LocalPath = active.LocalPath;
            Assert.False(StoryboardStillComparison.MatchesSavedReferencePreview(owner, changed, selection, Limit, review));
            Assert.Equal(Png, await StoryboardStillComparison.ReadVerifiedAsync(review.First, root.FullName, root.FullName, default));
            byte[] replacement = (byte[])Png.Clone();
            replacement[^1] ^= 1;
            await File.WriteAllBytesAsync(selectedPath, replacement);
            Assert.Null(await StoryboardStillComparison.ReadVerifiedAsync(review.First, root.FullName, root.FullName, default));
            Assert.Equal(1, pin.CharacterReferenceIndex);
            Assert.Single(owner.Messages);

            owner.IsIncognito = true;
            Assert.Null(StoryboardStillComparison.Capture(owner, selection, Limit));
            owner.IsIncognito = false;
            owner.Messages.Add(new ChatMessage { MessageId = pin.MessageId!.ToUpperInvariant() });
            Assert.Null(StoryboardStillComparison.Capture(owner, selection, Limit));
            owner.Messages.RemoveAt(1);
            owner.Messages.Add(Row(new Conversation(), Clear, "Foreign event"));
            Assert.Null(StoryboardStillComparison.Capture(owner, selection, Limit));
            owner.Messages.RemoveAt(1);
            owner.Messages.Add(Row(owner, Clear, "Cleared"));
            Assert.Null(StoryboardStillComparison.Capture(owner, selection, Limit));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Reference_review_checks_the_same_read_only_saved_row_before_opening()
    {
        string composer = ReadFile("Views", "ChatView.xaml.cs");
        int begin = composer.IndexOf("PreviewReference: true } referencePreview", StringComparison.Ordinal);
        Assert.Contains("Pinned reference preview", composer[begin..]);
        Assert.Contains("CompareRecordedStoryboardStillsAsync(owner, referencePreview, text)", composer);
        string view = ReadFile("Views", "ChatView.StoryboardStillComparison.cs");
        Assert.Contains("HistoryStore.CaptureNamedStoryboardCheckpoint(accepted.ChatId, readOnly: true)", view);
        Assert.Contains("savedIdentity != checkpoint.Identity", view);
        Assert.Contains("ChatCharacterReferencePolicy.Pin or ChatCharacterReferencePolicy.Clear", view);
        Assert.Contains("!await MatchesSavedReferenceAsync() || !Current()", view);
        Assert.Contains("StoryboardStillComparison.Parse(composed) is { PreviewReference: true }",
            ReadFile("Services", "ChatSession.DictationAdmission.cs"));
        Assert.Contains("Preview pinned character reference 1", ReadFile("Services", "ChatSession.cs"));
    }

    [Fact]
    public void Composer_uses_exact_pair_before_send_and_does_not_persist_or_export()
    {
        var view = ReadFile("Views", "ChatView.xaml.cs");
        int start = view.IndexOf("StoryboardStillComparison.Parse(slash.stripped)", StringComparison.Ordinal);
        int end = view.IndexOf("StoryClipPreviewTitle(slash.stripped)", start, StringComparison.Ordinal);
        string command = view[start..end];
        Assert.Contains("owner.IsIncognito || _pendingAttachments.Count != 0 || slash.skillId is not null", command);
        Assert.Contains("CompareRecordedStoryboardStillsAsync(owner, stillPair, text)", command);
        Assert.DoesNotContain("SendAsync", command);
        string comparison = ReadFile("Views", "ChatView.StoryboardStillComparison.cs");
        Assert.Contains("accepted == StoryboardStillComparison.Capture(owner, selection, limit)", comparison);
        Assert.Contains("await StoryboardStillComparison.ReadVerifiedAsync(accepted.First", comparison);
        Assert.Contains("await StoryboardStillComparison.ReadVerifiedAsync(accepted.Second", comparison);
        Assert.Contains("visit.ReleaseOnRetire(RetireView)", comparison);
        Assert.Contains("storyboard", comparison);
        Assert.DoesNotContain("Export", comparison);
        Assert.DoesNotContain("HistoryStore.Save", comparison);
    }

    [Fact]
    public void The_read_only_comparison_does_not_consume_a_retyped_draft()
    {
        string view = ReadFile("Views", "ChatView.StoryboardStillComparison.cs");
        int capture = view.IndexOf("var composerVisit = _boundAttachmentVisit;", StringComparison.Ordinal);
        int subscribe = view.IndexOf("InputBox.TextChanged += ObserveDraftChange;", StringComparison.Ordinal);
        int imageRead = view.IndexOf("await StoryboardStillComparison.ReadVerifiedAsync(accepted.First", StringComparison.Ordinal);
        int show = view.IndexOf("await dialog.ShowAsync();", StringComparison.Ordinal);
        int clear = view.IndexOf("ChatDraftCoordinator.Current.ClearDraft(owner.Id);", StringComparison.Ordinal);
        int cleanup = view.IndexOf("InputBox.TextChanged -= ObserveDraftChange;", StringComparison.Ordinal);
        Assert.True(capture >= 0 && capture < subscribe && subscribe < imageRead
            && imageRead < show && show < clear && clear < cleanup);
        Assert.Contains("=> draftChanged = true;", view[capture..subscribe]);
        Assert.Contains("!draftChanged && Current() && OwnsComposerVisit(owner, composerVisit)", view[capture..subscribe]);
        Assert.Contains("InputBox.Text == command && _pendingAttachments.Count == 0", view[capture..subscribe]);
        Assert.Contains("if (OwnsUnchangedDraft())", view[show..clear]);
        Assert.Contains("finally", view[clear..cleanup]);
    }

    [Theory]
    [InlineData("Compare the pinned character reference with storyboard scene 2.", 2)]
    [InlineData("Confronta il riferimento fissato del personaggio con la scena 2 dello storyboard", 2)]
    [InlineData("Compare the pinned character reference with storyboard scene", 0)]
    [InlineData("Compare the pinned character reference with storyboard scene: 2", 0)]
    [InlineData("Confronta il riferimento fissato del personaggio con la scena", 0)]
    [InlineData("Confronta il riferimento fissato del personaggio con la scena\u20282 dello storyboard", 0)]
    [InlineData("Compare the pinned character reference with storyboard scenes in general", -1)]
    [InlineData("“Compare the pinned character reference with storyboard scene 2” is an example", -1)]
    [InlineData("Compare the pinned character reference with storyboard scene 02", 0)]
    [InlineData("Compare the pinned character reference with storyboard scene 2 and render", 0)]
    [InlineData("Compare the pinned character reference with storyboard scene 2?", -1)]
    public void The_reference_route_is_explicit_and_remains_local(string text, int scene)
    {
        var route = StoryboardStillComparison.Parse(text);
        Assert.Equal(scene < 0 ? null : new StoryboardStillComparison.Selection(0, scene, true), route);
        Assert.Equal(scene < 0 ? null : Story, Parse(text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void Review_uses_the_active_saved_reference_and_exact_later_scene_never_an_inactive_or_ambiguous_pin()
    {
        var (chat, a, b) = RecordPair();
        var pin = chat.Messages[0];
        var active = pin.Attachments[0];
        var inactive = new ChatAttachment { FileName = "other.png", LocalPath = "other.png", SizeBytes = Png.Length };
        pin.Attachments.Insert(0, inactive);
        pin.CharacterReferenceDigests = [new string('b', 64), PinDigest];
        pin.CharacterReferenceIndex = 2;
        var selection = new StoryboardStillComparison.Selection(0, 2, true);
        var result = Assert.IsType<StoryboardStillComparison.Pair>(StoryboardStillComparison.Capture(chat, selection, Limit));
        Assert.True(result.First.IsReference);
        Assert.False(result.Second!.IsReference);
        Assert.Equal((2, active.Id, PinDigest), (result.First.Number, result.First.Id, result.First.Sha256));
        Assert.Equal((2, b.Id), (result.Second!.Number, result.Second!.Id));
        Assert.NotEqual(a.Id, result.Second!.Id);
        Assert.Null(StoryboardStillComparison.Capture(ConversationBranching.Duplicate(chat), selection, Limit));
        Assert.Null(StoryboardStillComparison.Capture(chat, new(0, 3, true), Limit));
        active.FileName = "new.png";
        Assert.NotEqual(result, StoryboardStillComparison.Capture(chat, selection, Limit));
        chat.Messages.Add(new ChatMessage { MessageId = pin.MessageId });
        Assert.Null(StoryboardStillComparison.Capture(chat, selection, Limit));
    }

    [Theory]
    [InlineData("image/jpeg", ".jpeg", "FFD8FFC0000B080004000301011100FFD9", 3, 4, true)]
    [InlineData("image/webp", ".webp", "524946461600000057454250565038580A00000000000000020000030000", 3, 4, true)]
    [InlineData("image/jpeg", ".webp", "FFD8FFC0000B080004000301011100FFD9", 3, 4, false)]
    [InlineData("image/webp", ".webp", "FFD8FFC0000B080004000301011100FFD9", 3, 4, false)]
    [InlineData("image/jpeg", ".jpeg", "FFD8FFC0000B08FFFF000301011100FFD9", 3, 65535, false)]
    public async Task Reference_review_checks_exact_local_bytes_and_format_bounds_before_decode(
        string mime, string extension, string hex, int width, int height, bool accept)
    {
        var root = Directory.CreateTempSubdirectory("parux-reference-compare-");
        try
        {
            string path = Path.Combine(root.FullName, Guid.NewGuid().ToString("N") + extension);
            byte[] original = Convert.FromHexString(hex);
            await File.WriteAllBytesAsync(path, original);
            var source = new StoryboardStillComparison.Source(1, "", "pin", "asset", "reference",
                path, null, original.Length, Digest(original), true, mime);
            byte[]? bytes = await StoryboardStillComparison.ReadVerifiedAsync(source, root.FullName, root.FullName, default);
            if (accept)
            {
                Assert.Equal(original, bytes);
                Assert.Equal((width, height), StoryboardStillComparison.ReadDimensions(source, bytes!));
            }
            else Assert.Null(bytes);
            Assert.Null(await StoryboardStillComparison.ReadVerifiedAsync(source with { IsReference = false }, root.FullName, root.FullName, default));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("Preview storyboard still 2!", 2)]
    [InlineData("Mostra l’anteprima dell’immagine della scena 1 dello storyboard", 1)]
    [InlineData("Mostra l'anteprima dell'immagine della scena 3 dello storyboard.", 3)]
    [InlineData("Preview storyboard still", 0)]
    [InlineData("Preview storyboard still 01", 0)]
    [InlineData("Preview storyboard still 13", 0)]
    [InlineData("Preview storyboard still 2 and publish", 0)]
    [InlineData("Preview storyboard still 2?", -1)]
    [InlineData("Preview storyboard stills in general", -1)]
    public void A_single_saved_still_request_is_explicit_and_never_ages_into_model_input(string text, int scene)
    {
        Assert.Equal(scene < 0 ? null : new StoryboardStillComparison.Selection(0, scene, PreviewOnly: true),
            StoryboardStillComparison.Parse(text));
        Assert.Equal(scene < 0 ? null : Story, Parse(text, RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void One_scene_needs_only_its_own_current_receipt_and_never_borrows_a_still()
    {
        var (chat, a, b) = RecordPair();
        var board = ReadStoryboard(chat)!;
        chat.Messages.Add(Row(chat, Edit, "Other scene running", board.ScopeId, board.Scenes[1].RevisionId));
        var selection = new StoryboardStillComparison.Selection(0, 1, PreviewOnly: true);
        var selected = Assert.IsType<StoryboardStillComparison.Pair>(StoryboardStillComparison.Capture(chat, selection, Limit));
        Assert.Equal(a.Id, selected.First.Id);
        Assert.NotEqual(b.Id, selected.First.Id);
        Assert.Null(selected.Second);
        Assert.Null(StoryboardStillComparison.Capture(ConversationBranching.Duplicate(chat), selection, Limit));
        Assert.Null(StoryboardStillComparison.Capture(chat, selection with { First = 2 }, Limit));
        Assert.Null(StoryboardStillComparison.Capture(chat, selection with { WithPinnedReference = true }, Limit));
        chat.Messages.Add(Row(chat, Edit, "Selected scene running", board.ScopeId, board.Scenes[0].RevisionId));
        Assert.Null(StoryboardStillComparison.Capture(chat, selection, Limit));
    }

    [Fact]
    public void Single_preview_uses_the_same_retired_visit_fence_without_decoding_a_second_image()
    {
        var view = ReadFile("Views", "ChatView.StoryboardStillComparison.cs");
        Assert.Contains("first is null || accepted.Second is null ? null", view);
        Assert.Contains("if (accepted.Second is { } recordedSecond && second is not null)", view);
        Assert.Contains("Chat_StoryboardStillPreview", view);
        Assert.Contains("if (OwnsUnchangedDraft())", view);
        Assert.DoesNotContain("SaveAsync", view);
    }

    [Fact]
    public void Edit_copy_selects_only_the_exact_current_preview_and_preserves_official_scene_receipts()
    {
        var (chat, a, b) = RecordPair();
        var preview = new StoryboardStillComparison.Selection(0, 1, PreviewOnly: true);
        var accepted = Assert.IsType<StoryboardStillComparison.Pair>(StoryboardStillComparison.Capture(chat, preview, Limit));
        Assert.Same(a, StoryboardStillComparison.MatchEditableStill(chat, preview, Limit, accepted));
        Assert.NotSame(b, StoryboardStillComparison.MatchEditableStill(chat, preview, Limit, accepted));
        Assert.Null(StoryboardStillComparison.MatchEditableStill(chat, Both, Limit, accepted));
        Assert.Null(StoryboardStillComparison.MatchEditableStill(chat, preview with { Second = 2 }, Limit, accepted));
        Assert.Null(StoryboardStillComparison.MatchEditableStill(chat, preview with { PreviewReference = true }, Limit, accepted));
        Assert.Null(StoryboardStillComparison.MatchEditableStill(ConversationBranching.Duplicate(chat), preview, Limit, accepted));
        chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Separate image copy",
            Attachments = [new ChatAttachment { LocalPath = "copy.png", MediaType = "image/png", SizeBytes = 1 }] });
        Assert.Same(a, StoryboardStillComparison.MatchEditableStill(chat, preview, Limit, accepted));
        string? scope = ReadStoryboard(chat)?.ScopeId;
        chat.Messages.Add(Row(chat, Edit, "New attempt", scope, accepted.First.Revision));
        Assert.Null(StoryboardStillComparison.MatchEditableStill(chat, preview, Limit, accepted));
    }

    [Fact]
    public void Scene_copy_transfers_the_frozen_bytes_only_after_closing_the_saved_preview()
    {
        string view = ReadFile("Views", "ChatView.StoryboardStillComparison.cs");
        int show = view.IndexOf("var action = await dialog.ShowAsync();", StringComparison.Ordinal);
        int close = view.IndexOf("dialog = null;", show, StringComparison.Ordinal);
        int recheck = view.IndexOf("await ReadEditCheckpointAsync(editCheckpoint.Identity)", close, StringComparison.Ordinal);
        int edit = view.IndexOf("new ExactStoryboardTransform(first, OwnsUnchangedDraft, token", recheck, StringComparison.Ordinal);
        Assert.True(show >= 0 && show < close && close < recheck && recheck < edit);
        Assert.Contains("selection.PreviewOnly && !selection.PreviewReference", view);
        string editor = ReadFile("Views", "ChatView.ImageRotation.cs");
        Assert.Contains("new MemoryStream(storyboard.Png, writable: false)", editor);
        Assert.Contains("await storyboard.Save(output.ToArray(), result.Width, result.Height, ct)", editor);
        string history = ReadFile("Services", "HistoryStore.cs");
        int start = history.IndexOf("internal static DateTime? SaveStoryboardStillCopy(", StringComparison.Ordinal);
        int end = history.IndexOf("internal sealed record TrackedStoryboardClipCommit", start, StringComparison.Ordinal);
        string commit = history[start..end];
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 1)", commit);
        Assert.Contains("localCheckpoint: true", commit);
        Assert.Contains("confirmExactWrite: Owns", commit);
        Assert.DoesNotContain("PushAsync", commit);
    }

    private static (Conversation, ChatAttachment A, ChatAttachment B) RecordPair()
    {
        var chat = new Conversation();
        var pin = Row(chat, Pin, "Pinned");
        pin.CharacterReferenceDigest = PinDigest;
        pin.Attachments.Add(new ChatAttachment { FileName = "pin.png", LocalPath = "pin.png", MediaType = "image/png", SizeBytes = Png.Length });
        chat.Messages.Add(pin);
        var start = Row(chat, StoryStart, "Storyboard");
        chat.Messages.Add(start);
        var a = Row(chat, StoryScene, "Pier | Blue scarf at dawn | Walk", start.MessageId);
        var b = Row(chat, StoryScene, "Boat | Blue scarf at dusk | Row", start.MessageId);
        chat.Messages.AddRange([a, b]);
        return (chat, RenderStill(a), RenderStill(b));

        ChatAttachment RenderStill(ChatMessage scene)
        {
            var job = Guid.NewGuid().ToString("N");
            var request = Row(chat, Edit, "Render still", start.MessageId, scene.MessageId);
            request.CharacterReferenceDigest = PinDigest;
            request.Attachments.Add(pin.Attachments[0]);
            var response = Row(chat, Render, "Saved still", start.MessageId, scene.MessageId);
            response.Role = "assistant";
            response.MediaJobId = job;
            response.MediaJobKind = "edit";
            response.MediaJobState = ChatMediaJobReconciler.Completed;
            response.CharacterReferenceDigest = Digest(Png);
            var asset = new ChatAttachment { FileName = "still.png", LocalPath = Guid.NewGuid().ToString("N") + ".png",
                MediaType = "image/png", SizeBytes = Png.Length, MediaJobId = job };
            response.Attachments.Add(asset);
            chat.Messages.AddRange([request, response]);
            return asset;
        }
    }
    private static ChatMessage Row(Conversation chat, string action, string content, string? scope = null, string? scene = null) =>
        new() { Role = "user", MessageId = Guid.NewGuid().ToString("N"), Content = content, CharacterReferenceAction = action,
            CharacterReferenceOwnerId = chat.Id, CharacterStoryScopeId = scope, CharacterStorySceneId = scene };

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string ReadFile(string folder, string name)
    {
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string file = Path.Combine(root.FullName, "src", "PaRuX.App", folder, name);
            if (File.Exists(file)) return File.ReadAllText(file);
        }
        throw new FileNotFoundException(name);
    }
}
