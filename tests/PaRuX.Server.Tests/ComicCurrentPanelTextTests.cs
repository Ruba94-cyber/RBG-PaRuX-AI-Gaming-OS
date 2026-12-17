using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ComicCurrentPanelTextTests
{
    [Theory]
    [InlineData("Show comic panel 1.", 1)]
    [InlineData("Show the comic panel 2!", 2)]
    [InlineData("Mostra la vignetta 3 del fumetto", 3)]
    [InlineData(" mostra la vignetta 12 del fumetto? ", 12)]
    [InlineData("Show comic panel 13", 0)]
    [InlineData("Mostra la vignetta 0 del fumetto", 0)]
    [InlineData("Show comic panel 01", 0)]
    [InlineData("Show comic panel 9999999999999", 0)]
    [InlineData("Show comic panel 2 and explain the lighthouse", null)]
    [InlineData("Mostra la vignetta 2 del fumetto e commentala", null)]
    [InlineData("Discuss comic panel 2", null)]
    [InlineData("Show comic panel II", null)]
    [InlineData("Show comic panel 2\nTell a story", null)]
    public void Whole_message_en_it_recognize_only_the_exact_local_selection(string text, int? expected) =>
        Assert.Equal(expected, ComicStoryChat.CurrentPanelNumber(text));

    [Theory]
    [InlineData("exact", true)]
    [InlineData("outside selection", false)]
    [InlineData("later saved revision", false)]
    [InlineData("live edit", false)]
    [InlineData("malformed live", false)]
    [InlineData("pending saved", false)]
    [InlineData("unrelated saved chat", false)]
    [InlineData("private live", false)]
    [InlineData("private saved", false)]
    [InlineData("malformed latest saved", false)]
    [InlineData("duplicate id", false)]
    [InlineData("alias duplicate id", false)]
    [InlineData("different saved pin", false)]
    public void Only_the_current_exact_saved_panel_text_is_returned(string scenario, bool expected)
    {
        var live = new Conversation();
        ComicStoryDraft draft = new("Lighthouse", "A quiet bay.", "A red scarf.",
            [new(1, "First caption.", "A lighthouse."), new(2, "Second caption.", "A small fishing boat.")]);
        var old = Marker(draft with { Panels = [new(1, "Earlier caption.", "An open bay."), draft.Panels[1]] });
        var latest = Marker(draft);
        latest.MessageId = new string('a', 32);
        live.Messages.Add(old);
        live.Messages.Add(latest);
        var saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(live))!;
        switch (scenario)
        {
            case "later saved revision":
                saved.Messages.Add(Marker(draft with { Title = "A later saved draft" }));
                break;
            case "live edit":
                latest.ComicStory = draft with { Panels = [draft.Panels[0], new(2, "Unsaved edit.", "A small fishing boat.")] };
                break;
            case "malformed live": latest.ComicStory = draft with { Panels = null! }; break;
            case "pending saved": saved.Messages[^1].IsStreaming = true; break;
            case "unrelated saved chat": saved.Id = Guid.NewGuid().ToString("N"); break;
            case "private live": live.IsIncognito = true; break;
            case "private saved": saved.IsIncognito = true; break;
            case "malformed latest saved": saved.Messages[^1].ComicStory = null; break;
            case "duplicate id": live.Messages.Add(new ChatMessage { MessageId = latest.MessageId }); break;
            case "alias duplicate id": saved.Messages.Add(new ChatMessage { MessageId = latest.MessageId!.ToUpperInvariant() }); break;
            case "different saved pin": saved.Messages[^1].CharacterStoryLifecycleParentId = Guid.NewGuid().ToString("N"); break;
        }
        string before = JsonSerializer.Serialize(live);
        string savedBefore = JsonSerializer.Serialize(saved);
        var panel = ComicSavedPanelReview.ReadCurrent(live, saved, latest, scenario == "outside selection" ? 3 : 2);
        Assert.Equal(expected ? draft.Panels[1] : null, panel);
        Assert.Equal(before, JsonSerializer.Serialize(live));
        Assert.Equal(savedBefore, JsonSerializer.Serialize(saved));

        ChatMessage Marker(ComicStoryDraft value) => new()
        {
            Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            CharacterReferenceAction = StoryComicDraft, CharacterReferenceOwnerId = live.Id, ComicStory = value
        };
    }

    [Fact]
    public void Normal_composer_consumes_the_exact_local_command_before_any_provider_and_only_reads()
    {
        string view = Read("Views", "ChatView.xaml.cs");
        int recognized = view.IndexOf("if (ComicStoryChat.CurrentPanelNumber(slash.stripped)", StringComparison.Ordinal);
        int sent = view.IndexOf("var attachments = new List<ChatAttachment>(_pendingAttachments);", StringComparison.Ordinal);
        Assert.True(recognized >= 0 && sent > recognized);
        string branch = view[recognized..view.IndexOf("if (ComicStoryChat.ComparePreviousPanelNumber(slash.stripped)", recognized, StringComparison.Ordinal)];
        Assert.Contains("owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId)", branch);
        Assert.Contains("ShowCurrentComicPanelTextAsync(owner, currentComicPanel, text)", branch);
        Assert.Contains("return;", branch);
        string entry = Read("Services", "ChatSession.cs");
        Assert.Contains("ComicStoryChat.CurrentPanelNumber(text) is not null", entry);
        string review = Read("Services", "ChatSession.ComicDiscussionMode.cs");
        const string read = "internal ComicStoryPanel? ReadCurrentSavedComicPanel";
        string exact = review[review.IndexOf(read, StringComparison.Ordinal)..
            review.IndexOf("internal ComicDraftRouteReview? ReadSavedComicDraftRouting", StringComparison.Ordinal)];
        Assert.Contains("readOnly: true", exact);
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", exact);
        Assert.Contains("Current() && CaptureComicDraft(target, selection) is not null", exact);
        Assert.DoesNotContain("HistoryStore.Save", exact);
        string dialog = Read("Views", "ChatView.ComicCurrentPanel.cs");
        Assert.Contains("panel.Caption", dialog);
        Assert.Contains("panel.ImagePrompt", dialog);
        Assert.Contains("IsTextSelectionEnabled = true", dialog);
        Assert.Contains("OwnsComposerVisit(owner, visit)", dialog);
        Assert.Contains("session.ConversationChanged += Retire", dialog);
        Assert.DoesNotContain("SendAsync", dialog);
        Assert.DoesNotContain("HistoryStore", dialog);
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
