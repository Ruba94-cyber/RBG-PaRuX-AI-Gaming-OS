using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicDraftRouteReviewTests
{
    [Theory]
    [InlineData("Review comic draft routing.", true)]
    [InlineData("Mostra il percorso del modello del fumetto?", true)]
    [InlineData(" review COMIC draft routing ", true)]
    [InlineData("Before you review comic draft routing, write a story.", false)]
    [InlineData("Review comic draft routing then send it", false)]
    [InlineData("Review comic draft routing\n", false)]
    public void Only_the_exact_bilingual_command_is_a_local_review(string command, bool expected) =>
        Assert.Equal(expected, ComicStoryChat.IsDraftRouteReview(command));

    [Fact]
    public void Reopened_manual_revision_does_not_inherit_the_prior_model_or_the_later_ordinary_turn()
    {
        var (owner, _, current) = Build();
        owner.Messages.Add(new() { Role = "assistant", ModelId = "ordinary.gguf", Locality = "local" });
        var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        var target = reopened.Messages.Single(row => row.MessageId == current.MessageId);
        Assert.Null(ComicDraftRouteReview.FromSaved(reopened, current));
        var review = Assert.IsType<ComicDraftRouteReview>(ComicDraftRouteReview.FromSaved(reopened, target));
        Assert.Empty(review.Current.SelectedModel);
        Assert.Null(review.Current.ComicTextRoles);
        Assert.Equal("draft.gguf", review.Previous?.SelectedModel);
        Assert.Equal("text-vulkan", review.Previous?.ComicTextRuntimeBackend);
        Assert.Equal("reasoning", review.Previous?.ComicTextRoles?.RequestedRole);
        Assert.Null(review.Previous?.TokensPerSecond);
        Assert.Equal(3, reopened.Messages.Count);
    }

    [Fact]
    public void A_managed_revision_displays_its_own_model_without_borrowing_prior_backend_or_role()
    {
        var (owner, _, current) = Build();
        current.ModelId = "revision.gguf";
        current.Locality = "local";
        var review = Assert.IsType<ComicDraftRouteReview>(ComicDraftRouteReview.FromSaved(owner, current));
        Assert.Equal("revision.gguf", review.Current.SelectedModel);
        Assert.Null(review.Current.ComicTextRoles);
        Assert.Null(review.Current.ComicTextRuntimeBackend);
        Assert.Equal("draft.gguf", review.Previous?.SelectedModel);
    }

    [Theory]
    [InlineData("private")]
    [InlineData("cross-chat")]
    [InlineData("duplicate current")]
    [InlineData("newer marker")]
    [InlineData("streaming")]
    [InlineData("error")]
    public void Ambiguous_or_nonowned_current_marker_cannot_supply_a_review(string change)
    {
        var (owner, _, current) = Build();
        switch (change)
        {
            case "private": owner.IsIncognito = true; break;
            case "cross-chat": owner.Id = Id(); break;
            case "duplicate current": owner.Messages.Add(new() { MessageId = current.MessageId }); break;
            case "newer marker": owner.Messages.Add(Marker(owner, current.ComicStory!)); break;
            case "streaming": current.IsStreaming = true; break;
            case "error": current.IsError = true; break;
        }
        Assert.Null(ComicDraftRouteReview.FromSaved(owner, current));
    }

    [Theory]
    [InlineData("duplicate prior")]
    [InlineData("changed reference")]
    [InlineData("ownership")]
    [InlineData("unlinked")]
    [InlineData("clear")]
    public void Unproven_previous_marker_does_not_replace_the_current_receipt(string change)
    {
        var (owner, prior, current) = Build();
        switch (change)
        {
            case "duplicate prior": owner.Messages.Add(new() { MessageId = prior.MessageId }); break;
            case "changed reference": prior.CharacterReferenceDigest = new string('b', 64); break;
            case "ownership": prior.CharacterReferenceOwnerId = Id(); break;
            case "unlinked": current.CharacterStoryPromptEditId = null; break;
            case "clear": owner.Messages.Insert(1, new() { Role = "user", CharacterReferenceOwnerId = owner.Id,
                CharacterReferenceAction = ChatCharacterReferencePolicy.Clear }); break;
        }
        var review = Assert.IsType<ComicDraftRouteReview>(ComicDraftRouteReview.FromSaved(owner, current));
        Assert.Empty(review.Current.SelectedModel);
        Assert.Null(review.Previous);
    }

    [Fact]
    public void A_remote_or_unsafe_basename_cannot_claim_a_local_model()
    {
        var (owner, prior, current) = Build();
        prior.ModelId = "private/draft.gguf";
        current.Locality = "remote";
        current.ModelId = "remote.gguf";
        current.ComicTextRuntimeBackend = "text-vulkan";
        var review = Assert.IsType<ComicDraftRouteReview>(ComicDraftRouteReview.FromSaved(owner, current));
        Assert.Empty(review.Current.SelectedModel);
        Assert.Null(review.Current.ComicTextRuntimeBackend);
        Assert.Empty(review.Previous!.SelectedModel);
        Assert.Null(review.Previous.ComicTextRoles);
    }

    [Fact]
    public void Composer_intercepts_the_review_before_transcript_or_model_dispatch()
    {
        string composer = Source("Views", "ChatView.xaml.cs");
        int send = composer.IndexOf("private void Send()", StringComparison.Ordinal);
        int check = composer.IndexOf("if (ComicStoryChat.IsDraftRouteReview(slash.stripped))", send, StringComparison.Ordinal);
        int next = composer.IndexOf("if (ComicStoryChat.ComparePreviousPanelNumber", check, StringComparison.Ordinal);
        Assert.True(send >= 0 && check > send && next > check);
        string guarded = composer[check..next];
        Assert.Contains("owner.IsIncognito || _pendingAttachments.Count != 0 || !string.IsNullOrEmpty(slash.skillId)", guarded);
        Assert.Contains("ShowComicDraftRoutingAsync(owner, text)", guarded);
        Assert.Contains("return;", guarded);
        string session = Source("Services", "ChatSession.cs");
        Assert.Contains("|| ComicStoryChat.IsDraftRouteReview(text)) return Task.CompletedTask;", session);

        string saved = Source("Services", "ChatSession.ComicDiscussionMode.cs");
        Assert.Contains("HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true)", saved);
        string history = Source("Services", "HistoryStore.cs");
        Assert.Contains("using var connection = readOnly ? OpenHistoryInspection() : Open();", history);
        Assert.Contains("OpenHistoryInspection() => OpenExistingHistory(SqliteOpenMode.ReadOnly);", history);
        Assert.Contains("DataSource = AppPaths.DatabaseFile, Mode = mode", history);
        Assert.Contains("HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)", saved);
        Assert.Contains("ComicDraftRouteReview.FromSaved(checkpoint.Conversation, saved)", saved);
        string view = Source("Views", "ChatView.ComicBrief.cs");
        int window = view.IndexOf("private async Task ShowComicDraftRoutingAsync", StringComparison.Ordinal);
        int following = view.IndexOf("private async Task ShowComicBriefAsync", window, StringComparison.Ordinal);
        Assert.True(window >= 0 && following > window);
        string review = view[window..following];
        Assert.Contains("OwnsComposerVisit(owner, visit)", review);
        Assert.Contains("session.ConversationChanged += Retire;", review);
        Assert.Contains("gaming.StateChanged += RetireOnGaming;", review);
        Assert.Contains("does not confirm routing for any panel image or video", review);
        Assert.DoesNotContain("Persist(", review);
        Assert.DoesNotContain("SendAsync(", review);
    }

    private static string Source(string folder, string file)
    {
        for (DirectoryInfo? path = new(AppContext.BaseDirectory); path is not null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "PaRuX.sln")))
                return File.ReadAllText(Path.Combine(path.FullName, "src", "PaRuX.App", folder, file));
        throw new DirectoryNotFoundException("PaRuX source checkout unavailable.");
    }

    private static (Conversation, ChatMessage, ChatMessage) Build()
    {
        var owner = new Conversation { Id = Id() };
        var first = new ComicStoryDraft("A lighthouse", "The light stays on. Boats return safely.",
            "The same stone tower.", [new(1, "A light nearby.", "The tower shines.")]);
        var old = Marker(owner, first);
        old.ModelId = "draft.gguf";
        old.Locality = "local";
        old.ComicTextRuntimeBackend = "text-vulkan";
        old.ComicTextRoles = new("reasoning", "standard", true);
        var latest = Marker(owner, first.EditPanel(1, ComicPanelField.Caption, "A light in the fog.")!);
        latest.CharacterStoryPromptEditId = old.MessageId;
        owner.Messages.Add(old);
        owner.Messages.Add(latest);
        return (owner, old, latest);
    }

    private static ChatMessage Marker(Conversation owner, ComicStoryDraft draft) => new()
    {
        Role = "assistant", MessageId = Id(), ComicStory = draft,
        CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft
    };
    private static string Id() => Guid.NewGuid().ToString("N");
}
