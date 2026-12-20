using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class StoryboardTitleSearchTests
{
    [Theory]
    [InlineData("Find storyboard scenes with title containing \"CAFÉ\".", "CAFÉ")]
    [InlineData("Trova scene dello storyboard con titolo contenente «Cafe\u0301».", "Cafe\u0301")]
    [InlineData("Find storyboard scenes with title containing \"unterminated", "")]
    [InlineData("/character story find-scene-titles \"two words\"", "two words")]
    public void Quoted_title_search_is_a_local_command_even_without_a_board(string prompt, string fragment)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var route = Parse(prompt, RouteKind.ChatNormal, hasPin);
            Assert.Equal(Story, route.Action);
            var command = ParseStoryCommand(route.Prompt);
            Assert.Equal(("find-scene-titles", fragment), (command.Operation, command.Text));
        }
    }

    [Theory]
    [InlineData("Can you find storyboard scenes with title containing a pier?")]
    [InlineData("Find storyboard scenes with title containing \"pier\"?")]
    [InlineData("Find storyboard scenes with title containing a pier in this example")]
    public void An_ordinary_question_or_unquoted_prose_is_not_intercepted(string prompt) =>
        Assert.Null(Parse(prompt, RouteKind.ChatNormal, hasPin: true).Action);

    [Fact]
    public void Matching_titles_are_original_text_at_current_positions_and_do_not_mutate_history()
    {
        var owner = PinnedStory();
        var boardBefore = ReadStoryboard(owner)!;
        Add(owner, StoryMove, "1", boardBefore.ScopeId, boardBefore.Scenes[2].Id);
        var board = ReadStoryboard(owner)!;
        string original = JsonSerializer.Serialize(owner);
        var durable = Clone(owner);
        Assert.Equal(new[] { (1, "Old Cafe\u0301"), (2, "Café north") },
            FindSavedStoryboardSceneTitles(owner, durable, board, "CAFÉ"));
        Assert.Empty(FindSavedStoryboardSceneTitles(owner, durable, board, "cafe")!);
        Assert.Empty(FindSavedStoryboardSceneTitles(owner, durable, board, "needle")!);
        Assert.Equal(original, JsonSerializer.Serialize(owner));
        Assert.Equal(original, JsonSerializer.Serialize(durable));
    }

    [Theory]
    [InlineData("foreign conversation")]
    [InlineData("private")]
    [InlineData("repinned")]
    [InlineData("stale live board")]
    [InlineData("reordered durable board")]
    [InlineData("invalid fragment")]
    public void A_stale_or_unverifiable_search_does_not_show_even_a_partial_list(string reason)
    {
        var owner = PinnedStory();
        var durable = Clone(owner);
        var board = ReadStoryboard(owner)!;
        string query = "CAFÉ";
        switch (reason)
        {
            case "foreign conversation": durable.Id = Id(); break;
            case "private": durable.IsIncognito = true; break;
            case "repinned": durable.Messages[0].MessageId = Id(); break;
            case "stale live board": Add(owner, StoryMove, "1", board.ScopeId, board.Scenes[2].Id); break;
            case "reordered durable board": Add(durable, StoryMove, "1", board.ScopeId, board.Scenes[2].Id); break;
            case "invalid fragment": query = ""; break;
        }
        Assert.Null(FindSavedStoryboardSceneTitles(owner, durable, board, query));
    }

    [Fact]
    public void Pinned_or_text_boards_use_only_local_dispatch_and_pinned_results_recheck_the_checkpoint()
    {
        string session = Source("ChatSession.cs");
        Assert.Contains("IsStoryboardTitleSearchCommand(character.Prompt)", session);
        Assert.Contains("SearchSavedStoryboardTitles(boardOwner, boardVisit, board, command.Text)", session);
        string method = session.Split("private void SearchSavedStoryboardTitles(", StringSplitOptions.None)[1]
            .Split("private async Task SendCharacterStoryAsync(", StringSplitOptions.None)[0];
        Assert.Contains("ConversationRevision == visit && !owner.IsIncognito", method);
        Assert.Contains("CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)?.Identity != checkpoint.Identity", method);
        Assert.Contains("FindSavedStoryboardSceneTitles(owner, checkpoint.Conversation, board, fragment)", method);
        Assert.Contains("persist: false", method);
        Assert.DoesNotContain("HistoryStore.Save", method);
        Assert.DoesNotContain("RunTurn", method);
        Assert.DoesNotContain("Render", method);
        Assert.Contains("command.Operation is FindTextStoryboardScenes or FindStoryboardScenes", Source("ChatSession.TextStoryboard.cs"));
    }

    private static Conversation PinnedStory()
    {
        var owner = new Conversation();
        owner.Messages.Add(new()
        {
            Role = "user", MessageId = Id(), CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceAction = Pin, CharacterReferenceDigest = new string('a', 64),
            Attachments = [new() { LocalPath = "reference.png", FileName = "reference.png", SizeBytes = 80 }]
        });
        string scope = Add(owner, StoryStart, "After the storm");
        Add(owner, StoryScene, "Café north | Pier | Dawn", scope);
        Add(owner, StoryScene, "Market | Café needle only in prompt | Evening", scope);
        Add(owner, StoryScene, "Old Cafe\u0301 | Hill | Night", scope);
        return owner;
    }

    private static Conversation Clone(Conversation conversation) =>
        JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(conversation))!;

    private static string Add(Conversation conversation, string operation, string content, string? scope = null, string? sceneId = null)
    {
        string id = Id();
        conversation.Messages.Add(new()
        {
            Role = "user", MessageId = id, CharacterReferenceOwnerId = conversation.Id, CharacterReferenceAction = operation,
            CharacterStoryScopeId = scope, CharacterStorySceneId = sceneId, Content = content
        });
        return id;
    }

    private static string Id() => Guid.NewGuid().ToString("N");

    private static string Source(string name)
    {
        for (DirectoryInfo? path = new(AppContext.BaseDirectory); path is not null; path = path.Parent)
        {
            string file = Path.Combine(path.FullName, "src", "PaRuX.App", "Services", name);
            if (File.Exists(file)) return File.ReadAllText(file);
        }
        throw new FileNotFoundException(name);
    }
}
