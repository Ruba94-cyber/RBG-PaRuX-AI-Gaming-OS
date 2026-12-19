using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ComicSavedStoryReadingTests
{
    [Theory]
    [InlineData("Show the saved comic story.", true)]
    [InlineData("  mostra la storia salvata del fumetto!  ", true)]
    [InlineData("Show the saved comic story and explain the ending.", false)]
    [InlineData("Mostra la storia salvata del fumetto\nPoi riscrivila.", false)]
    [InlineData("What does ‘show the saved comic story’ do?", false)]
    public void Whole_message_reading_does_not_consume_discussion(string text, bool expected) =>
        Assert.Equal(expected, ComicStoryChat.IsSavedStoryReading(text));

    [Theory]
    [InlineData("exact", true)]
    [InlineData("narrative drift", false)]
    [InlineData("panel drift", false)]
    [InlineData("later revision", false)]
    [InlineData("private live", false)]
    [InlineData("private durable", false)]
    [InlineData("other chat", false)]
    [InlineData("ambiguous id", false)]
    [InlineData("failed draft", false)]
    public void Exposes_only_detached_ordered_saved_reading_or_nothing(string condition, bool expected)
    {
        var live = new Conversation();
        ComicStoryDraft draft = new("The Lighthouse", "Mara returns at night.", "The same red scarf.",
            [new(1, "The boat approaches.", "Keep image prompt private to the editor."),
             new(2, "The beacon switches on.", "Use the reference image.")]);
        var marker = new ChatMessage
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            CharacterReferenceAction = StoryComicDraft, CharacterReferenceOwnerId = live.Id, ComicStory = draft
        };
        live.Messages.Add(marker);
        var saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(live))!;
        switch (condition)
        {
            case "narrative drift": saved.Messages[0].ComicStory = draft with { Narrative = "A different plot." }; break;
            case "panel drift": saved.Messages[0].ComicStory = draft.EditPanel(2, ComicPanelField.ImagePrompt, "Different.")!; break;
            case "later revision":
                saved.Messages.Add(new ChatMessage { Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
                    CharacterReferenceAction = StoryComicDraft, CharacterReferenceOwnerId = live.Id, ComicStory = draft });
                break;
            case "private live": live.IsIncognito = true; break;
            case "private durable": saved.IsIncognito = true; break;
            case "other chat": saved.Id = Guid.NewGuid().ToString("N"); break;
            case "ambiguous id": saved.Messages.Add(new ChatMessage { MessageId = marker.MessageId!.ToUpperInvariant() }); break;
            case "failed draft": saved.Messages[0].IsError = true; break;
        }
        string before = JsonSerializer.Serialize(live), savedBefore = JsonSerializer.Serialize(saved);
        var reading = ComicSavedPanelReview.ReadStory(live, saved, marker);
        if (expected)
        {
            Assert.NotNull(reading);
            Assert.Equal(draft.Title, reading.Title);
            Assert.Equal(draft.Narrative, reading.Narrative);
            Assert.Equal(draft.Continuity, reading.Continuity);
            Assert.Equal(new[] { "The boat approaches.", "The beacon switches on." }, reading.Captions);
            Assert.DoesNotContain("image prompt", JsonSerializer.Serialize(reading));
            reading.Captions[0] = "Detached.";
        }
        else
            Assert.Null(reading);

        Assert.Equal(before, JsonSerializer.Serialize(live));
        Assert.Equal(savedBefore, JsonSerializer.Serialize(saved));
    }

    [Fact]
    public void Generalist_composer_opens_local_saved_reading_before_other_routes()
    {
        string view = Read("Views", "ChatView.xaml.cs");
        int recognized = view.IndexOf("if (ComicStoryChat.IsSavedStoryReading(slash.stripped))", StringComparison.Ordinal);
        int send = view.IndexOf("var attachments = new List<ChatAttachment>(_pendingAttachments);", StringComparison.Ordinal);
        Assert.True(recognized >= 0 && send > recognized);
        string branch = view[recognized..view.IndexOf("if (ComicStoryChat.CurrentPanelNumber", recognized, StringComparison.Ordinal)];
        Assert.Contains("owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId)", branch);
        Assert.Contains("ShowCurrentComicPanelTextAsync(owner, null, text)", branch);
        Assert.Contains("return;", branch);
        Assert.Contains("|| ComicStoryChat.IsSavedStoryReading(text)", Read("Services", "ChatSession.cs"));
        string service = Read("Services", "ChatSession.ComicDiscussionMode.cs");
        int start = service.IndexOf("ReadCurrentSavedComicStory", StringComparison.Ordinal);
        string read = service[start..service.IndexOf("internal ComicStoryPanel? ReadCurrentSavedComicPanel", start, StringComparison.Ordinal)];
        Assert.Contains("readOnly: true", read);
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", read);
        Assert.Contains("Current() && CaptureComicDraft(target, selection) is not null", read);
        Assert.DoesNotContain("HistoryStore.Save", read);
        string dialog = Read("Views", "ChatView.ComicCurrentPanel.cs");
        Assert.Contains("story.Captions.Select", dialog);
        Assert.Contains("IsTextSelectionEnabled = true", dialog);
        Assert.Contains("Chat_ComicStorySavedReading", dialog);
        Assert.DoesNotContain("SendAsync", dialog);
    }

    private static string Read(string folder, string file)
    {
        string path = Path.Combine("src", "PaRuX.App", folder, file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
