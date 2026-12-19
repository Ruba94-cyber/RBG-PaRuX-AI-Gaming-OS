using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ComicSavedStoryComparisonTests
{
    [Theory]
    [InlineData("  Compare the current and previous comic story.  ", true)]
    [InlineData("confronta la storia attuale e precedente del fumetto!", true)]
    [InlineData("Compare the current and previous comic story and change it.", false)]
    [InlineData("Confronta la storia attuale e precedente del fumetto\nPoi riscrivila.", false)]
    [InlineData("Show the saved comic story", false)]
    public void Whole_message_review_does_not_consume_discussion_or_current_reading(string text, bool expected) =>
        Assert.Equal(expected, ComicStoryChat.IsSavedStoryComparison(text));

    [Theory]
    [InlineData("exact", 1)]
    [InlineData("panel only", 0)]
    [InlineData("reviewed batch", 2)]
    [InlineData("prior changed", -1)]
    [InlineData("current changed", -1)]
    [InlineData("lineage changed", -1)]
    [InlineData("batch changed", -1)]
    [InlineData("pin event", -1)]
    [InlineData("foreign prior", -1)]
    [InlineData("ambiguous prior id", -1)]
    [InlineData("older lineage target", -1)]
    [InlineData("private live", -1)]
    [InlineData("private durable", -1)]
    [InlineData("failed prior", -1)]
    [InlineData("streaming prior", -1)]
    [InlineData("no revision", -1)]
    public void Compares_only_changed_story_fields_of_the_exact_adjacent_owned_revisions(string condition, int count)
    {
        var live = new Conversation();
        ComicStoryDraft old = new("The Lighthouse", "Mara returns at night.", "Red scarf.",
            [new(1, "The boat approaches.", "Private visual prompt.")]);
        ComicStoryDraft current = condition == "panel only"
            ? old.EditPanel(1, ComicPanelField.Caption, "The boat has landed.")!
            : old with { Narrative = "Mara returns at dawn." };
        if (condition == "reviewed batch") current = current with { Title = "The Harbor" };
        ChatMessage Marker(ComicStoryDraft draft) => new() { Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            CharacterReferenceAction = StoryComicDraft, CharacterReferenceOwnerId = live.Id, ComicStory = draft };
        var first = Marker(old);
        var second = Marker(current);
        second.CharacterStoryPromptEditId = first.MessageId;
        if (condition == "reviewed batch") second.ComicStoryBatchFields = ComicStoryTextChanges.Mask(true, true, false);
        live.Messages.Add(first);
        if (condition == "older lineage target") live.Messages.Add(Marker(old with { Continuity = "Blue scarf." }));
        live.Messages.Add(second);
        var saved = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(live))!;

        switch (condition)
        {
            case "prior changed": saved.Messages[0].ComicStory = old with { Narrative = "Different." }; break;
            case "current changed": saved.Messages[^1].ComicStory = old with { Narrative = "Different." }; break;
            case "lineage changed": saved.Messages[^1].CharacterStoryPromptEditId = Guid.NewGuid().ToString("N"); break;
            case "batch changed": saved.Messages[^1].ComicStoryBatchFields = ComicStoryTextChanges.Mask(true, true, false); break;
            case "pin event":
                saved.Messages.Insert(1, new() { Role = "user", CharacterReferenceAction = Clear,
                    CharacterReferenceOwnerId = live.Id });
                break;
            case "foreign prior": saved.Messages[0].CharacterReferenceOwnerId = Guid.NewGuid().ToString("N"); break;
            case "ambiguous prior id": live.Messages.Add(new() { MessageId = first.MessageId!.ToUpperInvariant() }); break;
            case "private live": live.IsIncognito = true; break;
            case "private durable": saved.IsIncognito = true; break;
            case "failed prior": saved.Messages[0].IsError = true; break;
            case "streaming prior": live.Messages[0].IsStreaming = true; break;
            case "no revision": live.Messages[^1].CharacterStoryPromptEditId = saved.Messages[^1].CharacterStoryPromptEditId = null; break;
        }

        string before = JsonSerializer.Serialize(live), savedBefore = JsonSerializer.Serialize(saved);
        var changes = ComicSavedPanelReview.CompareStoryText(live, saved, second);
        if (count < 0) Assert.Null(changes);
        else
        {
            Assert.NotNull(changes);
            Assert.Equal(count, changes.Length);
            Assert.DoesNotContain("Private visual prompt", JsonSerializer.Serialize(changes));
            if (count > 0)
            {
                Assert.Equal(new ComicSavedPanelReview.StoryTextChange(ComicStoryTextField.Narrative, old.Narrative, current.Narrative), changes[^1]);
                if (count == 2) Assert.Equal(ComicStoryTextField.Title, changes[0].Field);
            }
        }
        Assert.Equal(before, JsonSerializer.Serialize(live));
        Assert.Equal(savedBefore, JsonSerializer.Serialize(saved));
    }

    [Fact]
    public void Generalist_comparison_is_local_and_never_uses_an_ordinary_send()
    {
        string view = Read("Views", "ChatView.xaml.cs");
        int recognized = view.IndexOf("if (ComicStoryChat.IsSavedStoryComparison(slash.stripped))", StringComparison.Ordinal);
        int send = view.IndexOf("var attachments = new List<ChatAttachment>(_pendingAttachments);", StringComparison.Ordinal);
        Assert.True(recognized >= 0 && send > recognized);
        string branch = view[recognized..view.IndexOf("if (ComicStoryChat.IsSavedStoryReading(slash.stripped))", recognized, StringComparison.Ordinal)];
        Assert.Contains("owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId)", branch);
        Assert.Contains("ShowCurrentComicPanelTextAsync(owner, null, text, compareStory: true)", branch);
        Assert.Contains("return;", branch);
        Assert.Contains("|| ComicStoryChat.IsSavedStoryComparison(text)", Read("Services", "ChatSession.cs"));
        string service = Read("Services", "ChatSession.ComicDiscussionMode.cs");
        int start = service.IndexOf("CompareCurrentSavedComicStory", StringComparison.Ordinal);
        string read = service[start..service.IndexOf("internal ComicStoryPanel? ReadCurrentSavedComicPanel", start, StringComparison.Ordinal)];
        Assert.Contains("ComicSavedPanelReview.CompareStoryText", read);
        Assert.Contains("readOnly: true", read);
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", read);
        Assert.Contains("Current() && CaptureComicDraft(target, selection) is not null", read);
        Assert.DoesNotContain("HistoryStore.Save", read);
        string dialog = Read("Views", "ChatView.ComicCurrentPanel.cs");
        Assert.Contains("Chat_ComicSavedStoryComparison", dialog);
        Assert.Contains("IsTextSelectionEnabled = true", dialog);
        Assert.DoesNotContain("SendAsync", dialog);
    }

    [Fact]
    public void Previous_panel_review_uses_the_same_read_only_saved_history_boundary()
    {
        string service = Read("Services", "ChatSession.ComicDiscussionMode.cs");
        int start = service.IndexOf("ReadPreviouslySavedComicPanel(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string previous = service[start..service.IndexOf("ReadCurrentSavedComicStory(", start, StringComparison.Ordinal)];
        Assert.Contains("ReadSavedComicStory(owner", previous);
        Assert.Contains("ComicSavedPanelReview.ComparePreviousPanel(live, saved, target, number)", previous);
        Assert.DoesNotContain("CaptureNamedStoryboardCheckpoint", previous);
        Assert.Contains("CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)", service);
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
