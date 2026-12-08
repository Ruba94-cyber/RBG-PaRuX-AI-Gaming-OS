using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatCharacterReferencePolicyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-character-");
    private static readonly byte[] ImageHeader = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];
    private const long Limit = 1024;

    [Theory]
    [InlineData("/character pin", RouteKind.ChatNormal, false, "pin", "")]
    [InlineData("/character clear", RouteKind.ChatNormal, true, "clear", "")]
    [InlineData("/character in space", RouteKind.ChatNormal, true, "edit", "in space")]
    [InlineData("Draw the same character in space", RouteKind.Image, false, "edit", "Draw the same character in space")]
    [InlineData("Disegna lo stesso personaggio", RouteKind.Image, true, "edit", "Disegna lo stesso personaggio")]
    [InlineData("Mettigli una giacca rossa", RouteKind.ChatNormal, true, "edit", "Mettigli una giacca rossa")]
    [InlineData("Mettigli una giacca rossa", RouteKind.ChatNormal, false, null, "Mettigli una giacca rossa")]
    [InlineData("A story about the same character", RouteKind.ChatNormal, true, null, "A story about the same character")]
    [InlineData("Draw a new character", RouteKind.Image, true, null, "Draw a new character")]
    [InlineData("/character video", RouteKind.ChatNormal, true, "video", "")]
    [InlineData("/character video walks away", RouteKind.ChatNormal, true, "video", "walks away")]
    [InlineData("Make a video of the same character", RouteKind.Video, false, "video", "Make a video of the same character")]
    [InlineData("Genera un video dello stesso personaggio", RouteKind.Video, true, "video", "Genera un video dello stesso personaggio")]
    [InlineData("Make a video of a new character", RouteKind.Video, true, null, "Make a video of a new character")]
    [InlineData("/characterization", RouteKind.ChatNormal, true, null, "/characterization")]
    public void Only_explicit_commands_and_narrow_character_edits_are_claimed(
        string text, RouteKind route, bool hasPin, string? action, string prompt) =>
        Assert.Equal((action, prompt), ChatCharacterReferencePolicy.Parse(text, route, hasPin));

    [Fact]
    public async Task Verified_pin_survives_same_chat_reopen_but_does_not_follow_a_branch_or_copy()
    {
        Conversation original = new();
        ChatAttachment image = CreateImage();
        string digest = await ChatCharacterReferencePolicy.CaptureDigestAsync(image, Limit, default);
        // A normal generated image can later be pinned in the viewer.
        original.Messages.Add(new ChatMessage { Role = "assistant", Attachments = [image] });
        ChatMessage pin = Action(original, "pin", image, digest);
        original.Messages.Add(pin);
        original.Messages.Add(Action(original, "render", CreateImage(), null, role: "assistant"));
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(original))!;

        var retained = ChatCharacterReferencePolicy.ChooseEditSource(reopened, null, Limit);
        Assert.Equal(image.Id, retained.Image?.Id);
        Assert.Equal(digest, retained.Digest);
        foreach (Conversation copy in new[] { ConversationBranching.Duplicate(original), ConversationBranching.BranchAt(original, 0)! })
        {
            Assert.Null(ChatCharacterReferencePolicy.ChooseEditSource(copy, null, Limit).Image);
            Assert.All(copy.Messages, message => Assert.Empty(message.Attachments));
            Assert.All(copy.Messages, message => Assert.Null(message.CharacterReferenceDigest));
            Assert.All(copy.Messages, message => Assert.False(ChatCharacterReferencePolicy.IsOwnedBy(copy, message)));
        }

        Assert.Null(ChatCharacterReferencePolicy.ChooseEditSource(new Conversation(), null, Limit).Image);
    }

    [Fact]
    public async Task Explicit_attachment_overrides_only_this_edit_and_invalid_input_does_not_fall_back()
    {
        Conversation original = new();
        ChatAttachment pinned = CreateImage();
        original.Messages.Add(Action(original, "pin", pinned,
            await ChatCharacterReferencePolicy.CaptureDigestAsync(pinned, Limit, default)));
        ChatAttachment own = CreateImage();
        var overridden = ChatCharacterReferencePolicy.ChooseEditSource(original, [own], Limit);
        Assert.Equal(own.Id, overridden.Image?.Id);
        Assert.NotSame(own, overridden.Image);
        Assert.Null(overridden.Digest);
        Assert.Equal(pinned.Id, ChatCharacterReferencePolicy.ChooseEditSource(original, null, Limit).Image?.Id);
        Assert.Null(ChatCharacterReferencePolicy.ChooseEditSource(original, [own, pinned], Limit).Image);
        Assert.Null(ChatCharacterReferencePolicy.ChooseEditSource(original, [own], limit: 1).Image);
        Assert.Null(ChatCharacterReferencePolicy.ChooseEditSource(original, [new ChatAttachment { MediaType = "text/plain" }], Limit).Image);
        original.Messages.Add(Action(original, "clear"));
        Assert.Null(ChatCharacterReferencePolicy.ChooseEditSource(original, null, Limit).Image);
    }

    [Fact]
    public async Task A_bound_reference_refuses_same_size_replacement_deleted_files_and_invalid_digest()
    {
        ChatAttachment image = CreateImage();
        string digest = await ChatCharacterReferencePolicy.CaptureDigestAsync(image, Limit, default);
        Assert.Equal(Convert.ToBase64String(ImageHeader), await ChatCharacterReferencePolicy.ReadSourceAsync(image, digest, Limit, default));
        Assert.True(ChatCharacterReferencePolicy.IsManagedSource(image, _root.FullName, _root.FullName));
        Assert.False(ChatCharacterReferencePolicy.IsManagedSource(image, Path.Combine(_root.FullName, "other"), Path.Combine(_root.FullName, "elsewhere")));
        await Assert.ThrowsAsync<IOException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(image, null, Limit, default));

        byte[] replacement = ImageHeader.ToArray();
        replacement[^1]++;
        File.WriteAllBytes(image.LocalPath, replacement);
        await Assert.ThrowsAsync<IOException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(image, digest, Limit, default));
        File.Delete(image.LocalPath);
        Assert.False(ChatCharacterReferencePolicy.IsManagedSource(image, _root.FullName, _root.FullName));
        await Assert.ThrowsAsync<FileNotFoundException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(image, digest, Limit, default));
    }

    [Fact]
    public void Private_character_turns_and_derived_outputs_are_not_sent_as_model_chat_context()
    {
        Conversation chat = new();
        ChatMessage plain = new() { Content = "ordinary text" };
        ChatMessage[] history = [plain, Action(chat, "pin", CreateImage()), Action(chat, "edit", CreateImage()),
            Action(chat, "render", CreateImage(), role: "assistant"), Action(chat, "notice", role: "assistant")];

        Assert.Same(plain, Assert.Single(DesktopChatWireHistory.Select(history, continueFinalMessage: false)));
        Assert.False(DesktopChatWireHistory.HasUsableContinuation(history));
    }

    [Fact]
    public async Task Failed_render_retry_keeps_exact_original_edit_prompt_and_digest_after_a_new_pin()
    {
        Conversation chat = new();
        ChatAttachment original = CreateImage();
        string originalDigest = await ChatCharacterReferencePolicy.CaptureDigestAsync(original, Limit, default);
        ChatMessage edit = Action(chat, "edit", original, originalDigest);
        edit.Content = "give her a red jacket";
        ChatMessage render = Action(chat, "render", role: "assistant");
        render.MediaJobKind = "edit";
        render.MediaJobState = ChatMediaJobReconciler.Failed;
        ChatAttachment later = CreateImage();
        chat.Messages.AddRange([edit, render, Action(chat, "pin", later,
            await ChatCharacterReferencePolicy.CaptureDigestAsync(later, Limit, default))]);

        var (plan, source, digest) = ChatCharacterReferencePolicy.PlanRenderRetry(chat, render, Limit);
        Assert.NotNull(plan);
        Assert.True(plan.RunEdit);
        Assert.False(plan.RunVideo);
        Assert.Equal("edit", plan.EditType);
        Assert.Equal(ChatCharacterReferencePolicy.RenderPrompt(edit.Content), plan.Prompt);
        Assert.Null(plan.SourceImagePath);
        Assert.Equal(original.Id, source?.Id);
        Assert.Equal(originalDigest, digest);
        Assert.Equal(later.Id, ChatCharacterReferencePolicy.ChooseEditSource(chat, null, Limit).Image?.Id);
        Assert.Equal(3, chat.Messages.Count);

        byte[] replacement = ImageHeader.ToArray();
        replacement[^1]++;
        File.WriteAllBytes(original.LocalPath, replacement);
        await Assert.ThrowsAsync<IOException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(source!, digest, Limit, default));

        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(new Conversation { Messages = [edit, render] }, render, Limit).Plan);
        chat.Messages.Insert(1, Action(chat, "pin", later));
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(chat, render, Limit).Plan);
        chat.Messages.RemoveAt(1);
        edit.Attachments.Clear();
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(chat, render, Limit).Plan);
    }

    [Fact]
    public void Fork_removes_private_job_id_and_independently_refuses_foreign_reconcile()
    {
        Conversation chat = new();
        ChatAttachment image = CreateImage();
        ChatMessage formerlyOrdinaryImage = new()
        {
            Role = "assistant", Attachments = [image], MediaJobId = "older-job",
            MediaJobKind = "image", MediaJobState = ChatMediaJobReconciler.Running
        };
        ChatMessage render = Action(chat, "render", role: "assistant");
        render.MediaJobId = "private-job";
        render.MediaJobKind = "edit";
        render.MediaJobState = ChatMediaJobReconciler.Running;
        render.MediaProgressPercent = 16;
        chat.Messages.AddRange([formerlyOrdinaryImage, Action(chat, "pin", image), Action(chat, "edit", image), render]);

        Assert.True(ChatMediaJobReconciler.NeedsReconcile(render));
        Assert.True(ChatCharacterReferencePolicy.CanRecoverMedia(chat, render));
        Conversation fork = ConversationBranching.Duplicate(chat);
        Assert.All(fork.Messages, clone =>
        {
            Assert.Null(clone.MediaJobId);
            Assert.Null(clone.MediaJobKind);
            Assert.Null(clone.MediaJobState);
            Assert.Equal(0, clone.MediaProgressPercent);
            Assert.False(ChatMediaJobReconciler.NeedsReconcile(clone));
        });
        ChatMessage importedForeignRender = ConversationBranching.CloneMessage(render);
        fork.Messages.Add(importedForeignRender);
        Assert.True(ChatMediaJobReconciler.NeedsReconcile(importedForeignRender));
        Assert.False(ChatCharacterReferencePolicy.CanRecoverMedia(fork, importedForeignRender));
        importedForeignRender.MediaJobState = ChatMediaJobReconciler.Failed;
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(fork, importedForeignRender, Limit).Plan);
    }

    [Fact]
    public async Task Character_video_accepts_only_a_witnessed_completed_still_for_the_current_pin()
    {
        Conversation chat = new();
        ChatAttachment pin = CreateImage();
        string pinDigest = await ChatCharacterReferencePolicy.CaptureDigestAsync(pin, Limit, default);
        ChatAttachment firstScene = CreateImage();
        string sceneDigest = await ChatCharacterReferencePolicy.CaptureDigestAsync(firstScene, Limit, default);
        chat.Messages.Add(Action(chat, "pin", pin, pinDigest));
        chat.Messages.Add(Action(chat, "edit", pin, pinDigest));
        chat.Messages.Add(CompletedStill(chat, firstScene, "one", sceneDigest));
        chat.Messages.Add(new ChatMessage { Role = "assistant", Attachments = [CreateImage()] });
        chat.Messages.Add(Action(chat, "edit", CreateImage(), new string('A', 64)));
        chat.Messages.Add(CompletedStill(chat, CreateImage(), "different-override", sceneDigest));

        var selected = ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit);
        Assert.Equal(firstScene.Id, selected.Still?.Id);
        Assert.Equal(sceneDigest, selected.Digest);
        Assert.Null(ChatCharacterReferencePolicy.ChooseVideoStill(ConversationBranching.Duplicate(chat), Limit).Still);

        chat.Messages.Add(Action(chat, "edit", pin, pinDigest));
        chat.Messages.Add(CompletedStill(chat, CreateImage(), "two", null)); // pre-feature or missing output evidence
        Assert.Null(ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit).Still);
        chat.Messages.RemoveRange(chat.Messages.Count - 2, 2);

        chat.Messages.Add(Action(chat, "pin", pin, pinDigest)); // new epoch even when the owner re-pins the same image
        Assert.Null(ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit).Still);
        chat.Messages.Add(Action(chat, "clear"));
        Assert.Null(ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit).Still);
    }

    [Fact]
    public async Task Video_retry_is_local_and_bound_to_the_original_still_not_a_later_scene()
    {
        Conversation chat = new();
        ChatAttachment still = CreateImage();
        string digest = await ChatCharacterReferencePolicy.CaptureDigestAsync(still, Limit, default);
        ChatMessage request = Action(chat, "video", still, digest);
        request.Content = "walk towards the station";
        ChatMessage reply = Action(chat, "video-render", role: "assistant");
        reply.MediaJobKind = "video";
        reply.MediaJobState = ChatMediaJobReconciler.Failed;
        reply.MediaJobId = "video-job";
        chat.Messages.AddRange([request, reply, Action(chat, "pin", CreateImage(), digest),
            CompletedStill(chat, CreateImage(), "later", digest)]);

        var retry = ChatCharacterReferencePolicy.PlanRenderRetry(chat, reply, Limit);
        Assert.NotNull(retry.Plan);
        Assert.True(retry.Plan.RunVideo);
        Assert.False(retry.Plan.RunImage);
        Assert.False(retry.Plan.RunEdit);
        Assert.Null(retry.Plan.SourceImagePath);
        Assert.Equal(ChatCharacterReferencePolicy.VideoPrompt(request.Content), retry.Plan.Prompt);
        Assert.Equal(still.Id, retry.Source?.Id);
        Assert.Equal(digest, retry.Digest);
        byte[] replacement = ImageHeader.ToArray();
        replacement[^1]++;
        File.WriteAllBytes(still.LocalPath, replacement);
        await Assert.ThrowsAsync<IOException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(retry.Source!, retry.Digest, Limit, default));

        Assert.Empty(DesktopChatWireHistory.Select(chat.Messages, continueFinalMessage: false));
        reply.MediaJobState = ChatMediaJobReconciler.Running;
        Conversation fork = ConversationBranching.Duplicate(chat);
        Assert.Null(fork.Messages[1].MediaJobId);
        Assert.Null(fork.Messages[1].MediaJobState);
        Assert.False(ChatCharacterReferencePolicy.CanRecoverMedia(fork, ConversationBranching.CloneMessage(reply)));
        request.Attachments[0].MediaType = "image/bmp";
        reply.MediaJobState = ChatMediaJobReconciler.Failed;
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(chat, reply, Limit).Plan);
    }

    private static ChatMessage CompletedStill(Conversation chat, ChatAttachment image, string jobId, string? digest)
    {
        ChatMessage render = Action(chat, "render", digest: digest, role: "assistant");
        ChatMediaJobReconciler.BeginStep(render, "edit", chainVideoPending: false);
        ChatMediaJobReconciler.SetJobId(render, jobId);
        ChatMediaJobReconciler.ApplyCompleted(render, image, jobId, "scene");
        return render;
    }

    private ChatAttachment CreateImage()
    {
        string path = Path.Combine(_root.FullName, Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(path, ImageHeader);
        return new ChatAttachment { LocalPath = path, FileName = "fixture.png", MediaType = "image/png", SizeBytes = ImageHeader.Length };
    }

    private static ChatMessage Action(Conversation chat, string action, ChatAttachment? image = null, string? digest = null, string role = "user") =>
        new() { Role = role, Content = "fixture", CharacterReferenceAction = action,
            CharacterReferenceOwnerId = chat.Id, CharacterReferenceDigest = digest,
            Attachments = image == null ? [] : [image] };

    public void Dispose() => _root.Delete(recursive: true);
}
