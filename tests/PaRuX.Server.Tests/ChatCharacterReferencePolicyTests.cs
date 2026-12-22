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

    [Theory]
    [InlineData("Use attachments 1 and 3 as the character references.", "pin-set", "1 and 3")]
    [InlineData("Usa gli allegati 3, 1 e 2 come riferimenti del personaggio", "pin-set", "3, 1 e 2")]
    [InlineData("/character references 2,1", "pin-set", "2,1")]
    [InlineData("Use character reference 2.", "use-set-reference", "2")]
    [InlineData("Usa il riferimento 3 del personaggio", "use-set-reference", "3")]
    public void Reference_set_commands_stay_local(string input, string action, string prompt) =>
        Assert.Equal((action, prompt), ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal));

    [Theory]
    [InlineData("1,1")]
    [InlineData("1,,3")]
    [InlineData("1,2")]
    [InlineData("1,4")]
    [InlineData("1,2,3,4")]
    public void A_reference_set_does_not_replace_invalid_numbers_or_non_image_attachments(string values)
    {
        ChatAttachment one = CreateImage();
        ChatAttachment nonImage = CreateImage();
        nonImage.MediaType = "text/plain";
        ChatAttachment three = CreateImage();
        Assert.Null(ChatCharacterReferencePolicy.SelectPinImages(values, [one, nonImage, three], Limit));
        var selected = ChatCharacterReferencePolicy.SelectPinImages("3 e 1", [one, nonImage, three], Limit)!;
        Assert.Equal(new[] { three.Id, one.Id }, selected.Select(item => item.Id));
    }

    [Fact]
    public async Task A_reference_set_survives_only_its_chat_and_uses_one_exact_active_image()
    {
        Conversation original = new();
        ChatAttachment first = CreateImage();
        ChatAttachment second = CreateImage();
        byte[] otherView = ImageHeader.ToArray();
        otherView[^1]++;
        File.WriteAllBytes(second.LocalPath, otherView);
        string firstDigest = await ChatCharacterReferencePolicy.CaptureDigestAsync(first, Limit, default);
        string secondDigest = await ChatCharacterReferencePolicy.CaptureDigestAsync(second, Limit, default);
        original.Messages.Add(new ChatMessage { Role = "assistant", Attachments = [first, second] });
        ChatMessage pin = Action(original, ChatCharacterReferencePolicy.Pin, digest: secondDigest);
        pin.Attachments = [first, second];
        pin.CharacterReferenceDigests = [firstDigest, secondDigest];
        pin.CharacterReferenceIndex = 2;
        original.Messages.Add(pin);

        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(original))!;
        var stored = ChatCharacterReferencePolicy.CurrentReferenceSet(reopened)!;
        Assert.True(ChatCharacterReferencePolicy.MaySwitchReferenceSet(reopened, stored));
        var choice = ChatCharacterReferencePolicy.ChooseEditSource(reopened, null, Limit);
        Assert.Equal(second.Id, choice.Image?.Id);
        Assert.Equal(secondDigest, choice.Digest);
        var alternate = ChatCharacterReferencePolicy.SelectStoredReference(stored, "1", Limit);
        Assert.Equal(first.Id, alternate.Image?.Id);
        Assert.Equal(firstDigest, alternate.Digest);
        Assert.Equal(1, alternate.Index);
        Assert.Null(ChatCharacterReferencePolicy.SelectStoredReference(stored, "4", Limit).Image);

        foreach (var fork in new[] { ConversationBranching.Duplicate(original), ConversationBranching.BranchAt(original, 1)! })
        {
            Assert.Null(ChatCharacterReferencePolicy.CurrentReferenceSet(fork));
            Assert.All(fork.Messages, item =>
            {
                Assert.Empty(item.Attachments);
                Assert.Null(item.CharacterReferenceDigests);
                Assert.Null(item.CharacterReferenceIndex);
            });
        }
        Assert.DoesNotContain(pin, DesktopChatWireHistory.Select(original.Messages, continueFinalMessage: false));
        AddStoryRecord(reopened, ChatCharacterReferencePolicy.StoryStart, "Protected storyboard");
        Assert.False(ChatCharacterReferencePolicy.MaySwitchReferenceSet(reopened, stored));
        otherView[^1]++;
        File.WriteAllBytes(second.LocalPath, otherView);
        await Assert.ThrowsAsync<IOException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(choice.Image!, choice.Digest, Limit, default));

        reopened.Messages.Add(Action(reopened, ChatCharacterReferencePolicy.Clear));
        Assert.Null(ChatCharacterReferencePolicy.CurrentReferenceSet(reopened));
        Assert.Null(ChatCharacterReferencePolicy.ChooseEditSource(reopened, null, Limit).Image);
    }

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

    [Theory]
    [InlineData(null)]
    [InlineData(ChatMediaJobReconciler.Running)]
    [InlineData(ChatMediaJobReconciler.Failed)]
    [InlineData(ChatMediaJobReconciler.Cancelled)]
    [InlineData(ChatMediaJobReconciler.Completed)]
    public void Latest_matching_character_request_is_authoritative_for_chat_and_its_explicit_scene(string? state)
    {
        var chat = new Conversation();
        const string Scene = "scene-revision";
        string pinDigest = new('A', 64), outputDigest = new('B', 64);
        ChatAttachment pin = Image("pin"), older = Image("older"), latest = Image("latest");
        chat.Messages.Add(Action(chat, "pin", pin, pinDigest));
        AddRequest(chat, pinDigest);
        var previous = CompletedStill(chat, older, "old-job", outputDigest);
        previous.CharacterStorySceneId = Scene;
        chat.Messages.Add(previous);

        AddRequest(chat, new string('C', 64)); // A different reference override.
        AddRequest(new Conversation(), pinDigest); // Foreign ownership, even with the same pin digest.
        Assert.Equal(older.Id, ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit).Still?.Id);
        Assert.Equal(older.Id, ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, Scene).Still?.Id);

        AddRequest(chat, pinDigest);
        if (state != null)
        {
            var reply = CompletedStill(chat, latest, "new-job", outputDigest);
            reply.CharacterStorySceneId = Scene;
            reply.MediaJobState = state;
            chat.Messages.Add(reply);
        }
        foreach (var scene in new string?[] { null, Scene })
        {
            var selected = ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, scene);
            Assert.Equal(state == ChatMediaJobReconciler.Completed ? latest.Id : null, selected.Still?.Id);
            Assert.Equal(state == ChatMediaJobReconciler.Completed ? outputDigest : null, selected.Digest);
        }

        void AddRequest(Conversation owner, string digest)
        {
            var request = Action(owner, "edit", pin, digest);
            request.CharacterStorySceneId = Scene;
            chat.Messages.Add(request);
        }

        static ChatAttachment Image(string id) =>
            new() { Id = id, LocalPath = id + ".png", FileName = id + ".png", MediaType = "image/png", SizeBytes = 10 };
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

    [Theory]
    [InlineData("/character story", "show", 0)]
    [InlineData("/character story show", "show", 0)]
    [InlineData("/character story check", "check", 0)]
    [InlineData("/character story assemble", "assemble", 0)]
    [InlineData("/character story render", "render", 0)]
    [InlineData("/character story render unexpected", "invalid", 0)]
    [InlineData("/character story runtime", "runtime", 0)]
    [InlineData("/character story render-all", "render-all", 0)]
    [InlineData("/character story render-next", "render-next", 0)]
    [InlineData("/character story render-next now", "invalid", 0)]
    [InlineData("/character story render-all now", "invalid", 0)]
    [InlineData("/character story runtime C:/untrusted/file.whl", "invalid", 0)]
    [InlineData("/character story check unexpected", "invalid", 0)]
    [InlineData("/character story new The lighthouse", "new", 0)]
    [InlineData("/character story scene Pier | At sunrise on the pier | Run to the boat", "scene", 0)]
    [InlineData("/character story image 2", "image", 2)]
    [InlineData("/character story video 2", "video", 2)]
    [InlineData("/character story edit 2 Boat | Moonlit boat | Row slowly", "edit", 2)]
    [InlineData("/character story move 2 1", "move", 2)]
    [InlineData("/character story move 2 13", "invalid", 0)]
    [InlineData("/character story video 13", "invalid", 0)]
    [InlineData("/character story scene Pier | Missing action", "invalid", 0)]
    [InlineData("/character story scene Pier | Still | Movement | Extra field", "invalid", 0)]
    public void Normal_chat_story_command_routes_locally_and_validates_number_and_fields(string input, string operation, int number)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input));
        Assert.Equal("story", route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal(operation, command.Operation);
        Assert.Equal(number, command.Number);
    }

    [Theory]
    [InlineData("Render all storyboard scenes.")]
    [InlineData("Genera tutte le scene dello storyboard")]
    public void Whole_board_command_stays_local_even_before_a_reference_is_pinned(string input)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var route = ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin);
            Assert.Equal("story", route.Action);
            Assert.Equal(ChatCharacterReferencePolicy.RenderWholeBoard,
                ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        }
    }

    [Theory]
    [InlineData("render", 12, 3)]
    [InlineData("render", 2, 2)]
    [InlineData("render-all", 8, 8)]
    [InlineData("render-all", 30, 12)]
    [InlineData("render-all", 0, 0)]
    [InlineData("render-next", 12, 1)]
    [InlineData("render-next", 0, 0)]
    [InlineData("invalid", 12, 0)]
    public void Only_the_explicit_whole_board_command_can_extend_the_batch(string operation, int scenes, int expected)
    {
        Assert.Equal(expected, ChatCharacterReferencePolicy.StoryRenderSceneBudget(operation, scenes));
    }

    [Theory]
    [InlineData("Show the character storyboard.", "show")]
    [InlineData("Mostra lo storyboard del personaggio", "show")]
    [InlineData("Render the missing storyboard scenes", "render")]
    [InlineData("Genera le scene mancanti dello storyboard.", "render")]
    [InlineData("Export the storyboard with narration", "assemble-narrated")]
    [InlineData("Esporta lo storyboard con la narrazione", "assemble-narrated")]
    public void Explicit_story_follow_up_routes_only_with_a_current_chat_pin(string input, string operation)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: true);
        Assert.Equal("story", route.Action);
        Assert.Equal(operation, ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        Assert.Null(ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: false).Action);
    }

    [Theory]
    [InlineData("How do I render the missing storyboard scenes?")]
    [InlineData("How do I render all storyboard scenes?")]
    [InlineData("Do not render all storyboard scenes.")]
    [InlineData("How do I render the next storyboard scene?")]
    [InlineData("Non generare la prossima scena dello storyboard.")]
    [InlineData("«Genera la prossima scena dello storyboard»")]
    [InlineData("«Mostra lo storyboard del personaggio»")]
    [InlineData("Export the storyboard with narration?")]
    [InlineData("Mostra lo storyboard del personaggio e spiegami cos’è")]
    [InlineData("Do not export the storyboard with narration.")]
    public void Questions_quotes_negations_and_longer_prose_are_not_story_commands(string input)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: true);
        Assert.Null(route.Action);
        Assert.Equal(input, route.Prompt);
    }

    [Theory]
    [InlineData("Generate the image for storyboard scene 2.", "image", 2)]
    [InlineData("Genera l’immagine per la scena 2 dello storyboard", "image", 2)]
    [InlineData("Animate storyboard scene 3", "video", 3)]
    [InlineData("Anima la scena 3 dello storyboard.", "video", 3)]
    [InlineData("Check the storyboard clips", "check", 0)]
    [InlineData("Render the next storyboard scene.", "render-next", 0)]
    [InlineData("Genera la prossima scena dello storyboard", "render-next", 0)]
    [InlineData("Controlla le clip dello storyboard.", "check", 0)]
    [InlineData("Export the storyboard without narration.", "assemble", 0)]
    [InlineData("Esporta lo storyboard senza narrazione", "assemble", 0)]
    public void Normal_chat_story_render_and_review_use_existing_local_commands(
        string input, string operation, int number)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var unpinned = ChatCharacterReferencePolicy.Parse(input, RouteKind.Video);
        Assert.Equal(route, unpinned); // Explicit scene intent never drops into generic media routing.
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(new Conversation()));
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal(operation, command.Operation);
        Assert.Equal(number, command.Number);
    }

    [Theory]
    [InlineData("Animate storyboard scene 0")]
    [InlineData("Animate storyboard scene 13")]
    [InlineData("Animate storyboard scene 1000")]
    [InlineData("Anima la scena -1 dello storyboard")]
    public void Out_of_range_explicit_scenes_are_refused_instead_of_dispatching_generic_media(string input)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.Video);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
    }

    [Theory]
    [InlineData("Animate storyboard scene 2?")]
    [InlineData("Explain how to check the storyboard clips.")]
    [InlineData("Do not export the storyboard without narration.")]
    [InlineData("Can I use this image as the character reference?")]
    public void Incomplete_quoted_or_invalid_story_phrases_do_not_dispatch(string input)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        Assert.Null(route.Action);
    }

    [Theory]
    [InlineData("Use this image as the character reference.")]
    [InlineData("Usa questa immagine come riferimento del personaggio")]
    public void Plain_language_attachment_pin_never_silently_replaces_an_existing_reference(string input)
    {
        Conversation chat = new();
        var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Pin, route.Action);
        Assert.Equal(ChatCharacterReferencePolicy.FirstAttachedPin, route.Prompt);
        Assert.True(ChatCharacterReferencePolicy.MaySetReference(chat, route.Prompt));
        Assert.Null(ChatCharacterReferencePolicy.SingleImage(null, 1024));
        chat.Messages.Add(Action(chat, "pin", CreateImage(), new string('A', 64)));
        Assert.False(ChatCharacterReferencePolicy.MaySetReference(chat, route.Prompt));
        Assert.True(ChatCharacterReferencePolicy.MaySetReference(chat, string.Empty)); // explicit slash command
    }

    [Theory]
    [InlineData("Use attachment 3 as the character reference.")]
    [InlineData("Usa l’allegato 3 come riferimento del personaggio")]
    [InlineData("Usa l'allegato 3 come riferimento del personaggio.")]
    public void Numbered_reference_uses_the_exact_attachment_in_message_order_and_does_not_replace_a_pin(string text)
    {
        Conversation chat = new();
        ChatAttachment first = CreateImage();
        ChatAttachment third = CreateImage();
        var input = new[] { first, new ChatAttachment { MediaType = "application/pdf" }, third };
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Pin, route.Action);
        Assert.True(ChatCharacterReferencePolicy.IsNumberedAttachmentPin(route.Prompt));
        Assert.True(ChatCharacterReferencePolicy.MaySetReference(chat, route.Prompt));
        Assert.Equal(third.LocalPath, ChatCharacterReferencePolicy.SelectPinImage(route.Prompt, input, Limit)?.LocalPath);
        Assert.Null(ChatCharacterReferencePolicy.SelectPinImage(route.Prompt, input, 1));
        chat.Messages.Add(Action(chat, "pin", first, new string('A', 64)));
        Assert.False(ChatCharacterReferencePolicy.MaySetReference(chat, route.Prompt));
        Assert.True(ChatCharacterReferencePolicy.MaySetReference(chat, string.Empty));
    }

    [Theory]
    [InlineData("Use attachment 2 as the character reference")]
    [InlineData("Use attachment 0 as the character reference")]
    [InlineData("Use attachment -1 as the character reference")]
    [InlineData("Use attachment 999999999999999999999 as the character reference")]
    [InlineData("Use attachment 50 as the character reference")]
    public void Invalid_or_non_image_numbered_reference_never_falls_back_to_another_attachment(string text)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ImageEdit);
        Assert.Equal(ChatCharacterReferencePolicy.Pin, route.Action);
        var input = new[] { CreateImage(), new ChatAttachment { MediaType = "application/pdf" }, CreateImage() };
        Assert.Null(ChatCharacterReferencePolicy.SelectPinImage(route.Prompt, input, Limit));
        Assert.Null(ChatCharacterReferencePolicy.SelectPinImage(route.Prompt, null, Limit));
    }

    [Theory]
    [InlineData("Can I use attachment 2 as the character reference?")]
    [InlineData("Use attachment 2 as the character reference?")]
    [InlineData("'Use attachment 2 as the character reference'")]
    public void Numbered_reference_questions_and_quoted_examples_do_not_dispatch(string text) =>
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal).Action);

    [Theory]
    [InlineData("Remove scene 2 from the storyboard.", true)]
    [InlineData("Rimuovi la scena 2 dallo storyboard", true)]
    [InlineData("Remove scene 2 from the storyboard?", false)]
    [InlineData("Remove scene 13 from the storyboard", false)]
    [InlineData("Tell me how to remove scene 2 from the storyboard", false)]
    public void Scene_removal_requires_an_exact_command_and_a_pinned_character(string text, bool accepted)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(accepted ? ChatCharacterReferencePolicy.Story : null, route.Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal).Action);
        if (accepted)
        {
            var operation = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
            Assert.Equal("remove", operation.Operation);
            Assert.Equal(2, operation.Number);
        }
    }

    [Fact]
    public void Removal_is_persisted_by_scope_and_scene_and_keeps_historical_media()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        string pier = AddStoryRecord(chat, "story-scene", "Pier | At sunrise on the pier | Run to the boat").MessageId!;
        string boat = AddStoryRecord(chat, "story-scene", "Boat | On the little boat | Row away").MessageId!;
        ChatAttachment pierImage = CreateImage();
        AddStoryRender(chat, pin, digest, pier, pierImage, "pier");
        var before = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var remove = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRemove, "remove");
        remove.CharacterStorySceneId = pier;
        remove.CharacterStoryScopeId = Guid.NewGuid().ToString("N");
        Assert.True(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, before));

        remove.CharacterStoryScopeId = before.ScopeId;
        var remaining = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.Equal(boat, Assert.Single(remaining.Scenes).Id);
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, before));
        Assert.Contains(chat.Messages, m => m.Attachments.Any(a => a.Id == pierImage.Id));
        Assert.True(ChatCharacterReferencePolicy.IsLocalTurn(remove));
        Assert.Empty(DesktopChatWireHistory.Select(chat.Messages, continueFinalMessage: false));
        Assert.DoesNotContain(ConversationBranching.Duplicate(chat).Messages, ChatCharacterReferencePolicy.IsStoryTurn);
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        Assert.Equal(boat, Assert.Single(ChatCharacterReferencePolicy.ReadStoryboard(reopened)!.Scenes).Id);
    }

    [Theory]
    [InlineData("Restore the last removed storyboard scene.", true)]
    [InlineData("Ripristina l’ultima scena rimossa dallo storyboard", true)]
    [InlineData("Restore the last removed storyboard scene?", false)]
    [InlineData("Do not restore the last removed storyboard scene.", false)]
    public void Normal_chat_restore_requires_an_exact_scoped_command(string text, bool accepted)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(accepted ? ChatCharacterReferencePolicy.Story : null, route.Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal).Action);
        if (accepted)
            Assert.Equal("restore", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("restore 2").Operation);
    }

    [Fact]
    public void Restoring_a_removed_scene_preserves_exact_revision_and_position_after_reopen()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        var board = AddStoryRecord(chat, "story-start", "The lighthouse");
        string pier = AddStoryRecord(chat, "story-scene", "Pier | At dawn | Run to the boat").MessageId!;
        string boat = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row away").MessageId!;
        var edit = Scoped("story-edit", "Pier | At dusk | Step onto the boat", pier);
        string revision = edit.MessageId!;
        var image = CreateImage();
        AddStoryRender(chat, pin, digest, revision, image, "revised-pier");
        var removal = Scoped(ChatCharacterReferencePolicy.StoryRemove, "remove", pier);
        Assert.Equal(boat, Assert.Single(ChatCharacterReferencePolicy.ReadStoryboard(chat)!.Scenes).Id);
        Assert.Equal(removal.MessageId, ChatCharacterReferencePolicy.ReadStoryboard(chat)!.UndoRemoval!.RemovalId);

        var stale = Scoped(ChatCharacterReferencePolicy.StoryRestore, "Restore the last removed storyboard scene", pier);
        stale.CharacterStoryRemovalId = Guid.NewGuid().ToString("N");
        Assert.Equal(boat, Assert.Single(ChatCharacterReferencePolicy.ReadStoryboard(chat)!.Scenes).Id);
        stale.CharacterStoryRemovalId = removal.MessageId!;
        stale.CharacterStoryScopeId = Guid.NewGuid().ToString("N");
        Assert.Equal(boat, Assert.Single(ChatCharacterReferencePolicy.ReadStoryboard(chat)!.Scenes).Id);

        var restored = Scoped(ChatCharacterReferencePolicy.StoryRestore, "Restore the last removed storyboard scene", pier);
        restored.CharacterStoryRemovalId = removal.MessageId!;
        chat.Messages.Add(removal); // Replayed removal cannot undo the restore.
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var actual = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(new[] { pier, boat }, actual.Scenes.Select(x => x.Id).ToArray());
        Assert.Equal(revision, actual.Scenes[0].RevisionId);
        Assert.Null(actual.UndoRemoval);
        Assert.Contains(reopened.Messages, message => message.Attachments.Any(a => a.Id == image.Id));
        Assert.True(ChatCharacterReferencePolicy.IsLocalTurn(restored));
        Assert.Empty(DesktopChatWireHistory.Select(chat.Messages, continueFinalMessage: false));
        Assert.DoesNotContain(ConversationBranching.Duplicate(chat).Messages, ChatCharacterReferencePolicy.IsStoryTurn);

        ChatMessage Scoped(string action, string content, string scene)
        {
            var message = AddStoryRecord(chat, action, content);
            message.CharacterStoryScopeId = board.MessageId;
            message.CharacterStorySceneId = scene;
            return message;
        }
    }

    [Fact]
    public void An_intervening_scene_change_drops_the_undo_without_mutating_the_removed_scene()
    {
        Conversation chat = new();
        chat.Messages.Add(Action(chat, "pin", CreateImage(), new string('A', 64)));
        var board = AddStoryRecord(chat, "story-start", "Forest");
        string removedScene = AddStoryRecord(chat, "story-scene", "Old | Trees | Walk").MessageId!;
        var removal = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRemove, "remove");
        removal.CharacterStoryScopeId = board.MessageId;
        removal.CharacterStorySceneId = removedScene;
        Assert.NotNull(ChatCharacterReferencePolicy.ReadStoryboard(chat)!.UndoRemoval);
        string current = AddStoryRecord(chat, "story-scene", "New | Glade | Sit").MessageId!;
        var restore = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRestore, "Restore the last removed storyboard scene");
        restore.CharacterStoryRemovalId = removal.MessageId!;
        restore.CharacterStoryScopeId = board.MessageId;
        restore.CharacterStorySceneId = removedScene;
        var actual = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.Equal(current, Assert.Single(actual.Scenes).Id);
        Assert.Null(actual.UndoRemoval);
    }

    [Theory]
    [InlineData("Edit storyboard scene 2: Pier | At dusk on the pier | Run to the boat.", true)]
    [InlineData("Modifica la scena 2 dello storyboard: Pier | At dusk on the pier | Run to the boat.", true)]
    [InlineData("How do I edit storyboard scene 2: Pier | At dusk | Run?", false)]
    [InlineData("Edit storyboard scene 2: Pier | At dusk", false)]
    [InlineData("Edit storyboard scene 13: Pier | At dusk | Run", false)]
    [InlineData("Edit storyboard scene 2: Pier | At dusk\nOn the pier | Run", false)]
    public void Normal_chat_edit_requires_the_scene_number_and_all_fields(string input, bool accepted)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: true);
        Assert.Equal(accepted ? ChatCharacterReferencePolicy.Story : null, route.Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: false).Action);
        if (!accepted) return;
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal("edit", command.Operation);
        Assert.Equal(2, command.Number);
        Assert.Equal("Pier | At dusk on the pier | Run to the boat.", command.Text);
    }

    [Fact]
    public void Scoped_edit_ignores_stale_scope_and_keeps_media_binding_only_for_identical_prompts()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        string pier = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run").MessageId!;
        ChatAttachment still = CreateImage();
        AddStoryRender(chat, pin, digest, pier, still, "pier");
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var edit = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryEdit, "Pier renamed | On the pier | Run");
        edit.CharacterStorySceneId = pier;
        edit.CharacterStoryScopeId = Guid.NewGuid().ToString("N");
        Assert.Equal("Pier", Assert.Single(ChatCharacterReferencePolicy.ReadStoryboard(chat)!.Scenes).Title);

        edit.CharacterStoryScopeId = board.ScopeId;
        var renamed = Assert.Single(ChatCharacterReferencePolicy.ReadStoryboard(chat)!.Scenes);
        Assert.Equal("Pier renamed", renamed.Title);
        Assert.Equal(pier, renamed.RevisionId);
        Assert.Equal(still.Id, ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, pier).Still?.Id);

        edit.Content = "Pier renamed | At dusk on the pier | Run";
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var revised = Assert.Single(ChatCharacterReferencePolicy.ReadStoryboard(reopened)!.Scenes);
        Assert.Equal(pier, revised.Id);
        Assert.Equal(edit.MessageId, revised.RevisionId);
        Assert.Null(ChatCharacterReferencePolicy.ChooseVideoStill(reopened, Limit, revised.RevisionId).Still);
        Assert.Contains(reopened.Messages, message => message.Attachments.Any(asset => asset.Id == still.Id));
        Assert.DoesNotContain(ConversationBranching.Duplicate(reopened).Messages, ChatCharacterReferencePolicy.IsStoryTurn);
    }

    [Theory]
    [InlineData("Start a character storyboard: The lighthouse.", true)]
    [InlineData("Inizia uno storyboard del personaggio: The lighthouse.", true)]
    [InlineData("How do I start a character storyboard: The lighthouse?", false)]
    [InlineData("Start a character storyboard:", false)]
    [InlineData("Start a character storyboard: The\nlighthouse", false)]
    public void Normal_chat_start_is_explicit_and_never_uses_the_replace_command(string input, bool accepted)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: true);
        Assert.Equal(accepted ? ChatCharacterReferencePolicy.Story : null, route.Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: false).Action);
        if (!accepted) return;
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal("start", command.Operation);
        Assert.Equal("The lighthouse.", command.Text);
    }

    [Theory]
    [InlineData("Close the character storyboard.", true)]
    [InlineData("Chiudi lo storyboard del personaggio", true)]
    [InlineData("Could you explain 'close the character storyboard'?", false)]
    public void Storyboard_close_is_an_exact_local_command(string text, bool expected)
    {
        var turn = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(expected ? ChatCharacterReferencePolicy.Story : null, turn.Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal).Action);
        if (expected) Assert.Equal("close", ChatCharacterReferencePolicy.ParseStoryCommand(turn.Prompt).Operation);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("close and render").Operation);
    }

    [Fact]
    public void Exact_close_leaves_history_and_allows_a_fresh_scope_without_reattaching_old_scenes()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "The lighthouse");
        var scene = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Run");
        ChatAttachment oldImage = CreateImage();
        AddStoryRender(chat, pin, digest, scene.MessageId!, oldImage, "old-image-job");
        var oldBoard = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var foreign = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        foreign.CharacterStoryScopeId = start.MessageId;
        foreign.CharacterReferenceOwnerId = new Conversation().Id;
        Assert.Equal(start.MessageId, ChatCharacterReferencePolicy.ReadStoryboard(chat)!.ScopeId);

        var close = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        close.CharacterStoryScopeId = start.MessageId;
        Assert.True(ChatCharacterReferencePolicy.IsLocalTurn(close));
        Assert.True(ChatCharacterReferencePolicy.IsStoryTurn(close));
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(chat));
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, oldBoard));
        Assert.Contains(oldImage, chat.Messages.SelectMany(message => message.Attachments));
        Assert.Equal(ChatCharacterReferencePolicy.StoryStartAdmission.Allowed,
            ChatCharacterReferencePolicy.AdmitStoryboardStart(chat, ChatCharacterReferencePolicy.ReadStoryboard(chat), allowReplace: false));

        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(reopened));
        Assert.NotNull(ChatCharacterReferencePolicy.ChooseEditSource(reopened, null, Limit).Image);
        Assert.Contains(reopened.Messages, m => m.MessageId == scene.MessageId);
        Assert.Contains(reopened.Messages.SelectMany(message => message.Attachments), item => item.LocalPath == oldImage.LocalPath);
        var next = AddStoryRecord(reopened, ChatCharacterReferencePolicy.StoryStart, "The mountain");
        AddStoryRecord(reopened, ChatCharacterReferencePolicy.StoryClose, "close").CharacterStoryScopeId = start.MessageId;
        AddStoryRecord(reopened, ChatCharacterReferencePolicy.StoryScene, "Peak | Snow | Climb").CharacterStoryScopeId = start.MessageId;
        var board = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(next.MessageId, board.ScopeId);
        Assert.Empty(board.Scenes);
    }

    [Theory]
    [InlineData("Reopen the character storyboard.")]
    [InlineData("Riapri lo storyboard del personaggio")]
    [InlineData("/character story reopen")]
    public void Reopen_is_an_exact_local_story_command(string phrase)
    {
        var turn = ChatCharacterReferencePolicy.Parse(phrase, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, turn.Action);
        Assert.Equal("reopen", ChatCharacterReferencePolicy.ParseStoryCommand(turn.Prompt).Operation);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("reopen and render").Operation);
        Assert.Null(ChatCharacterReferencePolicy.Parse("What does 'reopen the character storyboard' do?", RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void Reopen_preserves_order_revisions_and_media_from_the_exact_closed_scope_across_reload()
    {
        var chat = new Conversation();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "The lighthouse");
        var first = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Run");
        var second = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Harbor | Boats | Zoom");
        var edit = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryEdit, "Pier | Evening | Run");
        edit.CharacterStorySceneId = first.MessageId;
        var move = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryMove, "1");
        move.CharacterStorySceneId = second.MessageId;
        move.CharacterStoryScopeId = start.MessageId;
        ChatAttachment image = CreateImage();
        AddStoryRender(chat, pin, digest, edit.MessageId!, image, "reopen-image-job");
        chat.Messages[^2].Content = "Evening";
        chat.Messages[^2].CharacterStoryScopeId = chat.Messages[^1].CharacterStoryScopeId = start.MessageId;
        var before = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var close = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        close.CharacterStoryScopeId = start.MessageId;
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(chat));
        Assert.Equal(new ChatCharacterReferencePolicy.ClosedStoryboard(start.MessageId!, close.MessageId!, digest),
            ChatCharacterReferencePolicy.PrepareStoryboardReopen(chat));
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Ignored | Night | Fade").CharacterStoryScopeId = start.MessageId;
        var marker = AddReopen(chat, start, close, digest);
        Assert.True(ChatCharacterReferencePolicy.IsLocalTurn(marker));
        Assert.True(ChatCharacterReferencePolicy.IsStoryTurn(marker));
        var reloaded = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var after = ChatCharacterReferencePolicy.ReadStoryboard(reloaded)!;
        Assert.Equal(before.Title, after.Title);
        Assert.Equal(before.ScopeId, after.ScopeId);
        Assert.Equal(before.Scenes.ToArray(), after.Scenes.ToArray());
        Assert.Equal(new[] { second.MessageId, first.MessageId }, after.Scenes.Select(x => x.Id).ToArray());
        Assert.Equal(edit.MessageId, after.Scenes[1].RevisionId);
        Assert.Equal(marker.MessageId, after.ReopenedById);
        Assert.Null(ChatCharacterReferencePolicy.PrepareStoryboardReopen(reloaded));
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(reloaded, before));
        Assert.True(ChatCharacterReferencePolicy.MatchesRenderStoryboard(reloaded, after));
        Assert.Single(reloaded.Messages.SelectMany(x => x.Attachments).Where(x => x.Id == image.Id));
        Assert.Equal(image.Id, ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(
            reloaded, Limit, edit.MessageId!, after.ScopeId).Still?.Id);
    }

    [Fact]
    public void Reopen_rejects_foreign_stale_wrong_digest_and_superseded_records()
    {
        var chat = new Conversation();
        string digest = new('A', 64);
        chat.Messages.Add(Action(chat, "pin", CreateImage(), digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "First");
        var close = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        close.CharacterStoryScopeId = start.MessageId;
        AddReopen(chat, start, close, new string('B', 64));
        AddReopen(chat, start, close, digest).CharacterReferenceOwnerId = new Conversation().Id;
        AddReopen(chat, start, close, digest).CharacterStoryLifecycleParentId = Guid.NewGuid().ToString("N");
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(chat));
        Assert.NotNull(ChatCharacterReferencePolicy.PrepareStoryboardReopen(chat));

        var next = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "Second");
        AddReopen(chat, start, close, digest);
        chat.Messages.Add(start);
        Assert.Equal(next.MessageId, ChatCharacterReferencePolicy.ReadStoryboard(chat)!.ScopeId);
        Assert.Null(ChatCharacterReferencePolicy.PrepareStoryboardReopen(chat));

        chat.Messages.Add(Action(chat, "pin", CreateImage(), digest)); // even equal digest is a different pin epoch
        chat.Messages.Add(start);
        chat.Messages.Add(close);
        AddReopen(chat, start, close, digest);
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(chat));
        Assert.Null(ChatCharacterReferencePolicy.PrepareStoryboardReopen(chat));
    }

    [Fact]
    public void Reopened_activation_requires_a_new_exact_close_and_cannot_replay_an_old_reopen()
    {
        var chat = new Conversation();
        string digest = new('A', 64);
        chat.Messages.Add(Action(chat, "pin", CreateImage(), digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "First");
        var close = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        close.CharacterStoryScopeId = start.MessageId;
        var reopened = AddReopen(chat, start, close, digest);
        chat.Messages.Add(close);
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close").CharacterStoryScopeId = start.MessageId;
        var stale = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        stale.CharacterStoryScopeId = start.MessageId;
        stale.CharacterStoryLifecycleParentId = start.MessageId;
        Assert.Equal(reopened.MessageId, ChatCharacterReferencePolicy.ReadStoryboard(chat)!.ReopenedById);

        var newer = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        newer.CharacterStoryScopeId = start.MessageId;
        newer.CharacterStoryLifecycleParentId = reopened.MessageId;
        chat.Messages.Add(reopened);
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(chat));
        Assert.Equal(newer.MessageId, ChatCharacterReferencePolicy.PrepareStoryboardReopen(chat)!.CloseId);
        var reactivated = AddReopen(chat, start, newer, digest);
        chat.Messages.Add(newer);
        Assert.Equal(reactivated.MessageId, ChatCharacterReferencePolicy.ReadStoryboard(chat)!.ReopenedById);
    }

    [Theory]
    [InlineData("Show storyboard progress.")]
    [InlineData("Show storyboard progress?")]
    [InlineData("Mostra l’avanzamento dello storyboard")]
    [InlineData("Mostra l'avanzamento dello storyboard?")]
    [InlineData("/character story progress")]
    public void Storyboard_progress_is_an_exact_local_read_without_a_pin(string phrase)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var route = ChatCharacterReferencePolicy.Parse(phrase, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
            Assert.Equal("progress", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        }
        Assert.Null(ChatCharacterReferencePolicy.Parse("Show storyboard progress and then render it", RouteKind.ChatNormal, true).Action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("progress and render").Operation);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("progress\t").Operation);
    }

    [Fact]
    public void Saved_storyboard_progress_groups_the_exact_current_scene_numbers_without_reading_media()
    {
        var chat = new Conversation();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        var pinEvent = Action(chat, ChatCharacterReferencePolicy.Pin, pin, digest);
        ConversationBranching.EnsureMessageId(pinEvent);
        chat.Messages.Add(pinEvent);
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "Local film");
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "First | Dawn | Run");
        var second = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Water | Row");
        var third = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Third | Boat | Zoom");
        var fourth = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Fourth | Coast | Orbit");
        ChatAttachment ready = CreateImage(), clipStart = CreateImage();
        AddStoryRender(chat, pin, digest, second.MessageId!, ready, "fixture-still-2");
        chat.Messages[^2].Content = "Water";
        chat.Messages[^1].CharacterStoryScopeId = chat.Messages[^2].CharacterStoryScopeId = start.MessageId;
        AddStoryRender(chat, pin, digest, third.MessageId!, clipStart, "fixture-still-3");
        chat.Messages[^2].Content = "Boat";
        chat.Messages[^1].CharacterStoryScopeId = chat.Messages[^2].CharacterStoryScopeId = start.MessageId;
        var clip = AddStoryClip(chat, third.MessageId!, clipStart, digest, suffix: 3);
        chat.Messages[^2].Content = "Zoom";
        chat.Messages[^2].CharacterStoryScopeId = clip.Reply.CharacterStoryScopeId = start.MessageId;
        var unresolved = Action(chat, ChatCharacterReferencePolicy.Edit, pin, digest);
        unresolved.CharacterStoryScopeId = start.MessageId;
        unresolved.CharacterStorySceneId = fourth.MessageId;
        chat.Messages.Add(unresolved);
        var board = Assert.IsType<ChatCharacterReferencePolicy.Storyboard>(ChatCharacterReferencePolicy.ReadStoryboard(chat));
        string json = System.Text.Json.JsonSerializer.Serialize(chat);
        var saved = Assert.IsType<Conversation>(System.Text.Json.JsonSerializer.Deserialize<Conversation>(json));

        File.Delete(ready.LocalPath);
        File.Delete(clipStart.LocalPath);
        File.Delete(clip.Clip.LocalPath);
        var progress = Assert.IsType<ChatCharacterReferencePolicy.StoryboardProgress>(
            ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(chat, saved, board, Limit));
        Assert.False(progress.Busy);
        Assert.False(progress.HasSavedSelection);
        Assert.Equal(4, progress.SceneCount);
        Assert.Equal([1], progress.NeedsStill);
        Assert.Equal([2], progress.NeedsClip);
        Assert.Equal([3], progress.VerifyClip);
        Assert.Equal([4], progress.ReviewAttempt);
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(chat));

        var wrongMotion = Assert.IsType<Conversation>(System.Text.Json.JsonSerializer.Deserialize<Conversation>(json));
        var videoRequest = Assert.Single(wrongMotion.Messages, m => m.CharacterReferenceAction == ChatCharacterReferencePolicy.Video);
        videoRequest.Content = "zoom";
        var wrongMotionProgress = Assert.IsType<ChatCharacterReferencePolicy.StoryboardProgress>(
            ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(wrongMotion, wrongMotion, board, Limit));
        Assert.Empty(wrongMotionProgress.VerifyClip);
        Assert.Equal([3, 4], wrongMotionProgress.ReviewAttempt);

        var exactSelection = Assert.IsType<StoryRenderResumeTicket>(
            ChatCharacterReferencePolicy.SelectStoryRenderResume(chat, board, pin, digest, 1, true, Limit));
        Assert.True(ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(chat, saved, board, Limit, exactSelection)!.HasSavedSelection);
        var wrongSelection = exactSelection with { BoardSha256 = new string('b', 64) };
        Assert.False(ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(chat, saved, board, Limit, wrongSelection)!.HasSavedSelection);

        Assert.Null(ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(chat, saved, board with { Title = "Stale" }, Limit));
        Assert.Null(ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(chat, saved, board with { Scenes = board.Scenes.Reverse().ToArray() }, Limit));
        Assert.Null(ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(chat, new Conversation(), board, Limit));
        var savedPin = saved.Messages[0];
        string? pinId = savedPin.MessageId;
        savedPin.MessageId = Guid.NewGuid().ToString("N");
        Assert.Null(ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(chat, saved, board, Limit));
        savedPin.MessageId = pinId;

        // A newly recorded local attempt differs from the saved checklist, so the
        // old result no longer suggests making another copy of that still.
        saved.Messages.RemoveAt(saved.Messages.Count - 1);
        Assert.Null(ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(chat, saved, board, Limit));
        clip.Reply.MediaJobState = ChatMediaJobReconciler.Running;
        var busy = Assert.IsType<ChatCharacterReferencePolicy.StoryboardProgress>(
            ChatCharacterReferencePolicy.ReadSavedStoryboardProgress(chat, saved, board, Limit));
        Assert.True(busy.Busy);
        Assert.Empty(busy.NeedsStill);
        Assert.Empty(busy.NeedsClip);
        Assert.Empty(busy.VerifyClip);
        Assert.Empty(busy.ReviewAttempt);
    }

    [Fact]
    public void Story_progress_dispatch_stays_in_the_exact_saved_chat_and_never_renders()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("if (command.Operation == ChatCharacterReferencePolicy.ShowStoryboardProgress)", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = view.IndexOf("if (command.Operation == ChatCharacterReferencePolicy.ComparePromptEdit)", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        string read = view[begin..end];
        Assert.Contains("IsStoryboardProgressCommand(character.Prompt)", view);
        Assert.Contains("Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)", view);
        Assert.Contains("HistoryStore.Load(boardOwner.Id)", read);
        Assert.Contains("HistoryStore.ReadStoryRenderResume(boardOwner, readOnly: true)", read);
        Assert.Contains("progress.HasSavedSelection", read);
        Assert.Contains("boardVisit != ConversationRevision", read);
        Assert.Contains("No media or receipts were verified and no render was started.", read);
        Assert.Contains("persist: false", read);
        Assert.DoesNotContain("await ", read);
        Assert.DoesNotContain("HistoryStore.Save", read);
        Assert.DoesNotContain("RenderAsync", read);
    }

    [Theory]
    [InlineData("Show storyboard checklist.")]
    [InlineData("Mostra la checklist dello storyboard")]
    [InlineData("/character story checklist")]
    public void Checklist_is_an_exact_local_read_only_story_command(string phrase)
    {
        var route = ChatCharacterReferencePolicy.Parse(phrase, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal("checklist", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        Assert.Null(ChatCharacterReferencePolicy.Parse("What is the storyboard checklist?", RouteKind.ChatNormal).Action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("checklist and render").Operation);
    }

    [Fact]
    public void Checklist_uses_current_order_and_reports_unresolved_attempt_without_changing_history()
    {
        var chat = new Conversation();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "Local story");
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "First | Dawn | Run");
        var second = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Second | Water | Row");
        var third = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Third | Boat | Zoom");
        AddStoryRender(chat, pin, digest, second.MessageId!, CreateImage(), "fixture-video-source");
        chat.Messages[^2].Content = "Water";
        chat.Messages[^1].CharacterStoryScopeId = start.MessageId;
        chat.Messages[^2].CharacterStoryScopeId = start.MessageId;
        var unresolved = Action(chat, ChatCharacterReferencePolicy.Edit, pin, digest);
        unresolved.CharacterStoryScopeId = start.MessageId;
        unresolved.CharacterStorySceneId = third.MessageId;
        chat.Messages.Add(unresolved);
        var board = Assert.IsType<ChatCharacterReferencePolicy.Storyboard>(ChatCharacterReferencePolicy.ReadStoryboard(chat));
        ChatMessage[] before = chat.Messages.ToArray();
        var rows = ChatCharacterReferencePolicy.ReadStoryboardChecklist(chat, board, Limit);
        Assert.NotNull(rows);
        Assert.Equal(new[]
        {
            new ChatCharacterReferencePolicy.SceneChecklistItem(1, "First", ChatCharacterReferencePolicy.SceneRenderStage.Image),
            new ChatCharacterReferencePolicy.SceneChecklistItem(2, "Second", ChatCharacterReferencePolicy.SceneRenderStage.Video),
            new ChatCharacterReferencePolicy.SceneChecklistItem(3, "Third", ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous)
        }, rows);
        Assert.Equal(before, chat.Messages.ToArray());

        var wrongStill = Assert.IsType<Conversation>(System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(chat)));
        var editRequest = Assert.Single(wrongStill.Messages, m => m.CharacterReferenceAction == ChatCharacterReferencePolicy.Edit
            && m.CharacterStorySceneId == second.MessageId);
        editRequest.Content = "water";
        var wrongRows = ChatCharacterReferencePolicy.ReadStoryboardChecklist(wrongStill, board, Limit);
        Assert.NotNull(wrongRows);
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous, wrongRows[1].Next);

        var close = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        close.CharacterStoryScopeId = start.MessageId;
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboardChecklist(chat, board, Limit));
    }

    [Fact]
    public void Reopening_cannot_reuse_a_render_selection_from_a_prior_activation()
    {
        var chat = new Conversation();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "Local story");
        var scene = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Run");
        var before = Assert.IsType<ChatCharacterReferencePolicy.Storyboard>(ChatCharacterReferencePolicy.ReadStoryboard(chat));
        var original = Assert.IsType<StoryRenderResumeTicket>(
            ChatCharacterReferencePolicy.SelectStoryRenderResume(chat, before, pin, digest, 1, nextOnly: true, Limit));
        Assert.True(ChatCharacterReferencePolicy.MatchesStoryRenderResume(chat, before, pin, digest, original));

        var close = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        close.CharacterStoryScopeId = start.MessageId;
        close.CharacterStoryLifecycleParentId = start.MessageId;
        var reopen = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryReopen, "reopen");
        reopen.CharacterStoryScopeId = start.MessageId;
        reopen.CharacterStoryLifecycleParentId = close.MessageId;
        reopen.CharacterReferenceDigest = digest;

        Conversation saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var after = Assert.IsType<ChatCharacterReferencePolicy.Storyboard>(ChatCharacterReferencePolicy.ReadStoryboard(saved));
        Assert.Equal(scene.MessageId, Assert.Single(after.Scenes).RevisionId);
        Assert.Equal(reopen.MessageId, after.ReopenedById);
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryRenderResume(saved, after, pin, digest, original));

        var renewed = Assert.IsType<StoryRenderResumeTicket>(
            ChatCharacterReferencePolicy.SelectStoryRenderResume(saved, after, pin, digest, 1, nextOnly: true, Limit));
        Assert.Equal(original.AllowedRevisions, renewed.AllowedRevisions);
        Assert.NotEqual(original.BoardSha256, renewed.BoardSha256);
        Assert.True(ChatCharacterReferencePolicy.MatchesStoryRenderResume(saved, after, pin, digest, renewed));
    }

    [Fact]
    public void Reopen_cannot_be_prepared_while_story_media_is_running()
    {
        var chat = new Conversation();
        string digest = new('A', 64);
        chat.Messages.Add(Action(chat, "pin", CreateImage(), digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "First");
        var scene = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Run");
        var close = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryClose, "close");
        close.CharacterStoryScopeId = start.MessageId;
        chat.Messages.Add(new ChatMessage
        {
            Role = "assistant", CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = ChatCharacterReferencePolicy.Render,
            CharacterStorySceneId = scene.MessageId, CharacterStoryScopeId = start.MessageId, IsStreaming = true
        });
        Assert.Null(ChatCharacterReferencePolicy.PrepareStoryboardReopen(chat));
    }

    private static ChatMessage AddReopen(Conversation chat, ChatMessage start, ChatMessage close, string digest)
    {
        var message = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryReopen, "reopen");
        message.CharacterStoryScopeId = start.MessageId;
        message.CharacterStoryLifecycleParentId = close.MessageId;
        message.CharacterReferenceDigest = digest;
        return message;
    }

    [Theory]
    [InlineData("Rename the character storyboard: The lighthouse.", "The lighthouse.")]
    [InlineData("Rinomina lo storyboard del personaggio: Il faro", "Il faro")]
    public void Explicit_storyboard_rename_stays_local_even_without_an_active_pin(string text, string title)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var turn = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, turn.Action);
            var rename = ChatCharacterReferencePolicy.ParseStoryCommand(turn.Prompt);
            Assert.Equal("rename", rename.Operation);
            Assert.Equal(title, rename.Text);
        }
        Assert.Equal("rename", ChatCharacterReferencePolicy.ParseStoryCommand("rename " + new string('A', 96)).Operation);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("rename " + new string('A', 97)).Operation);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("rename a\nb").Operation);
        Assert.Null(ChatCharacterReferencePolicy.Parse("Could you explain 'rename the character storyboard: A'?",
            RouteKind.ChatNormal, hasPin: true).Action);
    }

    [Fact]
    public void Invalid_explicit_rename_never_becomes_an_ordinary_request()
    {
        foreach (string text in new[] { "Rename the character storyboard:", "Rename the character storyboard: a\nb",
            "Rinomina lo storyboard del personaggio: " + new string('A', 97) })
        {
            var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.Image, hasPin: false);
            Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
            Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        }
    }

    [Fact]
    public void Rename_uses_the_canonical_scope_and_deduplicates_old_title_without_touching_scenes()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "Old title");
        var first = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Run");
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Beach | Noon | Walk");
        ChatAttachment image = CreateImage();
        AddStoryRender(chat, pin, digest, first.MessageId!, image, "first-image");
        var original = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var valid = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRename, "New title");
        valid.CharacterStoryScopeId = start.MessageId;
        Assert.True(ChatCharacterReferencePolicy.IsLocalTurn(valid));
        Assert.True(ChatCharacterReferencePolicy.IsStoryTurn(valid));

        var next = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRename, "Latest title");
        next.CharacterStoryScopeId = start.MessageId;
        var replay = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRename, "New title");
        replay.CharacterStoryScopeId = start.MessageId;
        replay.MessageId = valid.MessageId;
        var foreign = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRename, "Foreign");
        foreign.CharacterStoryScopeId = start.MessageId;
        foreign.CharacterReferenceOwnerId = new Conversation().Id;
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRename, "No scope");
        var invalid = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRename, "Malformed");
        invalid.CharacterStoryScopeId = start.MessageId;
        invalid.MessageId = "not-a-canonical-id";
        var misaddressed = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryRename, "For a scene");
        misaddressed.CharacterStoryScopeId = start.MessageId;
        misaddressed.CharacterStorySceneId = first.MessageId;

        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var renamed = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal("Latest title", renamed.Title);
        Assert.Equal(original.ScopeId, renamed.ScopeId);
        Assert.Equal(original.Scenes.ToArray(), renamed.Scenes.ToArray());
        Assert.True(ChatCharacterReferencePolicy.MatchesRenderStoryboard(reopened, original));
        Assert.Contains(reopened.Messages.SelectMany(message => message.Attachments), item => item.LocalPath == image.LocalPath);

        var fresh = AddStoryRecord(reopened, ChatCharacterReferencePolicy.StoryStart, "Fresh scope");
        AddStoryRecord(reopened, ChatCharacterReferencePolicy.StoryRename, "Stale title").CharacterStoryScopeId = start.MessageId;
        Assert.Equal(fresh.MessageId, ChatCharacterReferencePolicy.ReadStoryboard(reopened)!.ScopeId);
        Assert.Equal("Fresh scope", ChatCharacterReferencePolicy.ReadStoryboard(reopened)!.Title);
    }

    [Theory]
    [InlineData("Rename storyboard scene 2: First light", "rename-scene", 2, "First light")]
    [InlineData("Rinomina la scena 1 dello storyboard: L’alba", "rename-scene", 1, "L’alba")]
    [InlineData("/character story rename-scene 2 First light", "rename-scene", 2, "First light")]
    [InlineData("Rename storyboard scene 13: Invalid", "invalid", 0, "")]
    [InlineData("Rename storyboard scene 2: New | prompt", "invalid", 0, "")]
    [InlineData("Rename storyboard scene 2: Multiple\nlines", "invalid", 0, "")]
    [InlineData("Rename storyboard scene 2:", "invalid", 0, "")]
    public void Scene_title_only_command_is_bilingual_bounded_and_stays_local(
        string input, string operation, int number, string title)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, command) = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, action);
            var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(command);
            Assert.Equal((operation, number, title), (parsed.Operation, parsed.Number, parsed.Text));
        }
        Assert.Null(ChatCharacterReferencePolicy.Parse("How do I rename storyboard scene 2?", RouteKind.ChatNormal).Action);
    }

    [Fact]
    public void Scene_title_only_preserves_the_exact_revision_media_and_order_across_reopen()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "The lighthouse");
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Run");
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Beach | Noon | Walk");
        var before = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var scene = before.Scenes[0];
        ChatAttachment still = CreateImage();
        AddStoryRender(chat, pin, digest, scene.RevisionId, still, "revised-still");
        AddStoryClip(chat, scene.RevisionId, still, digest, suffix: 1);
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!;
        var narration = AddStoryRecord(chat, "story-narration", "attached", role: "assistant");
        narration.CharacterStoryScopeId = target.ScopeId;
        narration.CharacterStorySceneId = target.RevisionId;
        narration.CharacterStoryNarration = new(Guid.NewGuid().ToString("N"), digest, 46, 1, 16_000, 1);
        var (admission, fields) = ChatCharacterReferencePolicy.PrepareSceneTitleChange(chat, before,
            1, "The old pier", pin, digest, null);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed, admission);
        Assert.Equal("The old pier|Dawn|Run", fields);
        var edit = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryEdit, fields!);
        edit.CharacterStoryScopeId = before.ScopeId;
        edit.CharacterStorySceneId = scene.Id;
        Assert.Empty(edit.Attachments);

        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var after = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(before.ScopeId, after.ScopeId);
        Assert.Equal(scene with { Title = "The old pier" }, after.Scenes[0]);
        Assert.Equal(before.Scenes[1], after.Scenes[1]);
        var savedStill = Assert.IsType<ChatAttachment>(
            ChatCharacterReferencePolicy.ChooseVideoStill(reopened, Limit, scene.RevisionId).Still);
        Assert.Equal(still.Id, savedStill.Id);
        Assert.Equal(ChatMediaJobReconciler.Completed,
            ChatCharacterReferencePolicy.SceneClipState(reopened, scene.RevisionId, savedStill, digest));
        Assert.Equal(narration.MessageId, ChatCharacterReferencePolicy.ActiveNarration(reopened, target)?.MessageId);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard,
            ChatCharacterReferencePolicy.PrepareSceneTitleChange(reopened, before, 1, "Stale", pin, digest, null).Admission);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.MissingScene,
            ChatCharacterReferencePolicy.PrepareSceneTitleChange(reopened, after, 3, "Missing", pin, digest, null).Admission);
    }

    [Theory]
    [InlineData("Duplicate storyboard scene 2.", "duplicate", 2)]
    [InlineData("Duplica la scena 1 dello storyboard", "duplicate", 1)]
    [InlineData("Duplicate storyboard scene 13", "invalid", 0)]
    [InlineData("Duplicate storyboard scene", "invalid", 0)]
    [InlineData("Duplica la scena dello storyboard", "invalid", 0)]
    [InlineData("Duplica la scena\n2 dello storyboard", "invalid", 0)]
    [InlineData("Duplicate storyboard scene 1 and render", "invalid", 0)]
    [InlineData("Duplica la scena -1 dello storyboard", "invalid", 0)]
    [InlineData("Duplicate storyboard scene\n2", "invalid", 0)]
    [InlineData("/character story duplicate 2", "duplicate", 2)]
    public void Explicit_scene_duplicate_is_local_with_or_without_a_pin(string text, string operation, int number)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.Video, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
            var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
            Assert.Equal(operation, parsed.Operation);
            if (operation == "duplicate") Assert.Equal(number, parsed.Number);
        }
        Assert.Null(ChatCharacterReferencePolicy.Parse("What does ‘duplicate storyboard scene 2’ do?",
            RouteKind.ChatNormal, hasPin: true).Action);
    }

    [Theory]
    [InlineData("Duplicate storyboard scene editing is a topic for discussion.")]
    [InlineData("Duplicate storyboard scenes are an editing concept.")]
    [InlineData("Duplica la scena di un film, non quella dello storyboard")]
    [InlineData("Duplica la scena 2 del film")]
    [InlineData("Duplica la scena 2 del film, non quella dello storyboard")]
    public void Ordinary_prose_is_not_claimed_by_scene_duplicate(string text)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Null(route.Action);
        Assert.Equal(text, route.Prompt);
    }

    [Fact]
    public void Scene_duplicate_appends_the_exact_revised_prompts_without_media_receipts()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "The lighthouse");
        var first = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Run");
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Beach | Noon | Walk");
        var amended = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryEdit, "Pier at dusk | Deep blue dusk | Walk more slowly");
        amended.CharacterStoryScopeId = start.MessageId;
        amended.CharacterStorySceneId = first.MessageId;
        ChatAttachment still = CreateImage();
        AddStoryRender(chat, pin, digest, amended.MessageId!, still, "revised-still");
        var clip = AddStoryClip(chat, amended.MessageId!, still, digest, suffix: 1);
        var originalTarget = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!;
        var narration = AddStoryRecord(chat, "story-narration", "attached", role: "assistant");
        narration.CharacterStoryScopeId = originalTarget.ScopeId;
        narration.CharacterStorySceneId = originalTarget.RevisionId;
        narration.CharacterStoryNarration = new(Guid.NewGuid().ToString("N"), digest, 46, 1, 16_000, 1);

        var before = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var storedStill = Assert.IsType<ChatAttachment>(
            ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, amended.MessageId).Still);
        Assert.Equal(still.Id, storedStill.Id);
        var (admission, fields) = ChatCharacterReferencePolicy.PrepareSceneDuplicate(chat, before, 1, pin, digest, null);
        Assert.Equal(ChatCharacterReferencePolicy.SceneDuplicateAdmission.Allowed, admission);
        Assert.Equal("Pier at dusk|Deep blue dusk|Walk more slowly", fields);
        var added = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, fields!);
        added.CharacterStoryScopeId = before.ScopeId;
        Assert.Empty(added.Attachments);

        var after = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.Equal(before.ScopeId, after.ScopeId);
        Assert.Equal(before.Scenes.ToArray(), after.Scenes.Take(2).ToArray());
        var copy = after.Scenes[2];
        Assert.Equal(added.MessageId, copy.Id);
        Assert.Equal(copy.Id, copy.RevisionId);
        Assert.NotEqual(before.Scenes[0].RevisionId, copy.RevisionId);
        Assert.Equal(before.Scenes[0] with { Id = copy.Id, RevisionId = copy.RevisionId }, copy);
        var stillAfter = Assert.IsType<ChatAttachment>(
            ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, amended.MessageId).Still);
        static object StillIdentity(ChatAttachment image) =>
            (image.Id, image.LocalPath, image.FileName, image.MediaType, image.SizeBytes, image.MediaJobId);
        Assert.Equal(StillIdentity(storedStill), StillIdentity(stillAfter));
        Assert.Null(ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, copy.RevisionId).Still);
        Assert.NotNull(ChatCharacterReferencePolicy.SceneClipState(chat, amended.MessageId!, still, digest));
        Assert.Null(ChatCharacterReferencePolicy.SceneClipState(chat, copy.RevisionId, still, digest));
        Assert.Same(narration, ChatCharacterReferencePolicy.ActiveNarration(chat, originalTarget));
        Assert.Null(ChatCharacterReferencePolicy.ActiveNarration(chat, ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 3)!));
        Assert.Contains(clip.Reply, chat.Messages);
    }

    [Fact]
    public void Scene_duplicate_refuses_stale_titles_foreign_boards_busy_work_saved_resume_and_full_capacity()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        var start = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "The lighthouse");
        var first = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Run");
        var before = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.MissingScene, (string?)null),
            ChatCharacterReferencePolicy.PrepareSceneDuplicate(chat, before, 2, pin, digest, null));
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard, (string?)null),
            ChatCharacterReferencePolicy.PrepareSceneDuplicate(ConversationBranching.Duplicate(chat), before, 1, pin, digest, null));
        var resume = Assert.IsType<StoryRenderResumeTicket>(
            ChatCharacterReferencePolicy.SelectStoryRenderResume(chat, before, pin, digest, 1, nextOnly: true, Limit));
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.HasResume, (string?)null),
            ChatCharacterReferencePolicy.PrepareSceneDuplicate(chat, before, 1, pin, digest, resume));

        var running = Action(chat, "render", role: "assistant");
        running.CharacterStorySceneId = first.MessageId;
        running.IsStreaming = true;
        chat.Messages.Add(running);
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.Busy, (string?)null),
            ChatCharacterReferencePolicy.PrepareSceneDuplicate(chat, before, 1, pin, digest, null));
        chat.Messages.Remove(running);

        var retitle = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryEdit, "Pier renamed | Dawn | Run");
        retitle.CharacterStoryScopeId = start.MessageId;
        retitle.CharacterStorySceneId = first.MessageId;
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.ChangedBoard, (string?)null),
            ChatCharacterReferencePolicy.PrepareSceneDuplicate(chat, before, 1, pin, digest, null));
        for (int i = 1; i < ChatCharacterReferencePolicy.MaximumScenes; i++)
            AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Beach | Noon | Walk").CharacterStoryScopeId = start.MessageId;
        var full = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        int messageCount = chat.Messages.Count;
        Assert.Equal((ChatCharacterReferencePolicy.SceneDuplicateAdmission.FullBoard, (string?)null),
            ChatCharacterReferencePolicy.PrepareSceneDuplicate(chat, full, 1, pin, digest, null));
        Assert.Equal(messageCount, chat.Messages.Count);
        Assert.Equal(ChatCharacterReferencePolicy.MaximumScenes, ChatCharacterReferencePolicy.ReadStoryboard(chat)!.Scenes.Count);
    }

    [Fact]
    public void Close_preserves_active_work_and_the_exact_saved_resume()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "The lighthouse");
        var scene = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Pier | Dawn | Run");
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var ticket = Assert.IsType<StoryRenderResumeTicket>(
            ChatCharacterReferencePolicy.SelectStoryRenderResume(chat, board, pin, digest, 1, nextOnly: true, Limit));
        Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.HasResume,
            ChatCharacterReferencePolicy.AdmitIdleStoryboardChange(chat, board, pin, digest, ticket));
        Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.Allowed,
            ChatCharacterReferencePolicy.AdmitIdleStoryboardChange(chat, board, pin, new string('B', 64), ticket));

        var active = Action(chat, "render", role: "assistant");
        active.CharacterStorySceneId = scene.MessageId;
        active.IsStreaming = true;
        chat.Messages.Add(active);
        Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.Busy,
            ChatCharacterReferencePolicy.AdmitIdleStoryboardChange(chat, board, pin, digest, ticket));
        Assert.Equal(ChatCharacterReferencePolicy.StoryboardChangeAdmission.ChangedBoard,
            ChatCharacterReferencePolicy.AdmitIdleStoryboardChange(ConversationBranching.Duplicate(chat), board, pin, digest, ticket));
    }

    [Theory]
    [InlineData("Undo the last storyboard move.", true)]
    [InlineData("Annulla l’ultimo spostamento dello storyboard", true)]
    [InlineData("Explain how to undo the last storyboard move", false)]
    public void Undo_move_is_an_exact_local_story_command(string text, bool expected)
    {
        var turn = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(expected ? ChatCharacterReferencePolicy.Story : null, turn.Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal).Action);
        if (expected) Assert.Equal("undo-move", ChatCharacterReferencePolicy.ParseStoryCommand(turn.Prompt).Operation);
    }

    [Fact]
    public void Undo_move_after_reopening_restores_exact_order_and_preserves_the_scene_revision_and_media()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        string scope = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "Story").MessageId!;
        string a = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "A | Dawn | Run").MessageId!;
        string b = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "B | Noon | Walk").MessageId!;
        string c = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "C | Dusk | Stop").MessageId!;
        var revised = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryEdit, "A | Dawn on the pier | Run");
        revised.CharacterStorySceneId = a;
        revised.CharacterStoryScopeId = scope;
        ChatAttachment image = CreateImage();
        AddStoryRender(chat, pin, digest, revised.MessageId!, image, "retained-image");
        var move = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryMove, "3");
        move.CharacterStorySceneId = a;
        move.CharacterStoryScopeId = scope;

        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var moved = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(new[] { b, c, a }, moved.Scenes.Select(scene => scene.Id));
        Assert.Equal(move.MessageId, moved.UndoMove!.MoveId);
        ChatMessage Undo(string targetedScope, string targetedMove)
        {
            var record = AddStoryRecord(reopened, ChatCharacterReferencePolicy.StoryUndoMove, "Undo the last storyboard move");
            record.CharacterStoryScopeId = targetedScope;
            record.CharacterStorySceneId = a;
            record.CharacterStoryMoveId = targetedMove;
            return record;
        }
        Undo(Guid.NewGuid().ToString("N"), move.MessageId!);
        Undo(scope, Guid.NewGuid().ToString("N"));
        Assert.Equal(new[] { b, c, a }, ChatCharacterReferencePolicy.ReadStoryboard(reopened)!.Scenes.Select(scene => scene.Id));
        var undo = Undo(scope, move.MessageId!);
        reopened.Messages.Add(move); // A replayed move receipt is not a new user operation.
        var restored = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(new[] { a, b, c }, restored.Scenes.Select(scene => scene.Id));
        Assert.Null(restored.UndoMove);
        Assert.Equal(revised.MessageId, restored.Scenes[0].RevisionId);
        Assert.Contains(reopened.Messages.SelectMany(message => message.Attachments), item => item.LocalPath == image.LocalPath);
        Assert.True(ChatCharacterReferencePolicy.IsLocalTurn(undo));
        Assert.True(ChatCharacterReferencePolicy.IsStoryTurn(undo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Later_edit_invalidates_pending_undo_and_legacy_unscoped_move_is_not_undoable(bool scoped)
    {
        Conversation chat = new();
        chat.Messages.Add(Action(chat, "pin", CreateImage(), new string('A', 64)));
        string scope = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryStart, "Story").MessageId!;
        string a = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "A | Dawn | Run").MessageId!;
        string b = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "B | Noon | Walk").MessageId!;
        var move = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryMove, "2");
        move.CharacterStorySceneId = a;
        if (scoped) move.CharacterStoryScopeId = scope;
        var moved = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.Equal(scoped, moved.UndoMove is not null);
        Assert.Equal(new[] { b, a }, moved.Scenes.Select(scene => scene.Id));
        var edit = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryEdit, "B | Sunset | Walk");
        edit.CharacterStorySceneId = b;
        edit.CharacterStoryScopeId = scope;
        var undo = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryUndoMove, "Undo the last storyboard move");
        undo.CharacterStoryScopeId = scope;
        undo.CharacterStorySceneId = a;
        undo.CharacterStoryMoveId = move.MessageId;
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(chat)!.UndoMove);
        Assert.Equal(new[] { b, a }, ChatCharacterReferencePolicy.ReadStoryboard(chat)!.Scenes.Select(scene => scene.Id));
    }

    [Fact]
    public void Story_start_refuses_implicit_replacement_and_neither_route_replaces_during_a_scene_job()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        chat.Messages.Add(Action(chat, "pin", CreateImage(), digest));
        var empty = ChatCharacterReferencePolicy.ReadStoryboard(chat);
        Assert.Null(empty);
        Assert.Equal(ChatCharacterReferencePolicy.StoryStartAdmission.Allowed,
            ChatCharacterReferencePolicy.AdmitStoryboardStart(chat, empty, allowReplace: false));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        var scene = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run");
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.Equal(ChatCharacterReferencePolicy.StoryStartAdmission.ExistingBoard,
            ChatCharacterReferencePolicy.AdmitStoryboardStart(chat, board, allowReplace: false));
        Assert.Equal(ChatCharacterReferencePolicy.StoryStartAdmission.Allowed,
            ChatCharacterReferencePolicy.AdmitStoryboardStart(chat, board, allowReplace: true));

        var running = Action(chat, "render", role: "assistant");
        running.CharacterStorySceneId = scene.MessageId;
        running.IsStreaming = true;
        chat.Messages.Add(running);
        Assert.Equal(ChatCharacterReferencePolicy.StoryStartAdmission.Busy,
            ChatCharacterReferencePolicy.AdmitStoryboardStart(chat, board, allowReplace: false));
        Assert.Equal(ChatCharacterReferencePolicy.StoryStartAdmission.Busy,
            ChatCharacterReferencePolicy.AdmitStoryboardStart(chat, board, allowReplace: true));
        Assert.True(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, board));
    }

    [Theory]
    [InlineData("Add storyboard scene: Pier | At sunrise on the pier | Run to the boat.", true)]
    [InlineData("Aggiungi una scena allo storyboard: Pier | At sunrise on the pier | Run to the boat.", true)]
    [InlineData("How do I add storyboard scene: Pier | On the pier | Run?", false)]
    [InlineData("Add storyboard scene: Pier | On the pier", false)]
    [InlineData("Add storyboard scene: Pier |  | Run", false)]
    [InlineData("Add storyboard scene: Pier | On the pier | Run | Extra", false)]
    [InlineData("Add storyboard scene: Pier | At sunrise\nOn the pier | Run", false)]
    public void Add_scene_in_normal_chat_requires_all_fields_and_a_pin(string input, bool accepted)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: true);
        Assert.Equal(accepted ? ChatCharacterReferencePolicy.Story : null, route.Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: false).Action);
        if (!accepted) return;
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal("scene", command.Operation);
        Assert.Equal("Pier | At sunrise on the pier | Run to the boat.", command.Text);
    }

    [Fact]
    public void Scoped_append_only_appears_in_the_current_board_and_reopens_as_the_last_scene()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        chat.Messages.Add(Action(chat, "pin", CreateImage(), digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        string pier = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run").MessageId!;
        var before = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var append = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryScene, "Boat | On the boat | Row");
        append.CharacterStoryScopeId = Guid.NewGuid().ToString("N");
        Assert.True(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, before));

        append.CharacterStoryScopeId = before.ScopeId;
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var updated = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(new[] { pier, append.MessageId }, updated.Scenes.Select(scene => scene.Id));
        Assert.Equal(append.MessageId, updated.Scenes[1].RevisionId);
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(reopened, before));
        Assert.DoesNotContain(ConversationBranching.Duplicate(reopened).Messages, ChatCharacterReferencePolicy.IsStoryTurn);
    }

    [Theory]
    [InlineData("Move storyboard scene 2 to position 1.", true)]
    [InlineData("Sposta la scena 2 dello storyboard in posizione 1", true)]
    [InlineData("Move storyboard scene 2 to position 1?", false)]
    [InlineData("Do not move storyboard scene 2 to position 1", false)]
    [InlineData("Move storyboard scene 0 to position 1", false)]
    [InlineData("Sposta la scena 2 dello storyboard in posizione 13", false)]
    public void Scene_move_requires_an_exact_command_and_current_chat_pin(string input, bool accepted)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: true);
        Assert.Equal(accepted ? ChatCharacterReferencePolicy.Story : null, route.Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse(input, RouterService.Classify(input), hasPin: false).Action);
        if (!accepted) return;
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal("move", command.Operation);
        Assert.Equal(2, command.Number);
        Assert.Equal(1, command.Destination);
    }

    [Fact]
    public void Scoped_move_ignores_stale_scope_and_preserves_scene_revisions_after_reopening()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        string pier = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run").MessageId!;
        string boat = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row").MessageId!;
        ChatAttachment boatImage = CreateImage();
        AddStoryRender(chat, pin, digest, boat, boatImage, "boat");

        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var move = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryMove, "1");
        move.CharacterStorySceneId = boat;
        move.CharacterStoryScopeId = Guid.NewGuid().ToString("N");
        Assert.True(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, board));

        move.CharacterStoryScopeId = board.ScopeId;
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var reordered = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.Equal(new[] { boat, pier }, reordered.Scenes.Select(scene => scene.Id));
        Assert.Equal(boat, reordered.Scenes[0].RevisionId);
        Assert.Equal(boatImage.Id, ChatCharacterReferencePolicy.ChooseVideoStill(reopened, Limit, boat).Still?.Id);
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(reopened, board));
        Assert.DoesNotContain(ConversationBranching.Duplicate(reopened).Messages, ChatCharacterReferencePolicy.IsStoryTurn);
    }

    [Fact]
    public void Storyboard_reopens_in_order_only_in_the_current_chat_and_pin_epoch()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        chat.Messages.Add(Action(chat, "pin", CreateImage(), digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        ChatMessage pier = AddStoryRecord(chat, "story-scene", "Pier | At sunrise on the pier | Run to the boat");
        ChatMessage boat = AddStoryRecord(chat, "story-scene", "Boat | On the little boat | Row away");
        AddStoryRecord(chat, "story-summary", "The lighthouse and its scenes", role: "assistant");
        chat.Messages.Add(new ChatMessage { Content = "ordinary text" });

        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var board = ChatCharacterReferencePolicy.ReadStoryboard(reopened);
        Assert.NotNull(board);
        Assert.Equal("The lighthouse", board.Title);
        Assert.Equal(new[] { pier.MessageId, boat.MessageId }, board.Scenes.Select(scene => scene.Id));
        Assert.Equal("At sunrise on the pier", board.Scenes[0].Still);
        Assert.Equal("Row away", board.Scenes[1].Motion);
        var copy = ConversationBranching.Duplicate(chat);
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(copy));
        Assert.DoesNotContain(copy.Messages, ChatCharacterReferencePolicy.IsStoryTurn);
        Assert.Single(DesktopChatWireHistory.Select(chat.Messages, continueFinalMessage: false));
        chat.Messages.Add(Action(chat, "pin", CreateImage(), digest));
        Assert.Null(ChatCharacterReferencePolicy.ReadStoryboard(chat));
    }

    [Fact]
    public void Scene_video_refuses_other_scenes_and_an_unverified_latest_attempt_for_the_selected_scene()
    {
        Conversation chat = new();
        ChatAttachment pin = CreateImage();
        string digest = new('A', 64);
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        string pier = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run").MessageId!;
        string boat = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row").MessageId!;

        ChatAttachment pierImage = CreateImage();
        AddStoryRender(chat, pin, digest, pier, pierImage, "pier");
        AddStoryRender(chat, pin, digest, boat, CreateImage(), "boat");
        Assert.Equal(pierImage.Id, ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, pier).Still?.Id);
        Assert.Null(ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, Guid.NewGuid().ToString("N")).Still);
        AddStoryRender(chat, pin, digest, pier, CreateImage(), "new-pier", null);
        Assert.Null(ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, pier).Still);
        Assert.NotNull(ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, boat).Still);
    }

    [Fact]
    public void Reorder_and_title_only_edits_keep_media_but_changed_prompts_invalidate_only_that_scene()
    {
        Conversation chat = new();
        ChatAttachment pin = CreateImage();
        string digest = new('A', 64);
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        string pier = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run").MessageId!;
        string boat = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row").MessageId!;
        ChatAttachment pierImage = CreateImage();
        ChatAttachment boatImage = CreateImage();
        AddStoryRender(chat, pin, digest, pier, pierImage, "pier");
        AddStoryRender(chat, pin, digest, boat, boatImage, "boat");

        ChatMessage clipRequest = Action(chat, "video", pierImage, digest);
        ChatMessage clipReply = Action(chat, "video-render", role: "assistant");
        clipRequest.CharacterStorySceneId = clipReply.CharacterStorySceneId = pier;
        ChatMediaJobReconciler.BeginStep(clipReply, "video", chainVideoPending: false);
        ChatMediaJobReconciler.SetJobId(clipReply, "clip");
        ChatMediaJobReconciler.ApplyCompleted(clipReply, new ChatAttachment { MediaType = "video/mp4" }, "clip", "scene");
        chat.Messages.AddRange([clipRequest, clipReply]);

        AddStoryRecord(chat, "story-move", "1").CharacterStorySceneId = boat;
        AddStoryRecord(chat, "story-edit", "Pier renamed | On the pier | Run").CharacterStorySceneId = pier;
        var moved = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.Equal(new[] { boat, pier }, moved.Scenes.Select(scene => scene.Id));
        Assert.Equal(pier, moved.Scenes[1].RevisionId);
        Assert.Equal("Pier renamed", moved.Scenes[1].Title);
        var original = ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, moved.Scenes[1].RevisionId);
        Assert.Equal(pierImage.Id, original.Still?.Id);
        Assert.Equal(ChatMediaJobReconciler.Completed, ChatCharacterReferencePolicy.SceneClipState(chat, pier, original.Still, original.Digest));

        ChatMessage edit = AddStoryRecord(chat, "story-edit", "Pier renamed | On the pier at dusk | Run");
        edit.CharacterStorySceneId = pier;
        var updated = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.Equal(pier, updated.Scenes[1].Id);
        Assert.Equal(edit.MessageId, updated.Scenes[1].RevisionId);
        Assert.Null(ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, updated.Scenes[1].RevisionId).Still);
        Assert.Null(ChatCharacterReferencePolicy.SceneClipState(chat, updated.Scenes[1].RevisionId, null, null));
        Assert.Equal(boatImage.Id, ChatCharacterReferencePolicy.ChooseVideoStill(chat, Limit, updated.Scenes[0].RevisionId).Still?.Id);

        clipReply.MediaJobState = ChatMediaJobReconciler.Failed;
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(chat, clipReply, Limit).Plan);
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        Assert.Equal(edit.MessageId, ChatCharacterReferencePolicy.ReadStoryboard(reopened)!.Scenes[1].RevisionId);
        Assert.DoesNotContain(ConversationBranching.Duplicate(chat).Messages, ChatCharacterReferencePolicy.IsStoryTurn);
    }

    [Fact]
    public async Task Clip_preflight_verifies_actual_order_exact_bytes_and_emits_no_paths()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        string first = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run").MessageId!;
        string second = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row").MessageId!;
        ChatAttachment pier = CreateImage();
        ChatAttachment boat = CreateImage();
        AddStoryRender(chat, pin, digest, first, pier, "pier");
        AddStoryRender(chat, pin, digest, second, boat, "boat");
        var firstClip = AddStoryClip(chat, first, pier, digest, suffix: 1);
        var secondClip = AddStoryClip(chat, second, boat, digest, suffix: 2);
        AddStoryRecord(chat, "story-move", "1").CharacterStorySceneId = second;

        var manifest = await ChatCharacterReferencePolicy.BuildClipManifestAsync(chat, Limit, _root.FullName, default);
        Assert.Equal("not-run", manifest.Assembly);
        Assert.Equal(new[] { second, first }, manifest.Clips.Select(clip => clip.SceneId));
        Assert.Equal(new[] { 1, 2 }, manifest.Clips.Select(clip => clip.Order));
        Assert.Equal(secondClip.Reply.CharacterReferenceDigest, manifest.Clips[0].Sha256);
        Assert.Equal(firstClip.Reply.MediaJobId, manifest.Clips[1].JobId);
        Assert.DoesNotContain(_root.FullName, JsonSerializer.Serialize(manifest));
        var foreign = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(ConversationBranching.Duplicate(chat), Limit, _root.FullName, default));
        Assert.Equal("empty", foreign.Code);
        var wrongPath = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(chat, Limit, Path.Combine(_root.FullName, "other"), default));
        Assert.Equal("path", wrongPath.Code);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(chat, Limit, _root.FullName, cts.Token));

        byte[] replacement = File.ReadAllBytes(secondClip.Clip.LocalPath);
        replacement[^1]++;
        File.WriteAllBytes(secondClip.Clip.LocalPath, replacement);
        var changed = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(chat, Limit, _root.FullName, default));
        Assert.Equal(("changed", 1), (changed.Code, changed.Order));

        var edit = AddStoryRecord(chat, "story-edit", "Pier | Different scene | Run");
        edit.CharacterStorySceneId = first;
        var stale = await Assert.ThrowsAsync<ChatCharacterReferencePolicy.StoryClipCheckException>(() =>
            ChatCharacterReferencePolicy.BuildClipManifestAsync(chat, Limit, _root.FullName, default));
        Assert.Equal(("missing", 2), (stale.Code, stale.Order));
    }

    private (ChatMessage Reply, ChatAttachment Clip) AddStoryClip(Conversation chat, string id, ChatAttachment still,
        string digest, byte suffix)
    {
        byte[] bytes = [0, 0, 0, 12, 102, 116, 121, 112, 105, 115, 111, suffix];
        string path = Path.Combine(_root.FullName, Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllBytes(path, bytes);
        ChatAttachment clip = new() { LocalPath = path, MediaType = "video/mp4", SizeBytes = bytes.Length };
        ChatMessage request = Action(chat, "video", still, digest);
        ChatMessage reply = Action(chat, "video-render", role: "assistant", digest: Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
        request.CharacterStorySceneId = reply.CharacterStorySceneId = id;
        string jobId = Guid.NewGuid().ToString("N");
        ChatMediaJobReconciler.BeginStep(reply, "video", chainVideoPending: false);
        ChatMediaJobReconciler.SetJobId(reply, jobId);
        ChatMediaJobReconciler.ApplyCompleted(reply, clip, jobId, "scene");
        chat.Messages.AddRange([request, reply]);
        return (reply, clip);
    }

    [Fact]
    public void Batch_render_only_advances_unfinished_stages_and_never_queues_over_a_running_job()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        string first = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run").MessageId!;
        AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row");
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var scene = board.Scenes[0];
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Image,
            ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, scene, Limit));

        ChatAttachment still = CreateImage();
        AddStoryRender(chat, pin, digest, first, still, "pier");
        chat.Messages[^2].Content = scene.Still;
        chat.Messages[^2].CharacterStoryScopeId = chat.Messages[^1].CharacterStoryScopeId = board.ScopeId;
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Video,
            ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, scene, Limit));
        var clip = AddStoryClip(chat, first, still, digest, suffix: 1);
        chat.Messages[^2].Content = scene.Motion;
        chat.Messages[^2].CharacterStoryScopeId = clip.Reply.CharacterStoryScopeId = board.ScopeId;
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Verify,
            ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, scene, Limit));
        clip.Reply.MediaJobState = ChatMediaJobReconciler.Running;
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Busy,
            ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, board.Scenes[1], Limit));
        foreach (string? uncertain in new string?[] { null, ChatMediaJobReconciler.Failed, ChatMediaJobReconciler.Cancelled })
        {
            clip.Reply.MediaJobState = uncertain;
            Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous,
                ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, scene, Limit));
        }
        chat.Messages.RemoveAt(chat.Messages.Count - 1); // The submitted clip request has no reply.
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous,
            ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, scene, Limit));
        chat.Messages.RemoveAt(chat.Messages.Count - 1);
        ChatMessage imageReply = chat.Messages[^1];
        imageReply.MediaJobState = ChatMediaJobReconciler.Failed;
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous,
            ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, scene, Limit));
        chat.Messages.RemoveAt(chat.Messages.Count - 1); // The submitted still request has no reply.
        Assert.Equal(ChatCharacterReferencePolicy.SceneRenderStage.Ambiguous,
            ChatCharacterReferencePolicy.NextSceneRenderStage(chat, board, scene, Limit));
    }

    [Fact]
    public void Explicit_resume_binds_the_original_bounded_choice_to_same_chat_pin_and_render_inputs()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, "story-start", "The lighthouse");
        string pier = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run").MessageId!;
        string boat = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row").MessageId!;
        AddStoryRecord(chat, "story-scene", "Rescue | On the beach | Wave");
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var ticket = Assert.IsType<StoryRenderResumeTicket>(
            ChatCharacterReferencePolicy.SelectStoryRenderResume(chat, board, pin, digest, 2, nextOnly: false, Limit));
        Assert.Equal(new[] { pier, boat }, ticket.AllowedRevisions);
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var sameBoard = ChatCharacterReferencePolicy.ReadStoryboard(reopened)!;
        Assert.True(ChatCharacterReferencePolicy.MatchesStoryRenderResume(reopened, sameBoard, pin, digest, ticket));
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryRenderResume(reopened, sameBoard, CreateImage(), digest, ticket));
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryRenderResume(reopened, sameBoard, pin, new string('B', 64), ticket));
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryRenderResume(reopened, sameBoard, pin, digest,
            ticket with { AllowedRevisions = [boat, pier] }));
        ChatMessage retained = Assert.Single(reopened.Messages, message => message.MessageId == pier);
        string previous = retained.Content;
        retained.Content = "Pier | On the pier | Changed motion";
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(reopened, sameBoard));
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryRenderResume(reopened, sameBoard, pin, digest, ticket));
        retained.Content = previous;
        reopened.IsIncognito = true;
        Assert.Null(ChatCharacterReferencePolicy.SelectStoryRenderResume(reopened, sameBoard, pin, digest, 1, nextOnly: true, Limit));
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryRenderResume(reopened, sameBoard, pin, digest, ticket));
        var revision = AddStoryRecord(chat, ChatCharacterReferencePolicy.StoryEdit, "Pier | In dense fog | Stop");
        revision.CharacterStorySceneId = pier;
        revision.CharacterStoryScopeId = board.ScopeId;
        Assert.False(ChatCharacterReferencePolicy.MatchesStoryRenderResume(chat,
            ChatCharacterReferencePolicy.ReadStoryboard(chat)!, pin, digest, ticket));
    }

    [Theory]
    [InlineData("Resume the storyboard render.")]
    [InlineData("Riprendi la generazione dello storyboard.")]
    [InlineData("/character story resume")]
    public void Explicit_resume_in_normal_chat_is_a_local_story_command(string text)
    {
        var parsed = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, parsed.Action);
        Assert.Equal(ChatCharacterReferencePolicy.ResumeStoryboard,
            ChatCharacterReferencePolicy.ParseStoryCommand(parsed.Prompt).Operation);
    }

    [Theory]
    [InlineData("Discard the saved storyboard render.")]
    [InlineData("Scarta la generazione salvata dello storyboard.")]
    [InlineData("/character story discard-resume")]
    public void Explicit_discard_is_a_local_story_command(string text)
    {
        var parsed = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, parsed.Action);
        Assert.Equal(ChatCharacterReferencePolicy.DiscardStoryboardResume,
            ChatCharacterReferencePolicy.ParseStoryCommand(parsed.Prompt).Operation);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("discard-resume other").Operation);
    }

    [Fact]
    public void Batch_snapshot_is_invalidated_by_repin_or_edited_revision_or_order()
    {
        Conversation chat = new();
        string digest = new('A', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        AddStoryRecord(chat, "story-start", "Pier and boat");
        string first = AddStoryRecord(chat, "story-scene", "Pier | On the pier | Run").MessageId!;
        string second = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row").MessageId!;
        var initial = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        Assert.True(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, initial));
        AddStoryRecord(chat, "story-move", "1").CharacterStorySceneId = second;
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, initial));
        var moved = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        AddStoryRecord(chat, "story-edit", "Pier | At dusk on the pier | Run").CharacterStorySceneId = first;
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, moved));
        var revised = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        chat.Messages.Add(Action(chat, "pin", pin, digest));
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(chat, revised));
        Assert.False(ChatCharacterReferencePolicy.MatchesRenderStoryboard(ConversationBranching.Duplicate(chat), initial));
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("current")]
    [InlineData("closed")]
    [InlineData("revised")]
    [InlineData("lost")]
    [InlineData("removed")]
    [InlineData("reopened")]
    [InlineData("wrong-scope")]
    [InlineData("partial-marker")]
    [InlineData("wrong-prompt")]
    public void Ordinary_character_video_after_reopen_requires_the_effective_still_from_the_current_scope(string state)
    {
        Conversation chat = new();
        string pinDigest = new('A', 64), outputDigest = new('B', 64);
        ChatAttachment pin = CreateImage();
        chat.Messages.Add(Action(chat, "pin", pin, pinDigest));
        var old = CreateImage();
        chat.Messages.Add(Action(chat, "edit", pin, pinDigest));
        chat.Messages.Add(CompletedStill(chat, old, "older-unscoped", outputDigest));
        var latest = CreateImage();
        if (state == "ordinary")
        {
            chat.Messages.Add(Action(chat, "edit", pin, pinDigest));
            chat.Messages.Add(CompletedStill(chat, latest, "latest", outputDigest));
        }
        else
        {
            string scope = AddStoryRecord(chat, "story-start", "At sea").MessageId!;
            string scene = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row").MessageId!;
            Assert.Equal(scope, ChatCharacterReferencePolicy.ReadStoryboard(chat)?.ScopeId);
            AddStoryRender(chat, pin, pinDigest, scene, latest, "latest", outputDigest);
            chat.Messages[^2].Content = state == "wrong-prompt" ? "Not the approved scene" : "On the boat";
            chat.Messages[^2].CharacterStoryScopeId = chat.Messages[^1].CharacterStoryScopeId
                = state == "wrong-scope" ? Guid.NewGuid().ToString("N") : state == "partial-marker" ? null : scope;
            if (state is "closed" or "reopened")
            {
                var close = AddStoryRecord(chat, "story-close", "close");
                close.CharacterStoryScopeId = scope;
                if (state == "reopened")
                {
                    var reopen = AddStoryRecord(chat, "story-reopen", "reopen");
                    reopen.CharacterStoryScopeId = scope;
                    reopen.CharacterStoryLifecycleParentId = close.MessageId;
                    reopen.CharacterReferenceDigest = pinDigest;
                }
            }
            if (state == "removed")
            {
                var remove = AddStoryRecord(chat, "story-remove", "remove");
                remove.CharacterStorySceneId = scene;
                remove.CharacterStoryScopeId = scope;
            }
            if (state == "revised")
                AddStoryRecord(chat, "story-edit", "Boat | On the boat at night | Row").CharacterStorySceneId = scene;
            if (state == "lost")
            {
                AddStoryRecord(chat, "story-start", "A different story");
                AddStoryRecord(chat, "story-scene", "Antarctica | On the ice | Walk");
            }
        }
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var chosen = ChatCharacterReferencePolicy.ChooseOrdinaryCharacterVideoStill(reopened, Limit);
        bool expected = state is "ordinary" or "current" or "reopened";
        Assert.Equal(expected ? latest.Id : null, chosen.Still?.Id);
        Assert.Equal(expected ? outputDigest : null, chosen.Digest);
    }

    [Fact]
    public void Ordinary_character_video_after_reopen_keeps_a_proven_motion_only_still()
    {
        Conversation chat = ChatStoryboardMotionStillReuseTests.CreateStory(_root.FullName);
        var board = ChatCharacterReferencePolicy.ReadStoryboard(chat)!;
        var prior = board.Scenes[0];
        var original = ChatCharacterReferencePolicy.ChooseActiveStoryboardStill(chat, Limit, prior.RevisionId, board.ScopeId);
        Conversation saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var proof = ChatCharacterReferencePolicy.ReviewWholeSceneStillReuse(chat, saved, board, 1, prior with { Motion = "Dolly" },
            Limit, source => ChatCharacterReferencePolicy.IsManagedSource(source, _root.FullName, _root.FullName));
        Assert.NotNull(proof);
        var edit = AddStoryRecord(chat, "story-edit", $"{prior.Title} | {prior.Still} | Dolly");
        edit.CharacterStorySceneId = prior.Id;
        edit.CharacterStoryScopeId = board.ScopeId;
        edit.CharacterStoryStillParentRevisionId = proof.ParentRevision;
        edit.CharacterStoryStillReuseReceipt = proof.Anchor;
        edit.CharacterReferenceDigest = proof.PinDigest;
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        Assert.Equal(edit.MessageId, ChatCharacterReferencePolicy.ReadStoryboard(reopened)!.Scenes[0].RevisionId);
        var current = ChatCharacterReferencePolicy.ChooseOrdinaryCharacterVideoStill(reopened, Limit);
        Assert.NotNull(current.Still);
        Assert.Equal(original.Still!.Id, current.Still.Id);
        Assert.Equal(original.Digest, current.Digest);
    }

    private static ChatMessage AddStoryRecord(Conversation chat, string action, string content, string role = "user")
    {
        ChatMessage message = Action(chat, action, role: role);
        message.Content = content;
        ConversationBranching.EnsureMessageId(message);
        chat.Messages.Add(message);
        return message;
    }

    private static void AddStoryRender(Conversation chat, ChatAttachment pin, string digest, string sceneId,
        ChatAttachment image, string jobId, string? outputDigest = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")
    {
        ChatMessage request = Action(chat, "edit", pin, digest);
        ChatMessage render = CompletedStill(chat, image, jobId, outputDigest);
        request.CharacterStorySceneId = render.CharacterStorySceneId = sceneId;
        chat.Messages.AddRange([request, render]);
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

    [Theory]
    [InlineData("Narrate storyboard scene 2 with voice IF_SARA: One line.", 2, "if_sara", "One line.")]
    [InlineData("Narra la scena 3 dello storyboard con la voce im_nicola: Una riga: poi l’alba.", 3, "im_nicola", "Una riga: poi l’alba.")]
    [InlineData("/character story narrate-voice 1 af_heart An ordinary line.", 1, "af_heart", "An ordinary line.")]
    public void Story_narration_can_select_one_named_local_voice(string prompt, int scene, string voice, string text)
    {
        var route = ChatCharacterReferencePolicy.Parse(prompt, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal("narrate", command.Operation);
        Assert.Equal(scene, command.Number);
        Assert.Equal(voice, command.Voice);
        Assert.Equal(text, command.Text);
    }

    [Theory]
    [InlineData("Narrate storyboard scene 2: At dawn, the boat reached the shore.", 2, "At dawn, the boat reached the shore.")]
    [InlineData("Narra la scena 3 dello storyboard: Finalmente piovve.", 3, "Finalmente piovve.")]
    [InlineData("/character story narrate 1 The sun rose.", 1, "The sun rose.")]
    public void Explicit_local_narration_is_routed_to_one_scene_with_the_exact_script(string text, int scene, string script)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal("narrate", command.Operation);
        Assert.Equal(scene, command.Number);
        Assert.Equal(script, command.Text);
    }

    [Theory]
    [InlineData("Narrate storyboard scene 2 with voice ../if_sara: line.")]
    [InlineData("Narrate storyboard scene 2 with voice if_sara,im_nicola: line.")]
    [InlineData("Narra la scena 2 dello storyboard con la voce -local: line.")]
    [InlineData("Narra la scena 2 dello storyboard con la voce if_sara:")]
    [InlineData("Narrate storyboard scene 2 with voice if_sara: line one\nline two")]
    [InlineData("Narrate storyboard scene 0: One line.")]
    [InlineData("Narra la scena 13 dello storyboard: La nave partì.")]
    [InlineData("Narrate storyboard scene 2:")]
    [InlineData("Narrate storyboard scene 2: line one\nline two")]
    [InlineData("/character story narrate 2")]
    public void Malformed_narration_does_not_fall_through_to_a_new_chat_or_media_job(string text)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
    }

    [Fact]
    public void Generated_narration_can_only_fill_an_empty_current_scene_in_the_same_saved_conversation()
    {
        Conversation chat = new();
        chat.Messages.Add(Action(chat, "pin", CreateImage(), new string('A', 64)));
        AddStoryRecord(chat, "story-start", "At sea");
        string scene = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row").MessageId!;
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!;
        Assert.True(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, gaming: false));
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, gaming: true));
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(ConversationBranching.Duplicate(chat), target, gaming: false));

        ChatMessage attached = AddStoryRecord(chat, "story-narration", "attached", role: "assistant");
        attached.CharacterStoryScopeId = target.ScopeId;
        attached.CharacterStorySceneId = target.RevisionId;
        attached.CharacterStoryNarration = new(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 16_000, 1);
        Assert.Same(attached, ChatCharacterReferencePolicy.ActiveNarration(chat, target));
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, gaming: false));

        AddStoryRecord(chat, "story-edit", "Boat | On the boat at night | Row").CharacterStorySceneId = scene;
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, gaming: false));
        Assert.True(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(
            chat, ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!, gaming: false));
    }

    [Theory]
    [InlineData("Replace narration for storyboard scene 2: One line.", 2, null, "One line.")]
    [InlineData("Replace narration for storyboard scene 2 with voice IF_SARA: Dawn: at sea.", 2, "if_sara", "Dawn: at sea.")]
    [InlineData("Sostituisci la narrazione della scena 3 dello storyboard con la voce im_nicola: All’alba.", 3, "im_nicola", "All’alba.")]
    [InlineData("/character story narration-replace 1 One line.", 1, null, "One line.")]
    [InlineData("/character story narration-replace-voice 1 af_heart One line.", 1, "af_heart", "One line.")]
    public void Explicit_narration_replacement_preserves_operation_scene_voice_and_line(
        string prompt, int scene, string? voice, string line)
    {
        var route = ChatCharacterReferencePolicy.Parse(prompt, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal("narration-replace", command.Operation);
        Assert.Equal(scene, command.Number);
        Assert.Equal(voice, command.Voice);
        Assert.Equal(line, command.Text);
    }

    [Theory]
    [InlineData("Replace narration for storyboard scene 0: One line.")]
    [InlineData("Replace narration for storyboard scene 2 with voice ../if_sara: One line.")]
    [InlineData("Replace narration for storyboard scene 2:")]
    [InlineData("Replace narration for storyboard scene 2: First\nSecond")]
    [InlineData("/character story narration-replace-voice 1 invalid.voice One line.")]
    public void Malformed_narration_replacement_refuses_without_falling_through_to_another_route(string prompt)
    {
        var route = ChatCharacterReferencePolicy.Parse(prompt, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
    }

    [Fact]
    public void Narration_replacement_cannot_follow_a_stale_receipt_or_a_changed_scene()
    {
        Conversation chat = new();
        chat.Messages.Add(Action(chat, "pin", CreateImage(), new string('A', 64)));
        AddStoryRecord(chat, "story-start", "At sea");
        string scene = AddStoryRecord(chat, "story-scene", "Boat | On the boat | Row").MessageId!;
        var target = ChatCharacterReferencePolicy.MakeNarrationTarget(chat, 1)!;
        Assert.Null(ChatCharacterReferencePolicy.CaptureNarrationReplacement(chat, target));

        ChatMessage attached = Attach();
        var replacement = Assert.IsType<ChatCharacterReferencePolicy.NarrationReplacement>(
            ChatCharacterReferencePolicy.CaptureNarrationReplacement(chat, target));
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, false));
        Assert.True(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, false, replacement));
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, true, replacement));
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(
            ConversationBranching.Duplicate(chat), target, false, replacement));
        Assert.Same(attached, ChatCharacterReferencePolicy.ActiveNarration(chat, target));

        attached.CharacterStoryNarration = replacement.Receipt with { };
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, false, replacement));
        attached.CharacterStoryNarration = replacement.Receipt;
        ChatMessage competing = Attach();
        Assert.Same(competing, ChatCharacterReferencePolicy.ActiveNarration(chat, target));
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, false, replacement));

        var next = ChatCharacterReferencePolicy.CaptureNarrationReplacement(chat, target)!;
        AddStoryRecord(chat, "story-edit", "Boat | On the boat at night | Row").CharacterStorySceneId = scene;
        Assert.False(ChatCharacterReferencePolicy.MayWriteGeneratedNarration(chat, target, false, next));

        ChatMessage Attach()
        {
            ChatMessage marker = AddStoryRecord(chat, "story-narration", "attached", role: "assistant");
            marker.CharacterStoryScopeId = target.ScopeId;
            marker.CharacterStorySceneId = target.RevisionId;
            marker.CharacterStoryNarration = new(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 16_000, 1);
            return marker;
        }
    }

    [Fact]
    public void Narration_limits_do_not_truncate_text_or_reinterpret_ordinary_discussion()
    {
        foreach (int length in new[] { 221, 2401 })
        {
            var route = ChatCharacterReferencePolicy.Parse("Narrate storyboard scene 2: " + new string('a', length), RouteKind.ChatNormal);
            Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
            Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        }
        var discussion = ChatCharacterReferencePolicy.Parse("Can you suggest how to narrate storyboard scene 2?", RouteKind.ChatNormal);
        Assert.Null(discussion.Action);
        Assert.Equal("narration", ChatCharacterReferencePolicy.ParseStoryCommand("narration 2").Operation);
    }

    [Theory]
    [InlineData("Export the storyboard with narration.")]
    [InlineData("Esporta lo storyboard con narrazione.")]
    public void Narrated_export_alias_never_requests_a_silent_montage(string text)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal("assemble-narrated", ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt).Operation);
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: false).Action);
    }

    [Theory]
    [InlineData("Detach narration from storyboard scene 2.")]
    [InlineData("Scollega la narrazione dalla scena 2 dello storyboard.")]
    public void Normal_chat_detach_selects_the_exact_scene_without_starting_synthesis(string text)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal("narration-clear", command.Operation);
        Assert.Equal(2, command.Number);
    }

}
