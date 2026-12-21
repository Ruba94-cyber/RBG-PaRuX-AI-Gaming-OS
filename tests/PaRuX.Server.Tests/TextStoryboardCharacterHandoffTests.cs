using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class TextStoryboardCharacterHandoffTests
{
    internal const long Limit = 1024;
    internal static string Id() => Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("Create a character storyboard from this text storyboard.", "Create")]
    [InlineData("Crea uno storyboard del personaggio da questo storyboard testuale", "Create")]
    [InlineData("Create a character storyboard from this text storyboard and render", "Invalid")]
    [InlineData("Create a character storyboard from this text storyboard\n", "Invalid")]
    [InlineData("Create a character storyboard from this text storyboard?", "None")]
    [InlineData("Can I create a character storyboard from this text storyboard?", "None")]
    [InlineData("Show the saved text storyboard", "ReadDraft")]
    [InlineData("Mostra lo storyboard testuale salvato", "ReadDraft")]
    [InlineData("Show scene 2 from the saved text storyboard", "ReadDraftScene")]
    [InlineData("Mostra la scena 2 dello storyboard testuale salvato.", "ReadDraftScene")]
    [InlineData("Show scene 02 from the saved text storyboard", "Invalid")]
    [InlineData("Show scene 13 from the saved text storyboard", "Invalid")]
    public void The_general_composer_has_exact_local_intents(string prompt, string intent) =>
        Assert.Equal(intent, TextStoryboardCharacterHandoff.Parse(prompt).ToString());

    [Fact]
    public void Copies_only_scene_text_into_a_distinct_board_and_retains_explicit_draft_review()
    {
        var owner = Fixture();
        var expected = TextStoryboardCharacterHandoff.Capture(owner, Limit)!;
        Assert.NotNull(expected);
        string before = JsonSerializer.Serialize(owner);
        string scope = Id();
        string[] sceneIds = [Id(), Id()];
        var suffix = TextStoryboardCharacterHandoff.CreateRows(owner, expected, scope, sceneIds, "Synthetic review confirmed")!;
        Assert.All(suffix, row => Assert.Empty(row.Attachments));
        Assert.Equal(new[]{StoryStart, StoryScene, StoryScene, StorySummary}, suffix.Select(row=>row.CharacterReferenceAction));
        Assert.Equal(before, JsonSerializer.Serialize(owner));
        owner.Messages.AddRange(suffix);

        Assert.True(TextStoryboardCharacterHandoff.IsReviewedSuccessor(owner, expected, scope, sceneIds, Limit));
        Assert.Equal(new[]{"Arrival","Departure"}, ReadStoryboard(owner)!.Scenes.Select(scene=>scene.Title));
        Assert.True(TextStoryboardCharacterHandoff.IsHandoffBoard(owner));
        var durable = Copy(owner);
        Assert.True(TextStoryboardCharacterHandoff.MatchesActiveConversion(owner, durable, Limit));
        var draft = ReadTextStoryboard(owner).Active!;
        Assert.Equal(expected.Draft.Scenes, draft.Scenes);
        Assert.Equal(expected.Draft.ScopeId, draft.ScopeId);
        Assert.Equal(draft.Scenes, TextStoryboardPlanning.ReadSavedTextSelection(owner, durable, draft, new("show", ""))!.Value.Scenes);
        int scene = TextStoryboardCharacterHandoff.ReadDraftSceneNumber("Show scene 2 from the saved text storyboard")!.Value;
        Assert.Equal(draft.Scenes[1], Assert.Single(TextStoryboardPlanning.ReadSavedTextSelection(owner, durable, draft,
            new("show-scene", string.Empty, scene))!.Value.Scenes));
        Assert.NotEqual(draft.ScopeId, ReadStoryboard(owner)!.ScopeId);
        Assert.Null(TextStoryboardCharacterHandoff.Capture(owner, Limit));
        Assert.Equal(new[]{SceneRenderStage.Image, SceneRenderStage.Image},
            ReadStoryboardChecklist(owner, ReadStoryboard(owner)!, Limit)!.Select(row=>row.Next));
    }

    [Theory]
    [InlineData("draft-content")]
    [InlineData("draft-activation")]
    [InlineData("pin-bytes")]
    [InlineData("pin-path")]
    [InlineData("closed")]
    [InlineData("reopened")]
    [InlineData("fork")]
    [InlineData("duplicate")]
    [InlineData("wrong-receipt")]
    [InlineData("rewritten-origin")]
    public void A_handoff_never_targets_a_stale_closed_forked_or_different_board(string change)
    {
        var owner = Fixture();
        var review = TextStoryboardCharacterHandoff.Capture(owner, Limit)!;
        Assert.NotNull(review);
        string scope = Id();
        string[] sceneIds = [Id(), Id()];
        owner.Messages.AddRange(TextStoryboardCharacterHandoff.CreateRows(owner, review, scope, sceneIds, "Confirmed")!);
        var saved = Copy(owner);
        var start = saved.Messages.Single(row=>row.MessageId==scope);
        switch(change)
        {
            case "draft-content":
                saved.Messages.First(row => row.CharacterStoryScopeId == review.Draft.ScopeId && row.CharacterReferenceAction == StoryScene).Content =
                    "Altered | Still | Move";
                break;
            case "draft-activation":
                var textClosed = Marker(saved,StoryClose,"close",review.Draft.ScopeId);
                var textOpen = Marker(saved,StoryReopen,"reopen",review.Draft.ScopeId);
                textOpen.CharacterStoryLifecycleParentId = textClosed.MessageId;
                break;
            case "pin-bytes": CurrentComicPin(saved)!.CharacterReferenceDigest = new string('B',64); break;
            case "pin-path": CurrentComicPin(saved)!.Attachments[0].LocalPath="other.png"; break;
            case "closed":
            case "reopened":
                var close = Marker(saved,StoryClose,"close",scope);
                if(change=="reopened")
                {
                    var reopen=Marker(saved,StoryReopen,"reopen",scope);
                    reopen.CharacterStoryLifecycleParentId=close.MessageId;
                    reopen.CharacterReferenceDigest=CurrentComicPin(saved)!.CharacterReferenceDigest;
                    Assert.NotNull(ReadStoryboard(saved)!.ReopenedById);
                }
                else Assert.Null(ReadStoryboard(saved));
                break;
            case "fork": saved.ParentConversationId=Id(); break;
            case "duplicate": saved.Messages.Add(new ChatMessage { MessageId=scope.ToUpperInvariant() }); break;
            case "rewritten-origin": start.Content="A different origin"; break;
            case "wrong-receipt": start.CharacterStoryTextHandoff=start.CharacterStoryTextHandoff! with { PinMessageId=Id() }; break;
        }
        Assert.False(TextStoryboardCharacterHandoff.MatchesActiveConversion(owner, saved, Limit));
    }

    [Theory]
    [InlineData("fork")]
    [InlineData("private")]
    [InlineData("active-pinned")]
    [InlineData("closed-pinned")]
    [InlineData("no-pin")]
    [InlineData("protected-pin")]
    [InlineData("in-progress")]
    public void Review_refuses_incompatible_current_ordinary_history(string scenario)
    {
        var owner=Fixture();
        switch(scenario)
        {
            case "fork": owner.ParentMessageId=Id(); break;
            case "private": owner.IsIncognito=true; break;
            case "active-pinned":
            case "closed-pinned":
                var start=Marker(owner,StoryStart,"Existing board",null);
                if(scenario=="closed-pinned") Marker(owner,StoryClose,"close",start.MessageId);
                break;
            case "no-pin": owner.Messages.Remove(CurrentComicPin(owner)!); break;
            case "protected-pin": CurrentComicPin(owner)!.SwitchedToUncensored=true; break;
            case "in-progress":
                var busy=Marker(owner,Render,"Pending",Id());
                busy.Role="assistant"; busy.CharacterStorySceneId=Id(); busy.IsStreaming=true;
                break;
        }
        Assert.Null(TextStoryboardCharacterHandoff.Capture(owner,Limit));
    }

    [Fact]
    public void The_composer_defaults_to_cancel_and_only_local_confirmed_success_clears_the_draft()
    {
        string dialog = Source("Views/ChatView.TextStoryboardHandoff.cs");
        int confirm = dialog.IndexOf("await dialog.ShowAsync() != ContentDialogResult.Primary", StringComparison.Ordinal);
        int save = dialog.IndexOf("SaveTextCharacterHandoff(prepared, Current)", StringComparison.Ordinal);
        int clear = dialog.IndexOf("ChatDraftCoordinator.Current.ClearDraft(owner.Id)", StringComparison.Ordinal);
        Assert.True(confirm >= 0 && save > confirm && clear > save);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", dialog);
        Assert.Contains("InputBox.TextChanged += RetireOnDraftEdit", dialog);
        Assert.Contains("ConversationChanged += Retire", dialog);
        Assert.DoesNotContain("Submit", dialog);
        string session = Source("Services/ChatSession.TextStoryboard.cs");
        int scoped = session.IndexOf("IsHandoffBoard(owner)", StringComparison.Ordinal);
        int generic = session.IndexOf("if (plan is null && !IsTextStoryboardPrompt(prompt)) return false;", StringComparison.Ordinal);
        Assert.True(scoped >= 0 && generic > scoped);
        Assert.Contains("MatchesActiveConversion(owner, exact.Conversation, CharacterImageLimit)", session[scoped..generic]);
        Assert.Contains("No command was applied.", session[scoped..generic]);
        Assert.Contains("ReadExactTextCharacterDraft(int? scene)", session);
    }

    private static string Source(string name)
    {
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
            if (Path.Combine(root.FullName, "src", "PaRuX.App", name) is { } path && File.Exists(path)) return File.ReadAllText(path);
        throw new FileNotFoundException(name);
    }

    internal static Conversation Fixture()
    {
        var owner = new Conversation();
        foreach(var command in new StoryCommand[]
        {
            new(TextStoryStartCommand,"An evening story"),
            new("scene","Arrival | A red scarf | Walk"),
            new("scene","Departure | The last ferry | Pan"),
        })
        {
            var change=TextStoryboardPlanning.Prepare(owner,command,Id());
            Assert.NotNull(change);
            owner.Messages.Add(change.Marker);
        }
        var pin=Marker(owner,Pin,"Pinned",null);
        pin.CharacterReferenceDigest=new string('A',64);
        pin.Attachments.Add(new ChatAttachment { Id=Id(),FileName="character.png", LocalPath="character.png",
            MediaType="image/png",SizeBytes=80 });
        return owner;
    }

    internal static ChatMessage Marker(Conversation owner,string action,string content,string? scope)
    {
        var row=new ChatMessage { Role="user",Content=content,MessageId=Id(),CharacterReferenceOwnerId=owner.Id,
            CharacterReferenceAction=action,CharacterStoryScopeId=scope };
        owner.Messages.Add(row);
        return row;
    }
    internal static Conversation Copy(Conversation owner) =>
        JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
}
