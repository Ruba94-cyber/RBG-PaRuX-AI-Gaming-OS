using PaRuX.Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatPinnedReferenceVideoTests : IDisposable
{
    internal static readonly byte[] NeutralLandscape = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAoAAAAFgAQAAAAADGvWRAAAAMklEQVR42u3BMQEAAADCoPVPbQwfoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOBvb2AAAdIANWAAAAAASUVORK5CYII=");
    private static readonly byte[] OtherNeutralLandscape = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAoAAAAFoAQAAAADvSXf8AAAAMklEQVR42u3BAQ0AAADCoPdP7ewBFAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA3cegAATDOVLsAAAAASUVORK5CYII=");
    private readonly string _directory = Directory.CreateTempSubdirectory("pinned-video-").FullName;

    [Theory]
    [InlineData("Animate the pinned character reference: Slow pan left.", "Slow pan left.")]
    [InlineData("Anima il riferimento fissato del personaggio: La camera scorre a sinistra.", "La camera scorre a sinistra.")]
    [InlineData("Animate the pinned character reference", "")]
    [InlineData("Anima il riferimento fissato del personaggio: ", "")]
    [InlineData("Animate the pinned character reference: one\ntwo", "")]
    public void Explicit_pin_animation_never_falls_through_to_an_ordinary_video(string text, string expected) =>
        Assert.Equal(("animate-pinned-reference", expected),
            ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: false));

    [Theory]
    [InlineData("Animate the pinned character reference slow pan left")]
    [InlineData("Anima il riferimento fissato del personaggio con una panoramica")]
    [InlineData("Animate the pinned character reference; dolly left")]
    [InlineData("Anima il riferimento fissato del personaggio： carrellata")]
    [InlineData("Animate the pinned character reference:\r\nSlow pan left")]
    [InlineData("Anima il riferimento fissato del personaggio:\u2028Carrellata")]
    [InlineData("Anima il riferimento fissato del personaggio: prima\u2029dopo")]
    public void Malformed_explicit_pin_animation_is_consumed_without_a_motion_prompt(string text)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            Assert.Equal((ChatCharacterReferencePolicy.AnimatePinnedReference, string.Empty),
                ChatCharacterReferencePolicy.Parse(text, RouterService.Classify(text), hasPin));
            Assert.Equal((ChatCharacterReferencePolicy.AnimatePinnedReference, string.Empty),
                ChatCharacterReferencePolicy.Parse(text, RouteKind.Video, hasPin));
        }
    }

    [Theory]
    [InlineData("Animate the pinned character references for the labels")]
    [InlineData("Anima il riferimento fissato del personaggioscopio")]
    [InlineData("“Animate the pinned character reference” is a command example")]
    public void Pin_animation_does_not_consume_partial_words_or_quoted_examples(string text) =>
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true).Action);

    [Fact]
    public void Talking_about_a_pin_is_not_permission_to_use_it()
    {
        Assert.Null(ChatCharacterReferencePolicy.Parse("How do I animate the pinned character reference?", RouteKind.ChatNormal, true).Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse("Try: Animate the pinned character reference: dolly left", RouteKind.ChatNormal, true).Action);
        Assert.Equal(ChatCharacterReferencePolicy.Video, ChatCharacterReferencePolicy.Parse("/character video dolly left", RouteKind.Video, true).Action);
    }

    [Fact]
    public async Task Reopened_chat_uses_only_the_chosen_pin_and_reads_its_exact_local_png_bytes()
    {
        var (owner, _, _, _) = Build();
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        var chosen = Assert.IsType<ChatCharacterReferencePolicy.PinnedVideoReference>(
            ChatCharacterReferencePolicy.ChoosePinnedVideoReference(reopened, 1024));
        Assert.Equal(2, chosen.Pin.CharacterReferenceIndex);
        Assert.Equal(reopened.Messages[0].Attachments[1].Id, chosen.Image.Id);
        Assert.NotEqual(reopened.Messages[0].Attachments[0].Id, chosen.Image.Id);
        Assert.True(ChatCharacterReferencePolicy.IsManagedSource(chosen.Image, _directory, _directory));
        Assert.True(ChatCharacterReferencePolicy.MatchesPinnedVideoRequest(reopened, reopened.Messages[1], 1024));
        Assert.True(ChatCharacterReferencePolicy.VideoReplyKeepsPinnedReference(reopened, reopened.Messages[2], 1024));
        Assert.Equal(Convert.ToBase64String(NeutralLandscape), await ChatCharacterReferencePolicy.ReadSourceAsync(
            chosen.Image, chosen.Digest, 1024, default));

        byte[] replacement = NeutralLandscape.ToArray();
        replacement[^1] ^= 1;
        await File.WriteAllBytesAsync(chosen.Image.LocalPath, replacement);
        await Assert.ThrowsAsync<IOException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(chosen.Image, chosen.Digest, 1024, default));
    }

    [Theory]
    [InlineData("repin-same-file")]
    [InlineData("clear")]
    [InlineData("different-selected-reference")]
    [InlineData("image-id")]
    [InlineData("image-path-same-bytes")]
    [InlineData("image-type")]
    [InlineData("source-length")]
    [InlineData("missing-binding")]
    [InlineData("duplicate-pin-id")]
    [InlineData("other-owner")]
    [InlineData("story-scope")]
    [InlineData("incognito")]
    public void Stale_or_ambiguous_pin_admission_refuses_instead_of_using_another_source(string change)
    {
        var (owner, pin, request, reply) = Build();
        switch (change)
        {
            case "repin-same-file":
                var repin = ConversationBranching.CloneMessage(pin);
                repin.MessageId = Id();
                owner.Messages.Add(repin);
                break;
            case "clear": owner.Messages.Add(new() { Role = "user", CharacterReferenceAction = "clear", CharacterReferenceOwnerId = owner.Id }); break;
            case "different-selected-reference":
                pin.CharacterReferenceIndex = 1;
                pin.CharacterReferenceDigest = pin.CharacterReferenceDigests![0];
                break;
            case "image-id": request.Attachments[0].Id = Id(); break;
            case "image-path-same-bytes": request.Attachments[0].LocalPath = Save(NeutralLandscape).LocalPath; break;
            case "image-type": request.Attachments[0].MediaType = "image/bmp"; break;
            case "source-length": request.Attachments[0].SizeBytes++; break;
            case "missing-binding": request.CharacterStoryLifecycleParentId = null; break;
            case "duplicate-pin-id": owner.Messages.Add(new() { MessageId = pin.MessageId }); break;
            case "other-owner": request.CharacterReferenceOwnerId = Id(); break;
            case "story-scope": request.CharacterStoryScopeId = Id(); break;
            case "incognito": owner.IsIncognito = true; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        Assert.False(ChatCharacterReferencePolicy.MatchesPinnedVideoRequest(owner, request, 1024));
        Assert.False(ChatCharacterReferencePolicy.VideoReplyKeepsPinnedReference(owner, reply, 1024));
        Assert.False(ChatCharacterReferencePolicy.CanRecoverMedia(owner, reply));
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(owner, reply, 1024).Plan);
    }

    [Fact]
    public void Forks_and_imported_rows_never_inherit_the_pin_or_its_video_retry()
    {
        var (owner, _, request, reply) = Build();
        var copy = ConversationBranching.Duplicate(owner);
        Assert.Null(ChatCharacterReferencePolicy.ChoosePinnedVideoReference(copy, 1024));
        Assert.All(copy.Messages, m => Assert.Empty(m.Attachments));
        Assert.False(ChatCharacterReferencePolicy.CanRecoverMedia(copy, copy.Messages[^1]));
        Assert.False(ChatCharacterReferencePolicy.MatchesPinnedVideoRequest(copy, request, 1024));
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(copy, reply, 1024).Plan);
    }

    [Fact]
    public void Known_failure_can_retry_only_while_the_exact_pin_remains_current_but_restart_uncertainty_never_retries()
    {
        var (owner, _, _, reply) = Build();
        var planned = ChatCharacterReferencePolicy.PlanRenderRetry(owner, reply, 1024);
        Assert.True(planned.Plan?.RunVideo);
        Assert.Contains("starting frame", planned.Plan!.Prompt, StringComparison.Ordinal);
        reply.MediaProgressStage = ChatCharacterReferencePolicy.UnconfirmedPinnedVideoStage;
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(owner, reply, 1024).Plan);
    }

    [Fact]
    public void Coordinated_pin_and_request_mutation_cannot_revalidate_existing_dispatch_snapshot()
    {
        var (owner, pin, request, reply) = Build();
        var original = Assert.IsType<ChatCharacterReferencePolicy.PinnedVideoSnapshot>(
            ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, 1024));
        string previousPath = original.SourcePath;
        string replacementPath = Save(NeutralLandscape).LocalPath;
        pin.Attachments[1].LocalPath = replacementPath;
        request.Attachments[0].LocalPath = replacementPath;
        Assert.True(ChatCharacterReferencePolicy.VideoReplyKeepsPinnedReference(owner, reply, 1024));
        Assert.NotEqual(original, ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, 1024));
        Assert.Equal(previousPath, original.CopySource().LocalPath);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("legacy")]
    [InlineData("different-prompt")]
    [InlineData("wrong-request")]
    [InlineData("wrong-reply")]
    [InlineData("wrong-pin")]
    [InlineData("wrong-source")]
    [InlineData("changed-saved-chat")]
    [InlineData("ambiguous-request")]
    [InlineData("different-version")]
    [InlineData("invalid-width")]
    [InlineData("invalid-duration")]
    [InlineData("invalid-fps")]
    [InlineData("invalid-steps")]
    public void Pinned_video_bindings_survive_only_the_exact_saved_request(string scenario)
    {
        var (owner, _, request, reply) = Build();
        request.MessageId = Id();
        reply.MessageId = Id();
        var selected = ChatCharacterReferencePolicy.CapturePinnedVideo(owner, reply, 1024)!;
        var issued = new MediaJobRequest
        {
            Type = "video", Prompt = ChatCharacterReferencePolicy.VideoPrompt(request.Content),
            Width = 832, Height = 480, DurationSeconds = 4.5, Fps = 16, Steps = 22, Seed = -1
        };
        var receipt = Assert.IsType<PinnedVideoGenerationRequest>(
            ChatCharacterReferencePolicy.CapturePinnedVideoGeneration(selected, issued));
        reply.PinnedVideoGeneration = scenario switch
        {
            "legacy" => null,
            "wrong-request" => receipt with { RequestId = Id() },
            "wrong-reply" => receipt with { ReplyId = Id() },
            "wrong-pin" => receipt with { PinId = Id() },
            "wrong-source" => receipt with { SourceSha256 = new string('a', 64) },
            "changed-saved-chat" => receipt with { ChatId = Id() },
            "different-version" => receipt with { Version = 2 },
            "invalid-width" => receipt with { Width = 831 },
            "invalid-duration" => receipt with { DurationSeconds = -1 },
            "invalid-fps" => receipt with { Fps = 0 },
            "invalid-steps" => receipt with { Steps = 61 },
            _ => receipt
        };
        if (scenario == "different-prompt") request.Content += " Another shot.";
        if (scenario == "ambiguous-request") owner.Messages.Insert(0, new ChatMessage { MessageId = request.MessageId });

        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        var snapshot = ChatCharacterReferencePolicy.CapturePinnedVideo(reopened, reopened.Messages[^1], 1024)!;
        Assert.NotNull(snapshot);
        PinnedVideoGenerationRequest? stored = ChatCharacterReferencePolicy.ReadPinnedVideoGeneration(snapshot);
        Assert.Equal(scenario == "exact" ? receipt : null, stored);
        if (stored is not null)
        {
            issued.Width = 1600;
            issued.Height = 900;
            issued.DurationSeconds = 8;
            Assert.Equal(832, stored.Width);
            Assert.Equal(480, stored.Height);
            Assert.Equal(4.5, stored.DurationSeconds);
            Assert.Equal(16, stored.Fps);
            Assert.Equal(22, stored.Steps);
        }
    }

    [Fact]
    public void Production_uses_the_authoritative_local_queue_and_does_not_adopt_unverified_restart_output()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string chat = File.ReadAllText(Path.Combine(root.FullName, relative));
        string recovery = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.MediaRecovery.cs"));
        string client = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/MediaJobClient.cs"));
        Assert.Contains("storyLifecycleParentId: pinId", chat);
        Assert.Contains("reply.CharacterStoryLifecycleParentId = turnUser?.CharacterStoryLifecycleParentId;", chat);
        Assert.Contains("SourceImageBase64 = videoSourceBase64", chat);
        Assert.Matches(
            @"pinsVideo \? RequireCurrentPinnedVideo : explicitVideoImage \? RequireExplicitVideoScope\s+: requiresStoryboardTail \? RequireReviewedStoryDeliveryCore : null,",
            chat);
        Assert.Contains("SaveMediaAsset(video, true, reply, RequireCurrentPinnedVideo)", chat);
        int reviewedDelivery = chat.IndexOf("void RequireReviewedStoryDeliveryCore()", StringComparison.Ordinal);
        int dispatch = chat.IndexOf("firstPinnedVideoAttempt: pinsVideo", reviewedDelivery, StringComparison.Ordinal);
        Assert.True(reviewedDelivery >= 0 && dispatch > reviewedDelivery);
        Assert.Contains("RequireTrackedStoryboardDispatch();", chat[reviewedDelivery..dispatch]);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() != storyDeliveryCore", chat[reviewedDelivery..dispatch]);
        Assert.Contains("firstPinnedVideoAttempt: pinsVideo", chat);
        Assert.Contains("saved = HistoryStore.Save(owner, localCheckpoint: true);", recovery);
        Assert.Contains("verifyBeforeCreate: verifyCreate", recovery);
        Assert.Contains("if (pinsVideo && reviewedVideo is null)", recovery);
        Assert.Contains("Width = reviewedVideo?.Width ?? settings.GeneratedVideoWidth", recovery);
        Assert.Contains("Steps = reviewedVideo?.Steps ?? settings.GeneratedVideoSteps", recovery);
        Assert.Contains("FileMode.CreateNew", recovery);
        Assert.Contains("File.Delete(published ? path : partial);", recovery);
        Assert.Contains("UnconfirmedPinnedVideoStage", recovery);
        int create = client.IndexOf("verifyBeforeCreate?.Invoke();", StringComparison.Ordinal);
        int send = client.IndexOf("await transport.SendAsync(create, completion, createToken)", StringComparison.Ordinal);
        Assert.True(create >= 0 && send > create);
        Assert.Contains("ct.ThrowIfCancellationRequested();", client[create..send]);
        Assert.DoesNotContain("await ", client[create..send]);
    }

    internal (Conversation Owner, ChatMessage Pin, ChatMessage Request, ChatMessage Reply) Build()
    {
        var owner = new Conversation();
        var first = Save(OtherNeutralLandscape);
        var chosen = Save(NeutralLandscape);
        string digest = Digest(NeutralLandscape);
        var pin = new ChatMessage
        {
            MessageId = Id(), Role = "user", CharacterReferenceAction = "pin", CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceDigest = digest, CharacterReferenceDigests = [Digest(OtherNeutralLandscape), digest],
            CharacterReferenceIndex = 2, Attachments = [first, chosen]
        };
        var request = new ChatMessage
        {
            Role = "user", CharacterReferenceAction = "video", CharacterReferenceOwnerId = owner.Id,
            Content = "Slow pan left.", Attachments = [ConversationBranching.CloneMessage(pin).Attachments[1]],
            CharacterReferenceDigest = digest, CharacterStoryLifecycleParentId = pin.MessageId
        };
        var reply = new ChatMessage
        {
            Role = "assistant", CharacterReferenceAction = "video-render", CharacterReferenceOwnerId = owner.Id,
            CharacterStoryLifecycleParentId = pin.MessageId, MediaJobKind = "video", MediaJobState = ChatMediaJobReconciler.Failed
        };
        owner.Messages.AddRange([pin, request, reply]);
        return (owner, pin, request, reply);
    }

    private ChatAttachment Save(byte[] bytes)
    {
        string path = Path.Combine(_directory, Id() + ".png");
        File.WriteAllBytes(path, bytes);
        return new() { LocalPath = path, MediaType = "image/png", SizeBytes = bytes.Length };
    }

    private static string Id() => Guid.NewGuid().ToString("N");
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
