using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.AgentSkills;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicStoryChatTests
{
    [Theory]
    [InlineData("Creami una storia su un faro con tre immagini a fumetto", 3, "un faro")]
    [InlineData("Creami una storia su un gatto con 12 immagini a fumetto.", 12, "un gatto")]
    [InlineData("Crea una storia su un faro con un immagine a fumetto", 1, "un faro")]
    [InlineData("Create me a story about the moon with five comic panels.", 5, "the moon")]
    [InlineData("Make a story about a train with 2 comic images", 2, "a train")]
    [InlineData("Scrivimi una storia su un faro in quattro vignette", 4, "un faro")]
    [InlineData("Inventami una storia su un gatto con un’immagine a fumetto.", 1, "un gatto")]
    [InlineData("Crea una storia su un gatto con un'immagine a fumetto.", 1, "un gatto")]
    [InlineData("Scrivi una storia su un treno con una vignetta?", 1, "un treno")]
    [InlineData("Write me a story about a night train in five comic panels", 5, "a night train")]
    public void Exact_comic_turn_keeps_the_human_subject_and_count(string request, int count, string subject)
    {
        Assert.Equal(new ComicStoryCommand(subject, count, false, true), ComicStoryChat.Parse(request));
    }

    [Theory]
    [InlineData("Creami una storia su un treno con tredici immagini a fumetto")]
    [InlineData("Create a story about rain with 9999 comic panels")]
    [InlineData("Make a story about a garden with twelve or more comic panels")]
    [InlineData("Scrivimi una storia su un faro in tredici vignette")]
    [InlineData("Write a story about a night train in five or six comic panels")]
    [InlineData("Creami una storia su un treno con quattro immagini a fumetto e pubblicala")]
    [InlineData("Scrivimi una storia su un faro in quattro vignette e pubblicala")]
    public void Unsupported_counts_keep_the_turn_on_the_local_refusal_path(string request) =>
        Assert.False(ComicStoryChat.Parse(request)!.Valid);

    [Fact]
    public void Ordinary_chat_stays_ordinary_and_explicit_local_discussion_is_recognized()
    {
        Assert.Null(ComicStoryChat.Parse("Create an image of a lighthouse"));
        Assert.Null(ComicStoryChat.Parse("Scrivimi una storia su una fumetteria"));
        Assert.Null(ComicStoryChat.Parse("Write me a story about a comic book shop."));
        Assert.Equal(new ComicStoryCommand("Perché torna al faro?", 0, true, true),
            ComicStoryChat.Parse("Parliamo del fumetto: Perché torna al faro?"));
    }

    [Fact]
    public void Exact_panel_json_round_trips_and_refuses_missing_duplicate_out_of_order_or_extra_fields()
    {
        const string exact = """
            {"title":"The lamp","narrative":"The keeper returns to guide a ship home.","continuity":"Same lighthouse and yellow scarf.","panels":[
             {"number":1,"caption":"A storm arrives.","imagePrompt":"A keeper in a yellow scarf watches the sea."},
             {"number":2,"caption":"The ship finds the shore.","imagePrompt":"A ship below the lit lighthouse."}]}
            """;
        var draft = Assert.IsType<ComicStoryDraft>(ComicStoryDraft.Read(exact, 2));
        Assert.Equal("The keeper returns to guide a ship home.", draft.Narrative);
        Assert.Equal(new[] { 1, 2 }, draft.Panels.Select(panel => panel.Number));
        Assert.Null(ComicStoryDraft.Read(exact, 1));
        Assert.Null(ComicStoryDraft.Read(exact.Replace("\"number\":2", "\"number\":1"), 2));
        Assert.Null(ComicStoryDraft.Read(exact.Replace("\"number\":2", "\"evil\":2,\"number\":2"), 2));
        Assert.Null(ComicStoryDraft.Read(exact.Replace("\"number\":2", "\"number\":2,\"number\":2"), 2));
        Assert.Null(ComicStoryDraft.Read(exact.Replace("A ship below the lit lighthouse.", "A keeper in a yellow scarf watches the sea."), 2));
        Assert.False(ComicStoryDraft.ValidLine("bad\ud800", 600));
        Assert.True(ComicStoryDraft.ValidLine("night 🌙", 600));
    }

    [Fact]
    public void The_same_chat_serializes_draft_and_pin_while_ordinary_wire_omits_it()
    {
        var chat = new Conversation();
        var story = new ComicStoryDraft("The lamp", "A keeper lights the lamp and the ship arrives home.", "Same yellow scarf.",
            [new(1, "The light returns.", "Lit lighthouse with the keeper in a yellow scarf.")]);
        var marker = new ChatMessage { Role = "assistant", Content = "Readable comic in this chat",
            CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft,
            CharacterReferenceOwnerId = chat.Id, CharacterStoryLifecycleParentId = "fixture-pin",
            CharacterReferenceDigest = new string('a', 64), ComicStory = story };
        chat.Messages.Add(marker);
        var roundTrip = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(chat))!;
        var restored = Assert.Single(roundTrip.Messages);
        Assert.True(ChatCharacterReferencePolicy.IsLocalTurn(restored));
        Assert.Equal(marker.CharacterStoryLifecycleParentId, restored.CharacterStoryLifecycleParentId);
        Assert.Equal(story.Panels[0], restored.ComicStory!.Panels[0]);
        Assert.Equal(restored.Content, marker.Content);
    }
    [Fact]
    public void Private_comic_subject_draft_and_discussion_are_not_in_chat_wire_or_core_retrieval()
    {
        var chat = new Conversation();
        foreach (string role in new[] { "user", "assistant" })
        foreach (string action in new[] { ChatCharacterReferencePolicy.StoryComicDraft, ChatCharacterReferencePolicy.StoryComicDiscussion })
            chat.Messages.Add(new ChatMessage { Role = role, Content = "forbidden comic keyword", CharacterReferenceAction = action });
        var ordinary = new ChatMessage { Role = "user", Content = "ordinary daylight note" };
        chat.Messages.Add(ordinary);
        Assert.Same(ordinary, Assert.Single(DesktopChatWireHistory.Select(chat.Messages, false)));
        var document = new ConversationDocument { Id = chat.Id, Title = "Fixture", DocumentJson = JsonSerializer.Serialize(chat) };
        Assert.Empty(ChatHistorySearch.Search([document], new("forbidden", new(null, null), false)));
        Assert.Single(ChatHistorySearch.Search([document], new("daylight", new(null, null), false)));
        string context = ConversationContextExtractor.Extract(document.DocumentJson);
        Assert.DoesNotContain("forbidden", context);
        Assert.Contains("ordinary daylight note", context);
    }
}
