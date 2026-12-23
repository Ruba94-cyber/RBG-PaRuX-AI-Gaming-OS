using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelTextComparisonTests
{
    [Theory]
    [InlineData("Compare the previous text of comic panel 2", 2)]
    [InlineData("Confronta il testo precedente della vignetta 12.", 12)]
    [InlineData("Compare the previous text of comic panel 13.", 0)]
    [InlineData("Confronta il testo precedente della vignetta 02", 0)]
    [InlineData("Compare the previous text of comic panel 2?", 2)]
    [InlineData("  Confronta il testo precedente della vignetta 12!  ", 12)]
    [InlineData("Compare the previous text of comic panel 100?", 0)]
    [InlineData("Confronta il testo precedente della vignetta 2147483648.", 0)]
    [InlineData("Compare the previous text of comic panel 0000000000000000000000000001", 0)]
    public void Exact_local_command_accepts_one_number(string text, int expected) =>
        Assert.Equal(expected, ComicStoryChat.ComparePreviousPanelNumber(text));

    [Theory]
    [InlineData("Can you compare the previous text of comic panel 2?")]
    [InlineData("Compare the previous text of comic panel 2 and then render it")]
    [InlineData("Compare the previous text of comic panel 2 and 3")]
    [InlineData("Compare the previous text of comic panel 100 before deciding?")]
    [InlineData("Confronta il testo precedente della vignetta 2? Poi spiegamelo.")]
    [InlineData("Confronta il testo precedente della vignetta 2\npoi modificala")]
    public void Comparison_never_claims_a_general_chat_request(string text) =>
        Assert.Null(ComicStoryChat.ComparePreviousPanelNumber(text));

    [Fact]
    public void Unpinned_reopened_history_compares_exact_caption_and_prompt_of_only_the_changed_panel()
    {
        var chat = new Conversation();
        var previous = Draft();
        var changed = previous.EditPanelText(2, "The new caption", "Rain hits the pier")!;
        ChatMessage prior = Record(chat, previous);
        ChatMessage current = Record(chat, changed, prior.MessageId);
        string json = System.Text.Json.JsonSerializer.Serialize(chat);
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<Conversation>(json)!;
        ChatMessage saved = reloaded.Messages[^1];
        Assert.Equal(current.MessageId, saved.MessageId);
        Assert.Null(CurrentComicPin(reloaded));
        var before = ComicPreviousDraft.Resolve(reloaded, saved, requireUnchangedPinEvent: true);
        var compare = Assert.IsType<ComicPreviousDraft.PanelTextComparison>(
            ComicPreviousDraft.ComparePanelText(saved.ComicStory, before, 2));
        Assert.Equal(previous.Panels[1], compare.Previous);
        Assert.Equal(changed.Panels[1], compare.Current);
        Assert.Null(ComicPreviousDraft.ComparePanelText(saved.ComicStory, before, 1));
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(reloaded));
    }

    [Fact]
    public void Shape_changes_and_an_intervening_reference_event_are_not_compared_by_ordinal()
    {
        var owner = new Conversation();
        var before = Draft();
        var previous = Record(owner, before);
        var moved = before.MovePanel(2, 1)!;
        Assert.Null(ComicPreviousDraft.ComparePanelText(moved, before, 2));
        Assert.Null(ComicPreviousDraft.ComparePanelText(before.RemovePanel(1), before, 1));
        Assert.Null(ComicPreviousDraft.ComparePanelText(before with { Narrative = "New words." }, before, 2));
        owner.Messages.Add(new ChatMessage { Role = "user", CharacterReferenceAction = Clear,
            CharacterReferenceOwnerId = owner.Id });
        var changed = Record(owner, before.EditPanel(2, ComicPanelField.Caption, "New title")!, previous.MessageId);
        Assert.Null(ComicPreviousDraft.Resolve(owner, changed, requireUnchangedPinEvent: true));
    }

    [Fact]
    public void Composer_intercepts_before_clearing_inputs_and_displays_an_ephemeral_review()
    {
        string view = File.ReadAllText(Source("ChatView.xaml.cs", "Views"));
        int send = view.IndexOf("private void Send()", StringComparison.Ordinal);
        int detect = view.IndexOf("ComicStoryChat.ComparePreviousPanelNumber(slash.stripped)", send, StringComparison.Ordinal);
        int clear = view.IndexOf("_pendingAttachments.Clear();", detect, StringComparison.Ordinal);
        Assert.True(send >= 0 && detect > send && clear > detect);
        string branch = view[detect..view.IndexOf("if (CharacterReferenceFileReview.CheckReferenceNumber", detect, StringComparison.Ordinal)];
        Assert.Contains("owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId)", branch);
        Assert.Contains("ShowPreviousComicPanelComparisonAsync(owner, comicPanelNumber, text)", branch);
        Assert.Contains("return;", branch);
        Assert.DoesNotContain("Clear", branch);
        Assert.DoesNotContain("InputBox.Text =", branch);
        string dialog = File.ReadAllText(Source("ChatView.ComicBrief.cs", "Views"));
        string compare = dialog[..dialog.IndexOf("private async Task ShowComicBriefAsync", StringComparison.Ordinal)];
        Assert.Contains("OwnsComposerVisit(owner, visit)", compare);
        Assert.Contains("await dialog.ShowAsync()", compare);
        Assert.DoesNotContain("RecordStoryNotice", compare);
        Assert.DoesNotContain("MessageAdded", compare);
    }

    [Fact]
    public void Comparison_is_local_before_model_dispatch_and_uses_only_saved_history()
    {
        string session = File.ReadAllText(Source("ChatSession.cs"));
        int route = session.IndexOf("ComicStoryChat.ComparePreviousPanelNumber(text)", StringComparison.Ordinal);
        int discussion = session.IndexOf("TryHandleComicDiscussion(text", StringComparison.Ordinal);
        Assert.True(route >= 0 && discussion > route);
        Assert.Contains("return Task.CompletedTask;", session[route..discussion]);

        string source = File.ReadAllText(Source("ChatSession.ComicDiscussionMode.cs"));
        int begin = source.IndexOf("internal ComicPreviousDraft.PanelTextComparison? ReadPreviouslySavedComicPanel", StringComparison.Ordinal);
        int end = source.IndexOf("internal string? BuildCurrentComicTextBrief", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string read = source[begin..end];
        Assert.Contains("HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)", read);
        Assert.Contains("ComicSavedPanelReview.ComparePreviousPanel(live, saved, target, number)", read);
        string exact = File.ReadAllText(Source("ComicDiscussionMode.cs"));
        Assert.Contains("ComicPreviousDraft.ResolveMarker(live, liveMarker, requireUnchangedPinEvent: true)", exact);
        Assert.Contains("ComicPreviousDraft.ResolveMarker(durable, saved, requireUnchangedPinEvent: true)", exact);
        Assert.Contains("!owner.IsIncognito", read);
        Assert.DoesNotContain("Messages.Add", read);
        Assert.DoesNotContain("HistoryStore.Save", read);
        Assert.DoesNotContain("RenderAsync", read);
    }

    [Fact]
    public void Route_preview_identifies_local_comparison_before_model_classification()
    {
        string view = File.ReadAllText(Source("ChatView.xaml.cs", "Views"));
        int preview = view.IndexOf("private void UpdateRouteLabel()", StringComparison.Ordinal);
        int check = view.IndexOf("ComicStoryChat.ComparePreviousPanelNumber(text)", preview, StringComparison.Ordinal);
        int routing = view.IndexOf("RouterService.Classify(text)", preview, StringComparison.Ordinal);
        Assert.True(preview >= 0 && check > preview && routing > check);
        string branch = view[check..routing];
        Assert.Contains("comicPanel > 0", branch);
        Assert.Contains("!ChatSession.Current.Conversation.IsIncognito", branch);
        Assert.Contains("_pendingAttachments.Count == 0", branch);
        Assert.Contains("Panel text review · local", branch);
        Assert.Contains("Panel review unavailable", branch);
        Assert.Contains("return;", branch);
    }

    private static ComicStoryDraft Draft() => new("Lighthouse", "A beacon shines.", "An old harbor.",
        [new(1, "First", "A boat heads out"), new(2, "Second", "Quiet pier")]);

    private static ChatMessage Record(Conversation owner, ComicStoryDraft draft, string? predecessor = null)
    {
        var row = new ChatMessage
        {
            Role = "assistant", CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = StoryComicDraft,
            MessageId = Guid.NewGuid().ToString("N"), CharacterStoryPromptEditId = predecessor, ComicStory = draft
        };
        owner.Messages.Add(row);
        return row;
    }

    private static string Source(string file, string folder = "Services")
    {
        string relative = Path.Combine("src", "PaRuX.App", folder, file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return Path.Combine(root.FullName, relative);
    }
}
