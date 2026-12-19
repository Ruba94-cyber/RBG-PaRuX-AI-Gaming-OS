using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class TextStoryboardDiscussionContextTests
{
    private static string Id() => Guid.NewGuid().ToString("N");
    private static readonly TextStoryboardDiscussionContext.Request Request = new(2, "How can the shift in tone work?");

    [Theory]
    [InlineData("Discuss storyboard scene 2: How can the shift in tone work?", "How can the shift in tone work?")]
    [InlineData("Discuti la scena 2 dello storyboard: Come cambia il tono?", "Come cambia il tono?")]
    public void Exact_bilingual_command_captures_question(string command, string question) =>
        Assert.Equal(new TextStoryboardDiscussionContext.Request(2, question), TextStoryboardDiscussionContext.Parse(command));

    [Theory]
    [InlineData("Discuss storyboard scene 02: question")]
    [InlineData("Discuss storyboard scene -2: question")]
    [InlineData("Discuss storyboard scene ٢: question")]
    [InlineData("Discuti la scena dello storyboard: quale movimento?")]
    [InlineData("Discuss storyboard scene 13: question")]
    [InlineData("Discuss storyboard scene 2")]
    [InlineData("Discuss storyboard scene 2: ")]
    [InlineData("Discuti la scena 2 dello storyboard: riga\nsuccessiva")]
    public void Malformed_reserved_command_is_not_an_ordinary_prompt(string command) =>
        Assert.False(Assert.IsType<TextStoryboardDiscussionContext.Request>(TextStoryboardDiscussionContext.Parse(command)).IsValid);

    [Fact]
    public void Invalid_UTF16_and_overlong_question_are_recognized_but_refused()
    {
        foreach (string text in new[] { new string((char)0xd800, 1), new string('a', 601), "Before\u2028After" })
            Assert.False(TextStoryboardDiscussionContext.Parse("Discuss storyboard scene 2: " + text)!.IsValid);
    }

    [Theory]
    [InlineData("How can I discuss storyboard scene 2?")]
    [InlineData("Discuti la scena di questo libro")]
    [InlineData("Discuss storyboard scenes with me")]
    [InlineData("Discuss storyboard scene pacing with me")]
    [InlineData("Discuss storyboard scene composition: where should I use a wide shot?")]
    [InlineData("Discuss storyboard scene transitions and suggest a framework")]
    [InlineData("Discuti la scena finale dello storyboard e poi dimmi cosa ne pensi")]
    [InlineData("Discuti la scena finale dello storyboard: che cosa ti lascia?")]
    [InlineData("Discuti la scena del faro dello storyboard: possiamo parlare del ritmo?")]
    public void Ordinary_chat_remains_unreserved(string command) => Assert.Null(TextStoryboardDiscussionContext.Parse(command));

    [Fact]
    public void Exact_json_reloaded_predecessor_keeps_typed_board_and_scene_labels()
    {
        Conversation owner = Fixture();
        Apply(owner,new("plan-close",""));
        Apply(owner,new("plan-reopen",""));
        Apply(owner,new("edit","Light|A quiet beacon|Tracking right",2));
        var context = Assert.IsType<TextStoryboardDiscussionContext>(TextStoryboardDiscussionContext.Capture(owner, Request));
        var saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        var board = ReadTextStoryboard(saved).Active!;
        Assert.True(context.Matches(saved));
        Assert.Equal((board.ScopeId,board.ReopenedById,board.Scenes[1].Id,board.Scenes[1].RevisionId),
            (context.ScopeId,context.ActivationId,context.SceneId,context.SceneRevision));
        Assert.Equal(("Light","A quiet beacon","Tracking right",Request.Question),(context.Title,context.Still,context.Motion,context.Question));
        Assert.Null(ReadStoryboard(saved));
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("duplicate")]
    [InlineData("undo")]
    [InlineData("insert-edit")]
    [InlineData("insert-undo")]
    public void Discusses_exact_saved_scene_after_supported_editor_operations(string operation)
    {
        Conversation owner = Fixture();
        switch (operation)
        {
            case "insert" or "insert-edit" or "insert-undo":
                Apply(owner, new("insert", "Bridge|Wet planks|Pan right", 2));
                break;
            case "duplicate":
                Apply(owner, new("duplicate", "", 1, 2));
                break;
        }
        var original = ReadTextStoryboard(owner).Active!.Scenes[1];
        if (operation is "undo" or "insert-edit" or "insert-undo")
            Apply(owner, new("edit", "Storm|A rough sea|Tilt down", 2));
        if (operation is "undo" or "insert-undo")
            Apply(owner, new("undo-prompt-edit", ""));
        Conversation saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        var scene = ReadTextStoryboard(saved).Active!.Scenes[1];
        var context = Assert.IsType<TextStoryboardDiscussionContext>(
            TextStoryboardDiscussionContext.Prepare(owner, saved, Request, 3, 3, false));
        Assert.Equal((scene.Id, scene.RevisionId, scene.Title, scene.Still, scene.Motion),
            (context.SceneId, context.SceneRevision, context.Title, context.Still, context.Motion));
        Assert.Equal(operation == "insert-edit" ? "Storm" : original.Title, context.Title);
        if (operation is "undo" or "insert-edit" or "insert-undo")
            Assert.NotEqual(original.RevisionId, context.SceneRevision);
    }

    [Theory]
    [InlineData("rotate-order")]
    [InlineData("new-other-revision")]
    [InlineData("new-chosen-revision")]
    [InlineData("close-reopen")]
    [InlineData("different-owner")]
    [InlineData("private")]
    [InlineData("attachment")]
    [InlineData("duplicate-id")]
    [InlineData("alias-id")]
    [InlineData("incomplete-marker")]
    [InlineData("failed-marker")]
    [InlineData("new-pin")]
    public void Changed_or_ambiguous_context_loses_the_exact_witness(string mutation)
    {
        var owner = Fixture();
        var current = TextStoryboardDiscussionContext.Capture(owner, Request)!;
        switch (mutation)
        {
            case "rotate-order": Apply(owner,new("move","",2,1)); break;
            case "new-other-revision": Apply(owner,new("edit","Pier|More waves|Push in",1)); break;
            case "new-chosen-revision": Apply(owner,new("edit","Light|Sunset|Static",2)); break;
            case "close-reopen": Apply(owner,new("plan-close","")); Apply(owner,new("plan-reopen","")); break;
            case "different-owner": owner.Id = Id(); break;
            case "private": owner.IsIncognito = true; break;
            case "attachment": owner.Messages[^1].Attachments.Add(new ChatAttachment()); break;
            case "duplicate-id": owner.Messages.Add(new ChatMessage { MessageId = current.SceneRevision }); break;
            case "alias-id":
                var scene = owner.Messages[^1];
                scene.MessageId = "abcdef00000000000000000000000001";
                current = TextStoryboardDiscussionContext.Capture(owner, Request)!;
                Assert.NotNull(current);
                owner.Messages.Add(new ChatMessage { MessageId = current.SceneRevision.ToUpperInvariant() });
                break;
            case "incomplete-marker": owner.Messages[^1].IsStreaming = true; break;
            case "failed-marker": owner.Messages[^1].IsError = true; break;
            case "new-pin": owner.Messages.Add(new ChatMessage { Role = "user", MessageId = Id(),
                CharacterReferenceAction = Pin, CharacterReferenceOwnerId = owner.Id, CharacterReferenceDigest = new string('b',64) }); break;
        }
        Assert.False(current.Matches(owner));
    }

    [Fact]
    public void Only_the_exact_discussion_shape_is_intercepted_before_ordinary_chat()
    {
        string chat = Source("ChatSession.cs");
        int send = chat.IndexOf("public Task SendAsync(string text,", StringComparison.Ordinal);
        int exact = chat.IndexOf("TextStoryboardDiscussionContext.Parse(text) is { } storyboardDiscussion", send, StringComparison.Ordinal);
        int routing = chat.IndexOf("RouterService.Classify(text)", send, StringComparison.Ordinal);
        Assert.True(send >= 0 && exact > send && routing > exact);
        Assert.Contains("return DiscussTextStoryboardSceneAsync(storyboardDiscussion, hasAttachments || !string.IsNullOrEmpty(oneShotSkillId));",
            chat[exact..routing]);
        Assert.DoesNotContain("TextStoryboardDiscussionContext", Source("ChatSession.TextStoryboard.cs"));
        string preparation = Source("TextStoryboardDiscussionContext.cs");
        Assert.DoesNotContain("RunTurnAsync", preparation);
        Assert.DoesNotContain("ComicStoryClient", preparation);
        Assert.DoesNotContain("MediaClient", preparation);
    }

    [Fact]
    public void The_preparatory_boundary_refuses_attachments_or_a_retired_visit()
    {
        var owner = Fixture();
        var saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        Assert.NotNull(TextStoryboardDiscussionContext.Prepare(owner, saved, Request, 1, 1, false));
        Assert.Null(TextStoryboardDiscussionContext.Prepare(owner, saved, Request, 1, 2, false));
        Assert.Null(TextStoryboardDiscussionContext.Prepare(owner, saved, Request, 1, 1, true));
        owner.IsIncognito = true;
        Assert.Null(TextStoryboardDiscussionContext.Prepare(owner, saved, Request, 1, 1, false));
    }

    private static string Source(string name)
    {
        string path = Path.Combine("src", "PaRuX.App", "Services", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }

    private static Conversation Fixture()
    {
        var owner = new Conversation();
        Apply(owner,new("plan-start","Coast"));
        Apply(owner,new("scene","Pier|Heavy waves|Push in"));
        Apply(owner,new("scene","Light|A lighthouse|Static"));
        return owner;
    }

    private static void Apply(Conversation owner, StoryCommand command) =>
        owner.Messages.Add(Assert.IsType<TextStoryboardPlanning.Mutation>(TextStoryboardPlanning.Prepare(owner, command, Id())).Marker);
}
