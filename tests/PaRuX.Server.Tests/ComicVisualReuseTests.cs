using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ComicVisualReuseTests
{
    [Theory]
    [InlineData("Reuse the image description from comic panel 1 in panel 2 with this visual change: side angle", true, 1, 2)]
    [InlineData("Riusa la descrizione dell’immagine della vignetta 1 nella vignetta 2 con questa modifica visiva: da sinistra", true, 1, 2)]
    [InlineData("Riusa la descrizione dell'immagine della vignetta 1 del fumetto nella vignetta 2 con questa modifica visiva: da sinistra", true, 1, 2)]
    [InlineData("Reuse the image description from comic panel 1 in panel 2 with this visual change: ", false, 1, 2)]
    [InlineData("Reuse the image description from comic panel 13 in panel 2 with this visual change: side angle", false, 13, 2)]
    [InlineData("Reuse the image description from comic panel 2 in panel 2 with this visual change: side angle", false, 2, 2)]
    [InlineData("Reuse the image description from comic panel 1 in panel 2", false, 0, 0)]
    [InlineData("Reuse the image description from comic panel 1 or 2 in panel 3 with this visual change: side angle", false, 0, 0)]
    public void Bilingual_explicit_visual_reuse_stays_in_literal_editing(string text, bool valid, int from, int to)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.Equal(valid, command.Valid);
        Assert.Equal(from, command.Count);
        Assert.Equal(to, command.ReuseVisualPromptIn);
        Assert.True(command.EditsPanels);
        Assert.True(command.RevisesSavedDraft);
        Assert.False(command.RevisesText);
        Assert.Null(command.CopyCaptionTo);
    }

    [Fact]
    public void Copies_the_exact_visual_base_plus_the_explicit_change_without_changing_other_text()
    {
        var draft = Draft();
        var updated = Assert.IsType<ComicStoryDraft>(ComicVisualReuse.Prepare(draft, 1, 2, "Side angle."));
        Assert.NotSame(draft.Panels, updated.Panels);
        Assert.Equal(draft.Title, updated.Title);
        Assert.Equal(draft.Narrative, updated.Narrative);
        Assert.Equal(draft.Continuity, updated.Continuity);
        Assert.Equal(draft.Panels[0], updated.Panels[0]);
        Assert.Equal(draft.Panels[2], updated.Panels[2]);
        Assert.Equal(new ComicStoryPanel(2, "Destination caption.", "A red scarf at the dock.; Side angle."), updated.Panels[1]);
        Assert.Equal("A small boat.", draft.Panels[1].ImagePrompt);
    }

    [Theory]
    [InlineData(1, 2, "")]
    [InlineData(1, 2, "...")]
    [InlineData(1, 1, "Side angle.")]
    [InlineData(1, 4, "Side angle.")]
    [InlineData(1, 2, "A red scarf at the dock.")]
    [InlineData(1, 2, "New night view.")]
    [InlineData(1, 2, "More\u2028words")]
    public void No_empty_same_panel_duplicate_or_nonliteral_direction(int source, int target, string direction) =>
        Assert.Null(ComicVisualReuse.Prepare(Draft(), source, target, direction));

    [Fact]
    public void Combined_limit_rejects_without_truncating()
    {
        var draft = Draft();
        draft.Panels[0] = draft.Panels[0] with { ImagePrompt = new string('a', 359) };
        Assert.True(draft.IsValid(3));
        Assert.Null(ComicVisualReuse.Prepare(draft, 1, 2, "b"));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("unrelated caption", false)]
    [InlineData("attached media in suffix", false)]
    [InlineData("retired draft", false)]
    [InlineData("same id alias", false)]
    [InlineData("different reference", false)]
    [InlineData("private predecessor", false)]
    public void Candidate_revision_matches_only_the_exact_predecessor_and_text_change(string change, bool accepted)
    {
        var (prior, live, priorId, requestId, revisionId) = Pair();
        var revision = live.Messages[^1];
        switch (change)
        {
            case "unrelated caption": revision.ComicStory!.Panels[0] = revision.ComicStory!.Panels[0] with { Caption = "Unreviewed." }; break;
            case "attached media in suffix": revision.Attachments.Add(new ChatAttachment { FileName = "fixture.png" }); break;
            case "retired draft": prior.Messages.Add(new ChatMessage
                { Role = "assistant", CharacterReferenceAction = StoryComicDraft, CharacterReferenceOwnerId = prior.Id, ComicStory = Draft() }); break;
            case "same id alias": prior.Messages.Add(new ChatMessage { Role = "user", MessageId = priorId.ToUpperInvariant() }); break;
            case "different reference": revision.CharacterStoryLifecycleParentId = Guid.NewGuid().ToString("N"); break;
            case "private predecessor": prior.IsIncognito = true; break;
        }
        Assert.Equal(accepted, ComicVisualReuse.MatchesSuffix(live, prior, priorId, 1, 2, "Side angle.", requestId, revisionId));
        if (accepted)
        {
            var old = Assert.IsType<ComicStoryDraft>(ComicPreviousDraft.Resolve(live, revision, requireUnchangedPinEvent: true));
            var undo = Assert.IsType<ComicStoryDraft>(ComicPreviousDraft.RestorePanelField(revision.ComicStory, old, 2, ComicPanelField.ImagePrompt));
            Assert.True(ComicStoryChat.MatchesRequestDraft(old, undo));
        }
    }

    [Fact]
    public void Normal_chat_literal_edit_requires_read_only_checkpoint_and_guarded_save_before_publication()
    {
        string source = Read("ChatSession.ComicPanelEdit.cs");
        int prepared = source.IndexOf("HistoryStore.NamedStoryboardCheckpoint? visualCheckpoint", StringComparison.Ordinal);
        int commit = source.IndexOf("HistoryStore.SaveComicVisualReuse", StringComparison.Ordinal);
        int emit = source.LastIndexOf("MessageAdded?.Invoke(revision)", StringComparison.Ordinal);
        Assert.True(prepared >= 0 && commit > prepared && emit > commit);
        Assert.Contains("readOnly: true", source[prepared..commit]);
        Assert.Contains("MatchesNamedStoryboardEditableHistory", source[prepared..commit]);
        Assert.Contains("owner.Messages.Remove(revision)", source[commit..emit]);
        Assert.Contains("Existing images are unchanged; a new image would require an explicit render.", source);
        Assert.Contains("ComicStoryChat.ParseVisualPromptReuse(text)", Read("ChatSession.cs"));
        string store = Read("HistoryStore.cs");
        int save = store.IndexOf("internal static bool SaveComicVisualReuse", StringComparison.Ordinal);
        int next = store.IndexOf("internal static bool SaveComicStoryboardAppend", save, StringComparison.Ordinal);
        Assert.True(save >= 0 && next > save);
        string exact = store[save..next];
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)", exact);
        Assert.Contains("retainSupersededPath: false, confirmExactWrite: ownsWrite", exact);
    }

    internal static (Conversation Prior, Conversation Candidate, string PriorId, string RequestId, string RevisionId) Pair()
    {
        var prior = new Conversation();
        string draftId = new('a', 32), requestId = new('b', 32), revisionId = new('c', 32);
        prior.Messages.Add(new ChatMessage
        {
            Role = "assistant", CharacterReferenceAction = StoryComicDraft, CharacterReferenceOwnerId = prior.Id, MessageId = draftId,
            ComicStory = Draft(), Attachments = [new() { FileName = "earlier.png" }]
        });
        var candidate = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(prior))!;
        candidate.Messages.Add(new ChatMessage { Role = "user", CharacterReferenceAction = StoryComicDiscussion,
            CharacterReferenceOwnerId = candidate.Id, MessageId = requestId, Content = "Reuse visual direction." });
        candidate.Messages.Add(new ChatMessage { Role = "assistant", CharacterReferenceAction = StoryComicDraft,
            CharacterReferenceOwnerId = candidate.Id, MessageId = revisionId, CharacterStoryPromptEditId = draftId,
            ComicStory = ComicVisualReuse.Prepare(Draft(), 1, 2, "Side angle.") });
        return (prior, candidate, draftId, requestId, revisionId);
    }

    private static ComicStoryDraft Draft() => new("Lighthouse", "A quiet bay.", "Red scarf.",
        [new(1, "Source caption.", "A red scarf at the dock."), new(2, "Destination caption.", "A small boat."),
         new(3, "Other caption.", "A red scarf at the dock.; New night view.")]);

    private static string Read(string file)
    {
        string path = Path.Combine("src", "PaRuX.App", "Services", file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
