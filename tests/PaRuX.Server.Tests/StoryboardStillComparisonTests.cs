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
    [InlineData("Reuse the saved image from storyboard scene 1 in scene 2.", 1, 2)]
    [InlineData("Riusa l’immagine salvata della scena 1 nella scena 2 dello storyboard", 1, 2)]
    [InlineData("Reuse the saved image from storyboard scene 01 in scene 2", 0, 0)]
    [InlineData("Reuse the saved image from storyboard scene 1 in scene 1", 0, 0)]
    [InlineData("Reuse the saved image from storyboard scene 1 in scene 2 and animate", 0, 0)]
    [InlineData("Reuse the saved image from storyboard scene 1 in scene 2?", -1, -1)]
    public void Adoption_is_an_exact_local_visual_command_not_a_generation_request(string request, int from, int to)
    {
        Assert.Equal(from < 0 ? null : new StoryboardStillComparison.Selection(0, from, PreviewOnly: true, AdoptInto: to),
            StoryboardStillComparison.Parse(request));
        Assert.Equal(from < 0 ? null : Story, Parse(request, RouteKind.ChatNormal).Action);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("newer-source", false)]
    [InlineData("newer-target", false)]
    [InlineData("other-scope", false)]
    [InlineData("wrong-pin", false)]
    [InlineData("duplicate", false)]
    [InlineData("rewritten-digest", false)]
    [InlineData("fork", false)]
    [InlineData("incognito", false)]
    public void Only_the_direct_selected_source_can_condition_the_target_scene_after_review(string scenario, bool allowed)
    {
        var (owner, selection, reviewed, asset) = AdoptionFixture();
        Assert.Null(ChooseActiveStoryboardStill(owner, Limit, reviewed.Target.RevisionId, reviewed.Scope).Still);
        owner.Messages.Add(AdoptionMarker(reviewed));
        switch (scenario)
        {
            case "newer-source": owner.Messages.Add(Row(owner, Edit, "New attempt", reviewed.Scope, reviewed.Source.RevisionId)); break;
            case "newer-target": owner.Messages.Add(Row(owner, Edit, "New attempt", reviewed.Scope, reviewed.Target.RevisionId)); break;
            case "other-scope": owner.Messages[^1].CharacterStoryScopeId = Guid.NewGuid().ToString("N"); break;
            case "wrong-pin": owner.Messages[^1].CharacterStoryStillAdoptionPinId = Guid.NewGuid().ToString("N"); break;
            case "duplicate": owner.Messages.Add(AdoptionMarker(reviewed)); break;
            case "rewritten-digest": owner.Messages[^1].CharacterStoryStillReuseReceipt = reviewed.Anchor with { Sha256 = PinDigest }; break;
            case "fork": owner.ParentConversationId = Guid.NewGuid().ToString("N"); break;
            case "incognito": owner.IsIncognito = true; break;
        }
        var result = ChooseActiveStoryboardStill(owner, Limit, reviewed.Target.RevisionId, reviewed.Scope);
        if (allowed)
        {
            Assert.NotNull(result.Still);
            Assert.Equal((asset.Id, asset.LocalPath, asset.MediaJobId, asset.SizeBytes),
                (result.Still.Id, result.Still.LocalPath, result.Still.MediaJobId, result.Still.SizeBytes));
            Assert.Equal(reviewed.Anchor.Sha256, result.Digest);
            Assert.Null(StoryboardStillComparison.CaptureAdoption(owner, selection, Limit));
            Assert.Null(CaptureSceneStillAdoption(owner, 2, 1, Limit));
        }
        else Assert.Null(result.Still);
        if (!owner.IsIncognito) Assert.Equal(reviewed.Target, ReadStoryboard(owner)!.Scenes[1]);
    }

    [Theory]
    [InlineData("Preview adopted video start image for storyboard scene 2.", 2)]
    [InlineData("Mostra l’anteprima dell’immagine adottata per il video della scena 2 dello storyboard", 2)]
    [InlineData("Preview adopted video start image for storyboard scene 02", 0)]
    [InlineData("Preview adopted video start image for storyboard scene 2 and render", 0)]
    [InlineData("Preview adopted video start image for storyboard scene 2?", -1)]
    public void Adopted_start_preview_is_an_exact_local_read_not_a_prompt_or_render(string text, int scene)
    {
        Assert.Equal(scene < 0 ? null : new StoryboardStillComparison.Selection(0, scene, PreviewOnly: true, PreviewAdoptedStart: true),
            StoryboardStillComparison.Parse(text));
        Assert.Equal(scene < 0 ? null : Story, Parse(text, RouteKind.ChatNormal).Action);
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("newer-source", false)]
    [InlineData("newer-target", false)]
    [InlineData("replaced-link-row", false)]
    [InlineData("replaced-request-row", false)]
    [InlineData("revised-target-scene", false)]
    [InlineData("foreign-link", false)]
    [InlineData("replacement-pin", false)]
    [InlineData("fork", false)]
    [InlineData("incognito", false)]
    [InlineData("other-conversation", false)]
    public void Adopted_preview_requires_the_same_retained_destination_and_durable_source_witness(string change, bool allowed)
    {
        var (owner, _, exact, asset) = AdoptionFixture();
        var selection = new StoryboardStillComparison.Selection(0, 2, PreviewOnly: true, PreviewAdoptedStart: true);
        Assert.Null(StoryboardStillComparison.Capture(owner, selection, Limit)); // Source is not itself a link.
        owner.Messages.Add(AdoptionMarker(exact));
        var reviewed = StoryboardStillComparison.Capture(owner, selection, Limit);
        Assert.NotNull(reviewed);
        Assert.Equal(exact.Target.RevisionId, reviewed.First.Revision);
        Assert.Equal(asset.Id, reviewed.First.Id);
        Assert.Null(StoryboardStillComparison.MatchEditableStill(owner, selection, Limit, reviewed));
        Assert.Null(StoryboardStillComparison.Capture(owner, new(0, 2, PreviewOnly: true), Limit));
        Conversation saved = Roundtrip(owner);
        Assert.True(StoryboardStillComparison.MatchesSavedAdoptedStart(owner, saved, selection, Limit, reviewed));
        switch (change)
        {
            case "newer-source": saved.Messages.Add(Row(saved, Edit, "New attempt", exact.Scope, exact.Source.RevisionId)); break;
            case "newer-target": saved.Messages.Add(Row(saved, Edit, "New attempt", exact.Scope, exact.Target.RevisionId)); break;
            case "replaced-link-row": saved.Messages[^1].MessageId = Guid.NewGuid().ToString("N"); break;
            case "replaced-request-row":
                saved.Messages.Single(row => row.MessageId == reviewed.AdoptedStart!.RequestId).MessageId = Guid.NewGuid().ToString("N");
                break;
            case "revised-target-scene":
                saved.Messages.Add(Row(saved, StoryEdit, "Boat | New still | New movement", exact.Scope, exact.Target.Id));
                Assert.NotEqual(exact.Target.RevisionId, ReadStoryboard(saved)!.Scenes[1].RevisionId);
                break;
            case "foreign-link": saved.Messages[^1].CharacterReferenceOwnerId = Guid.NewGuid().ToString("N"); break;
            case "replacement-pin":
                var pin = Row(saved, Pin, "Replacement pin");
                pin.CharacterReferenceDigest = exact.PinDigest;
                pin.Attachments = [CurrentComicPin(saved)!.Attachments[0]];
                saved.Messages.Add(pin);
                break;
            case "fork": saved.ParentConversationId = Guid.NewGuid().ToString("N"); break;
            case "incognito": saved.IsIncognito = true; break;
            case "other-conversation": saved = new Conversation(); break;
        }
        Assert.Equal(allowed, StoryboardStillComparison.MatchesSavedAdoptedStart(owner, saved, selection, Limit, reviewed));
        Assert.Equal(allowed, StoryboardStillComparison.MatchesSavedAdoptedStart(saved, owner, selection, Limit, reviewed));
    }

    [Theory]
    [InlineData("valid", 1, true)]
    [InlineData("different-bytes", 1, false)]
    [InlineData("bad-crc-with-correct-digest", 1, false)]
    [InlineData("retired-before-open", 0, false)]
    [InlineData("retired-after-open", 1, false)]
    [InlineData("foreign-root", 0, false)]
    public async Task Adopted_preview_reads_only_one_held_exact_complete_local_png(string scenario, int expectedOpen, bool success)
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-adopted-preview-");
        try
        {
            var (owner, adoption, _, asset) = AdoptionFixture();
            asset.LocalPath = Path.Combine(root.FullName, Guid.NewGuid().ToString("N") + ".png");
            byte[] expected = RedPng.ToArray();
            if (scenario == "bad-crc-with-correct-digest") expected[^1] ^= 0x40;
            asset.SizeBytes = expected.Length;
            owner.Messages[^1].CharacterReferenceDigest = Digest(expected);
            byte[] written = expected.ToArray();
            if (scenario == "different-bytes") written[^1] ^= 0x40;
            await File.WriteAllBytesAsync(asset.LocalPath, written);
            var exact = StoryboardStillComparison.CaptureAdoption(owner, adoption, Limit);
            Assert.NotNull(exact);
            owner.Messages.Add(AdoptionMarker(exact));
            var selection = new StoryboardStillComparison.Selection(0, 2, PreviewOnly: true, PreviewAdoptedStart: true);
            var reviewed = StoryboardStillComparison.Capture(owner, selection, Limit);
            Assert.NotNull(reviewed);

            FileStream? stream = null;
            int opened = 0;
            bool owns = scenario != "retired-before-open";
            using (var held = await StoryboardStillComparison.ReadVerifiedAdoptedStartAsync(reviewed,
                scenario == "foreign-root" ? Path.Combine(root.FullName, "other") : root.FullName,
                () => owns, default, path =>
                {
                    Assert.Equal(asset.LocalPath, path);
                    opened++;
                    if (scenario == "retired-after-open") owns = false;
                    return stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                }))
            {
                Assert.Equal(expectedOpen, opened);
                Assert.Equal(success, held is not null);
                if (success)
                {
                    Assert.Equal(expected, held!.Bytes);
                    Assert.True(stream!.CanRead);
                }
            }
            if (stream is not null) Assert.False(stream.CanRead);
            Assert.Equal(written, await File.ReadAllBytesAsync(asset.LocalPath));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Adopted_start_previews_use_the_exact_saved_same_chat_read_and_have_no_edit_or_render_button()
    {
        string view = ReadFile("Views", "ChatView.StoryboardStillComparison.cs");
        int durable = view.IndexOf("!await MatchesSavedReferenceAsync()", StringComparison.Ordinal);
        int held = view.IndexOf("using var heldAdoptedStart", StringComparison.Ordinal);
        int paint = view.IndexOf("var action = await dialog.ShowAsync()", StringComparison.Ordinal);
        Assert.True(durable >= 0 && held > durable && paint > held);
        Assert.Contains("MatchesSavedAdoptedStart(owner, checkpoint.Conversation, selection, limit, accepted)", view);
        Assert.Contains("!selection.PreviewAdoptedStart && adoption is null", view[held..paint]);
        Assert.Contains("!await MatchesSavedReferenceAsync() || !Current()", view[held..paint]);
        Assert.Contains("or { PreviewAdoptedStart: true }", ReadFile("Services", "ChatSession.DictationAdmission.cs"));
    }

    [Fact]
    public void Actual_video_dispatch_requires_the_adopted_source_and_complete_PNG()
    {
        var (owner, _, reviewed, asset) = AdoptionFixture();
        owner.Messages.Add(AdoptionMarker(reviewed));
        var request = Row(owner, Video, reviewed.Target.Motion, reviewed.Scope, reviewed.Target.RevisionId);
        request.CharacterReferenceDigest = reviewed.Anchor.Sha256;
        request.Attachments.Add(asset);
        var reply = Row(owner, VideoRender, "Reviewed video", reviewed.Scope, reviewed.Target.RevisionId);
        reply.Role = "assistant";
        owner.Messages.AddRange([request, reply]);
        var board = ReadStoryboard(owner);
        var dispatch = CaptureStoryboardVideoDispatch(owner, board, request, reply, Limit);
        Assert.NotNull(dispatch);
        Assert.True(dispatch.RequiresCompletePng);
        Assert.Equal(asset.Id, dispatch.Source.Id);
        request.CharacterReferenceDigest = PinDigest;
        Assert.Null(CaptureStoryboardVideoDispatch(owner, board, request, reply, Limit));
    }

    [Fact]
    public void Adoption_review_has_default_cancel_and_checks_the_same_draft_saved_row_and_held_bytes_before_save()
    {
        string view = ReadFile("Views", "ChatView.StoryboardStillComparison.cs");
        int confirm = view.IndexOf("var action = await dialog.ShowAsync()", StringComparison.Ordinal);
        int refuse = view.IndexOf("action != ContentDialogResult.Primary || adoptCheckpoint is null || !OwnsUnchangedDraft()", confirm, StringComparison.Ordinal);
        int exact = view.IndexOf("ReadAdoptionCheckpointAsync(adoptCheckpoint.Identity)", refuse, StringComparison.Ordinal);
        int save = view.IndexOf("SaveReviewedStoryboardStillAdoptionAsync(owner, exact", exact, StringComparison.Ordinal);
        Assert.True(confirm >= 0 && refuse > confirm && exact > refuse && save > exact);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", view);
        string session = ReadFile("Services", "ChatSession.ImageCrop.cs");
        int held = session.IndexOf("OpenOrdinaryWindowsStageRead(shown.First.Path)", StringComparison.Ordinal);
        int matched = session.IndexOf("ReadVerifiedStreamAsync(shown.First, held, token)", held, StringComparison.Ordinal);
        int complete = session.IndexOf("LocalPngEnvelope.IsCompleteWithValidChecksums", matched, StringComparison.Ordinal);
        int durable = session.IndexOf("HistoryStore.SaveStoryboardStillAdoption", complete, StringComparison.Ordinal);
        Assert.True(held >= 0 && matched > held && complete > matched && durable > complete);
        Assert.Contains("requireNoStoryRenderResume: true", ReadFile("Services", "HistoryStore.cs"));
    }

    internal static (Conversation Owner, StoryboardStillComparison.Selection Selection, SceneStillAdoption Reviewed, ChatAttachment Asset)
        AdoptionFixture()
    {
        var (owner, asset, _) = RecordPair();
        owner.Messages.RemoveRange(owner.Messages.Count - 2, 2);
        owner.Messages[^2].Content = ReadStoryboard(owner)!.Scenes[0].Still;
        var selection = new StoryboardStillComparison.Selection(0, 1, PreviewOnly: true, AdoptInto: 2);
        var reviewed = StoryboardStillComparison.CaptureAdoption(owner, selection, Limit)!;
        Assert.NotNull(reviewed);
        return (owner, selection, reviewed, asset);
    }

    internal static ChatMessage AdoptionMarker(SceneStillAdoption reviewed) =>
        new() { Role = "assistant", MessageId = Guid.NewGuid().ToString("N"), Content = "Reviewed association",
            CharacterReferenceAction = StorySceneStillAdoption, CharacterReferenceOwnerId = reviewed.OwnerId,
            CharacterReferenceDigest = reviewed.PinDigest, CharacterReferenceIndex = reviewed.PinIndex,
            CharacterStoryScopeId = reviewed.Scope, CharacterStoryLifecycleParentId = reviewed.Activation ?? reviewed.Scope,
            CharacterStoryStillAdoptionPinId = reviewed.PinId, CharacterStorySceneId = reviewed.Target.RevisionId,
            CharacterStoryStillParentRevisionId = reviewed.Source.RevisionId, CharacterStoryStillReuseReceipt = reviewed.Anchor };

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
        int legacyGuard = view.IndexOf("if (OwnsUnchangedDraft())\n            {", show, StringComparison.Ordinal);
        Assert.True(legacyGuard > show);
        int clear = view.IndexOf("ChatDraftCoordinator.Current.ClearDraft(owner.Id);", legacyGuard, StringComparison.Ordinal);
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

    [Theory]
    [InlineData("Compare pinned character reference 2 with storyboard scene 1.", 2, 1)]
    [InlineData("Confronta il riferimento fissato 3 del personaggio con la scena 2 dello storyboard", 3, 2)]
    [InlineData("Compare pinned character reference 4 with storyboard scene 1", 0, 0)]
    [InlineData("Compare pinned character reference 02 with storyboard scene 1", 0, 0)]
    [InlineData("Compare pinned character reference 2 with storyboard scene 13", 0, 0)]
    [InlineData("Compare pinned character reference 2 with storyboard scene 01", 0, 0)]
    [InlineData("Compare pinned character reference 2 with storyboard scene 1 and render", 0, 0)]
    [InlineData("Compare pinned character reference 2 with storyboard scene 1?", -1, -1)]
    [InlineData("How to compare pinned character reference 2 with storyboard scene 1", -1, -1)]
    [InlineData("Compare the pinned character reference with storyboard scene 1", -1, 1)]
    public void Numbered_reference_comparison_uses_only_the_exact_local_form(string text, int slot, int scene)
    {
        var selection = StoryboardStillComparison.Parse(text);
        Assert.Equal(slot, selection?.ReferenceSlot ?? -1);
        Assert.Equal(scene, selection?.Second ?? -1);
    }

    [Fact]
    public async Task Numbered_reference_and_still_use_distinct_exact_saved_sources_without_repin_or_write()
    {
        using var sandbox = new DisposableComparisonDirectory();
        var (owner, render) = RecordNumberedPair(sandbox.Root);
        var selected = StoryboardStillComparison.Parse("Compare pinned character reference 2 with storyboard scene 1")!.Value;
        var pair = Assert.IsType<StoryboardStillComparison.Pair>(StoryboardStillComparison.Capture(owner, selected, Limit));
        var pin = owner.Messages[0];
        Assert.Equal(1, pin.CharacterReferenceIndex);
        Assert.Equal(pin.Attachments[1].Id, pair.First.Id);
        Assert.Equal(render.Attachments[0].Id, pair.Second!.Id);
        Assert.Equal(render.MessageId, pair.Second.RenderRowId);
        Assert.Equal(pin.Attachments[0].Id, StoryboardStillComparison.Capture(owner, new(0, 1, true), Limit)!.First.Id);

        var stored = Roundtrip(owner);
        Assert.True(StoryboardStillComparison.MatchesSavedNumberedComparison(owner, stored, selected, Limit, pair));
        Assert.False(StoryboardStillComparison.MatchesSavedNumberedComparison(owner, null, selected, Limit, pair));
        Assert.Null(StoryboardStillComparison.Capture(owner, selected with { ReferenceSlot = 3 }, Limit));
        Assert.Null(StoryboardStillComparison.Capture(ConversationBranching.Duplicate(owner), selected, Limit));
        stored.ParentConversationId = Guid.NewGuid().ToString("N");
        Assert.False(StoryboardStillComparison.MatchesSavedNumberedComparison(owner, stored, selected, Limit, pair));
        stored = Roundtrip(owner);
        stored.Messages[0].CharacterReferenceDigests![1] = PinDigest;
        Assert.False(StoryboardStillComparison.MatchesSavedNumberedComparison(owner, stored, selected, Limit, pair));
        stored = Roundtrip(owner);
        stored.Messages.Single(row => row.MessageId == render.MessageId).MessageId = Guid.NewGuid().ToString("N");
        Assert.False(StoryboardStillComparison.MatchesSavedNumberedComparison(owner, stored, selected, Limit, pair));
        stored = Roundtrip(owner);
        stored.Messages.Add(new ChatMessage { MediaJobId = render.MediaJobId });
        Assert.False(StoryboardStillComparison.MatchesSavedNumberedComparison(owner, stored, selected, Limit, pair));

        Assert.Equal(RedPng, await StoryboardStillComparison.ReadVerifiedAsync(pair.First, sandbox.Root, sandbox.Root, default));
        Assert.Equal(BluePng, await StoryboardStillComparison.ReadVerifiedAsync(pair.Second, sandbox.Root, sandbox.Root, default));
        await File.WriteAllBytesAsync(pair.First.Path, BluePng);
        Assert.Null(await StoryboardStillComparison.ReadVerifiedAsync(pair.First, sandbox.Root, sandbox.Root, default));
        Assert.Equal(1, pin.CharacterReferenceIndex);
        Assert.Equal(pair, StoryboardStillComparison.Capture(owner, selected, Limit));
    }

    [Fact]
    public void Numbered_review_rechecks_unchanged_durable_row_before_verification_and_before_display()
    {
        string view = ReadFile("Views", "ChatView.StoryboardStillComparison.cs");
        int durable = view.IndexOf("if (!await MatchesSavedReferenceAsync())", StringComparison.Ordinal);
        int read = view.IndexOf("ReadVerifiedAsync(accepted.First", StringComparison.Ordinal);
        int paint = view.IndexOf("var action = await dialog.ShowAsync()", StringComparison.Ordinal);
        Assert.True(durable >= 0 && read > durable && paint > read);
        Assert.Contains("MatchesSavedNumberedComparison(owner, checkpoint.Conversation, selection, limit, accepted)", view);
        Assert.Contains("savedIdentity != checkpoint.Identity", view);
        Assert.Contains("!await MatchesSavedReferenceAsync() || !Current()", view[read..paint]);
        Assert.Contains("selection.PreviewOnly && !selection.PreviewReference", view[read..paint]);
        Assert.Contains("or { ReferenceSlot: not null }", ReadFile("Services", "ChatSession.DictationAdmission.cs"));
    }

    internal static (Conversation Chat, ChatMessage StillRender) RecordNumberedPair(string root)
    {
        var (chat, _, _, render) = RecordVersions(root);
        var pin = chat.Messages[0];
        string referencePath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(referencePath, RedPng);
        File.WriteAllBytes(render.Attachments[0].LocalPath, BluePng);
        pin.Attachments.Add(new ChatAttachment { FileName = "second.png", LocalPath = referencePath, SizeBytes = RedPng.Length });
        pin.CharacterReferenceDigests = [PinDigest, Digest(RedPng)];
        pin.CharacterReferenceIndex = 1;
        return (chat, render);
    }

    private sealed class DisposableComparisonDirectory : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("px-numbered-compare-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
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

    [Theory]
    [InlineData("Compare current and previous image for storyboard scene 1", 1)]
    [InlineData("Confronta l’immagine attuale e precedente della scena 2 dello storyboard.", 2)]
    [InlineData("Confronta l'immagine attuale e precedente della scena 3 dello storyboard!", 3)]
    [InlineData("Compare current and previous image for storyboard scene", 0)]
    [InlineData("Compare current and previous image for storyboard scene 1 and render a new one", 0)]
    [InlineData("Compare current and previous image for storyboard scene 1\n", 0)]
    [InlineData("Compare current and previous image for storyboard scene 01", 0)]
    [InlineData("Compare current and previous image for storyboard scene 13", 0)]
    [InlineData("Compare current and previous image for storyboard scene 1?", -1)]
    public void Same_scene_comparison_is_an_exact_generalist_chat_command(string text, int scene)
    {
        Assert.Equal(scene < 0 ? null : new StoryboardStillComparison.Selection(0, scene, PreviousRevision: true),
            StoryboardStillComparison.Parse(text));
        Assert.Equal(scene < 0 ? null : Story, Parse(text, RouteKind.ChatNormal).Action);
    }

    private static readonly byte[] RedPng = Convert.FromHexString(
        "89504E470D0A1A0A0000000D4948445200000001000000010802000000907753DE0000000C49444154789C63F8CFC0000003010100C9FE92EF0000000049454E44AE426082");
    private static readonly byte[] BluePng = Convert.FromHexString(
        "89504E470D0A1A0A0000000D4948445200000001000000010802000000907753DE0000000C49444154789C636060F80F00010301000889C2EC0000000049454E44AE426082");
    private static readonly StoryboardStillComparison.Selection Versions = new(0, 1, PreviousRevision: true);

    [Fact]
    public void Same_scene_review_matches_both_exact_direct_saved_rows_by_value_without_adopting_either()
    {
        var story = RecordVersions("versions-fixture");
        var selected = Assert.IsType<StoryboardStillComparison.Pair>(StoryboardStillComparison.Capture(story.Chat, Versions, Limit));
        Assert.Equal(story.BeforeRender.MessageId, selected.First.RenderRowId);
        Assert.Equal(story.AfterRender.MessageId, selected.Second!.RenderRowId);
        Assert.Equal(story.Edit.MessageId, selected.Second.Revision);
        Assert.Equal((Digest(RedPng), Digest(BluePng)), (selected.First.Sha256, selected.Second.Sha256));
        Assert.Null(StoryboardStillComparison.MatchEditableStill(story.Chat, Versions, Limit, selected));
        var stored = Roundtrip(story.Chat);
        Assert.True(StoryboardStillComparison.MatchesSavedVersionComparison(story.Chat, stored, Versions, Limit, selected));
        Assert.False(StoryboardStillComparison.MatchesSavedVersionComparison(story.Chat, new Conversation(), Versions, Limit, selected));
        stored.Messages.Single(row => row.MessageId == story.BeforeRender.MessageId).Attachments[0].FileName = "changed.png";
        Assert.False(StoryboardStillComparison.MatchesSavedVersionComparison(story.Chat, stored, Versions, Limit, selected));
        foreach (var row in story.Chat.Messages) Assert.NotEqual("Save", row.CharacterReferenceAction);
    }

    [Theory]
    [InlineData("late-old")]
    [InlineData("unfinished")]
    [InlineData("missing-current")]
    [InlineData("pending-old")]
    [InlineData("duplicate-job")]
    [InlineData("duplicate-accepted-edit")]
    [InlineData("wrong-scope")]
    [InlineData("mismatched-prompt")]
    [InlineData("protected")]
    [InlineData("foreign")]
    [InlineData("private")]
    [InlineData("fork")]
    [InlineData("same-image")]
    [InlineData("motion-only")]
    [InlineData("new-pin")]
    public void No_comparison_uses_stale_ambiguous_other_scope_or_private_rows(string failure)
    {
        var story = RecordVersions("versions-fixture");
        var chat = story.Chat;
        Assert.NotNull(StoryboardStillComparison.Capture(chat, Versions, Limit));
        switch (failure)
        {
            case "unfinished":
                chat.Messages.Add(Row(chat, Edit, "New attempt", story.Edit.CharacterStoryScopeId, story.Edit.MessageId));
                break;
            case "late-old":
                chat.Messages.Add(Row(chat, Render, "Late old render", story.BeforeRender.CharacterStoryScopeId, story.BeforeRender.CharacterStorySceneId));
                break;
            case "missing-current": chat.Messages.RemoveAt(chat.Messages.Count - 1); break;
            case "pending-old":
                chat.Messages.Insert(chat.Messages.IndexOf(story.Edit), Row(chat, Edit, "Incomplete older attempt",
                    story.BeforeRender.CharacterStoryScopeId, story.BeforeRender.CharacterStorySceneId));
                break;
            case "duplicate-job":
                chat.Messages.Add(new ChatMessage { Role = "assistant", MediaJobId = story.BeforeRender.MediaJobId });
                break;
            case "duplicate-accepted-edit": chat.Messages.Add(new ChatMessage { MessageId = story.Edit.MessageId!.ToUpperInvariant() }); break;
            case "wrong-scope": story.AfterRender.CharacterStoryScopeId = Guid.NewGuid().ToString("N"); break;
            case "mismatched-prompt": chat.Messages[^2].Content = "Different prompt"; break;
            case "protected": story.AfterRender.SwitchedToUncensored = true; break;
            case "foreign": story.AfterRender.CharacterReferenceOwnerId = Guid.NewGuid().ToString("N"); break;
            case "private": chat.IsIncognito = true; break;
            case "fork": chat.ParentConversationId = Guid.NewGuid().ToString("N"); break;
            case "same-image": story.AfterRender.CharacterReferenceDigest = story.BeforeRender.CharacterReferenceDigest; break;
            case "motion-only": story.Edit.Content = "Pier | Red scarf at dawn | Keep walking"; break;
            case "new-pin":
                var anotherPin = Row(chat, Pin, "Replacement");
                anotherPin.CharacterReferenceDigest = PinDigest;
                anotherPin.Attachments = [chat.Messages[0].Attachments[0]];
                chat.Messages.Add(anotherPin);
                break;
        }
        Assert.Null(StoryboardStillComparison.Capture(chat, Versions, Limit));
    }

    [Theory]
    [InlineData("exact", 2)]
    [InlineData("retired-at-first-open", 1)]
    [InlineData("mutated-current", 2)]
    [InlineData("declared-bad-crc", 2)]
    [InlineData("outside-generated", 0)]
    public async Task Held_compare_reads_two_exact_generated_pngs_or_returns_no_partial_pair(string fixture, int openCount)
    {
        var root = Directory.CreateTempSubdirectory("parux-still-versions-");
        try
        {
            string generated = root.CreateSubdirectory("generated").FullName;
            var story = RecordVersions(generated);
            string prior = story.BeforeRender.Attachments[0].LocalPath;
            string current = story.AfterRender.Attachments[0].LocalPath;
            byte[] after = BluePng.ToArray();
            if (fixture is "mutated-current" or "declared-bad-crc") after[^1] ^= 1;
            if (fixture == "declared-bad-crc") story.AfterRender.CharacterReferenceDigest = Digest(after);
            if (fixture == "outside-generated")
            {
                current = Path.Combine(root.FullName, Path.GetFileName(current));
                story.AfterRender.Attachments[0].LocalPath = current;
            }
            await File.WriteAllBytesAsync(prior, RedPng);
            await File.WriteAllBytesAsync(current, after);
            var pair = Assert.IsType<StoryboardStillComparison.Pair>(StoryboardStillComparison.Capture(story.Chat, Versions, Limit));
            var files = new List<FileStream>();
            bool live = true;
            FileStream Open(string path)
            {
                var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                files.Add(file);
                if (fixture == "retired-at-first-open") live = false;
                return file;
            }
            using (var held = await StoryboardStillComparison.ReadVerifiedVersionsAsync(pair, generated, () => live, default, Open))
            {
                Assert.Equal(openCount, files.Count);
                if (fixture == "exact")
                {
                    Assert.NotNull(held);
                    Assert.Equal(RedPng, held.Previous);
                    Assert.Equal(BluePng, held.Current);
                    Assert.All(files, file => Assert.True(file.CanRead));
                }
                else Assert.Null(held);
            }
            Assert.All(files, file => Assert.False(file.CanRead));
            Assert.Equal(RedPng, await File.ReadAllBytesAsync(prior));
            Assert.Equal(after, await File.ReadAllBytesAsync(current));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Both_scene_versions_are_rechecked_before_display_without_a_save_or_render_action()
    {
        string view = ReadFile("Views", "ChatView.StoryboardStillComparison.cs");
        int durable = view.IndexOf("!await MatchesSavedReferenceAsync()", StringComparison.Ordinal);
        int held = view.IndexOf("using var heldVersions", StringComparison.Ordinal);
        int paint = view.IndexOf("var action = await dialog.ShowAsync()", StringComparison.Ordinal);
        Assert.True(durable >= 0 && held > durable && paint > held);
        Assert.Contains("MatchesSavedVersionComparison(owner, checkpoint.Conversation, selection, limit, accepted)", view);
        Assert.Contains("ReadVerifiedVersionsAsync(accepted, AppPaths.GeneratedImagesDir, Current, token)", view);
        Assert.Contains("selection.PreviousRevision ? heldVersions?.Previous", view[held..paint]);
        Assert.Contains("selection.PreviousRevision ? heldVersions?.Current", view[held..paint]);
        Assert.Contains("!await MatchesSavedReferenceAsync() || !Current()", view[held..paint]);
        Assert.Contains("selection.PreviewOnly && !selection.PreviewReference", view[held..paint]);
        Assert.Contains("selection.PreviewOnly && !selection.PreviewReference && !selection.PreviewAdoptedStart && adoption is null", view[held..paint]);
        Assert.Contains(": editCheckpoint is not null ? T(\"Edit image copy…\"", view[held..paint]);
        Assert.Contains("PrimaryButtonText = adoptCheckpoint is not null", view[held..paint]);
        Assert.Contains("or { PreviousRevision: true }", ReadFile("Services", "ChatSession.DictationAdmission.cs"));
    }

    private static Conversation Roundtrip(Conversation chat) =>
        System.Text.Json.JsonSerializer.Deserialize<Conversation>(System.Text.Json.JsonSerializer.Serialize(chat))!;

    internal static (Conversation Chat, ChatMessage BeforeRender, ChatMessage Edit, ChatMessage AfterRender) RecordVersions(string root)
    {
        var chat = new Conversation();
        var pin = Row(chat, Pin, "Pinned");
        pin.CharacterReferenceDigest = PinDigest;
        pin.Attachments = [new ChatAttachment { FileName = "pin.png", LocalPath = "pin.png", MediaType = "image/png", SizeBytes = RedPng.Length }];
        var start = Row(chat, StoryStart, "Storyboard");
        var scene = Row(chat, StoryScene, "Pier | Red scarf at dawn | Walk", start.MessageId);
        chat.Messages.AddRange([pin, start, scene]);
        var old = RenderVersion(RedPng, scene.MessageId!, "Red scarf at dawn");
        var edit = Row(chat, StoryEdit, "Pier | Blue scarf at dusk | Stand", start.MessageId, scene.MessageId);
        chat.Messages.Add(edit);
        var current = RenderVersion(BluePng, edit.MessageId!, "Blue scarf at dusk");
        return (chat, old, edit, current);

        ChatMessage RenderVersion(byte[] bytes, string revision, string prompt)
        {
            var request = Row(chat, Edit, prompt, start.MessageId, revision);
            request.CharacterReferenceDigest = PinDigest;
            request.Attachments = [pin.Attachments[0]];
            var render = Row(chat, Render, "Saved still", start.MessageId, revision);
            render.Role = "assistant";
            render.MediaJobId = Guid.NewGuid().ToString("N");
            render.MediaJobKind = "edit";
            render.MediaJobState = ChatMediaJobReconciler.Completed;
            render.CharacterReferenceDigest = Digest(bytes);
            render.Attachments = [new ChatAttachment
            {
                LocalPath = Path.Combine(root, Guid.NewGuid().ToString("N") + ".png"),
                FileName = "still.png", MediaType = "image/png", SizeBytes = bytes.Length, MediaJobId = render.MediaJobId
            }];
            chat.Messages.AddRange([request, render]);
            return render;
        }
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
