using System.Collections;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>No WinUI, model or process: exact per-turn source selection policy.</summary>
public sealed class ChatDocumentScopeStateTests : IDisposable
{
    private const string Owner = "first-conversation";

    public ChatDocumentScopeStateTests() => ChatDocumentScopeState.BindConversation(Owner);
    public void Dispose() => ChatDocumentScopeState.BindConversation(null);
    [Fact]
    public void Guide_scope_replaces_only_explicit_sources_and_enables_documents()
    {
        try
        {
            ChatDocumentScopeState.SetEnabled(false);
            Assert.True(ChatDocumentScopeState.TryUseExplicitSources(
                new[] { "guide-one", "guide-two", "guide-one" }));
            var selected = ChatDocumentScopeState.ToRequest(Owner);
            Assert.NotNull(selected);
            Assert.True(selected!.Enabled);
            Assert.Equal(new[] { "guide-one", "guide-two" },
                selected.SourceIds.OrderBy(x => x, StringComparer.Ordinal));
        }
        finally { ChatDocumentScopeState.SetEnabled(false); }
    }

    [Fact]
    public void Refused_empty_or_invalid_guide_scope_cannot_broaden_to_all()
    {
        try
        {
            ChatDocumentScopeState.SetEnabled(false);
            Assert.True(ChatDocumentScopeState.TryUseExplicitSources(new[] { "approved" }));
            Assert.False(ChatDocumentScopeState.TryUseExplicitSources(Array.Empty<string>()));
            Assert.False(ChatDocumentScopeState.TryUseExplicitSources(new[] { "invalid\nsource" }));
            Assert.False(ChatDocumentScopeState.TryUseExplicitSources(
                Enumerable.Range(0, 65).Select(i => "guide-" + i).ToArray()));
            Assert.Equal(new[] { "approved" }, ChatDocumentScopeState.ToRequest(Owner)!.SourceIds);
        }
        finally { ChatDocumentScopeState.SetEnabled(false); }
    }
    [Fact]
    public void Guide_scope_publishes_only_the_first_reviewed_snapshot()
    {
        try
        {
            var changing = new RefreshingSelection();
            Assert.True(ChatDocumentScopeState.TryUseExplicitSources(changing));
            Assert.Equal(1, changing.Reads);
            Assert.Equal(new[] { "approved" }, ChatDocumentScopeState.ToRequest(Owner)!.SourceIds);
            Assert.False(ChatDocumentScopeState.TryUseExplicitSources(new[] { " padded " }));
            Assert.Equal(new[] { "approved" }, ChatDocumentScopeState.ToRequest(Owner)!.SourceIds);
        }
        finally { ChatDocumentScopeState.SetEnabled(false); }
    }

    private sealed class RefreshingSelection : IReadOnlyCollection<string>
    {
        public int Count => 1;
        public int Reads { get; private set; }
        public IEnumerator<string> GetEnumerator() { yield return ++Reads == 1 ? "approved" : "later"; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void Unchecking_final_explicit_folder_never_silently_expands_to_all_sources()
    {
        try
        {
            ChatDocumentScopeState.SetEnabled(false);
            Assert.True(ChatDocumentScopeState.TryUseExplicitSources(new[] { "invoice-folder" }));
            Assert.True(ChatDocumentScopeState.Enabled);
            ChatDocumentScopeState.SetSource("invoice-folder", false);
            Assert.False(ChatDocumentScopeState.Enabled);
            Assert.Null(ChatDocumentScopeState.ToRequest(Owner));

            // The user can still explicitly turn document mode back on to use
            // all enabled sources, retaining the original intentional UX.
            ChatDocumentScopeState.SetEnabled(true);
            Assert.Empty(ChatDocumentScopeState.ToRequest(Owner)!.SourceIds);
        }
        finally { ChatDocumentScopeState.SetEnabled(false); }
    }

    [Fact]
    public void Removing_or_disabling_selected_folder_fails_closed_but_surviving_selection_stays_scoped()
    {
        try
        {
            ChatDocumentScopeState.SetEnabled(false);
            Assert.True(ChatDocumentScopeState.TryUseExplicitSources(new[] { "finance", "legal" }));
            Assert.False(ChatDocumentScopeState.Prune(new[] { "legal", "other" }));
            Assert.Equal(new[] { "legal" }, ChatDocumentScopeState.ToRequest(Owner)!.SourceIds);
            Assert.True(ChatDocumentScopeState.Prune(new[] { "other" }));
            Assert.False(ChatDocumentScopeState.Enabled);
            Assert.Null(ChatDocumentScopeState.ToRequest(Owner));
        }
        finally { ChatDocumentScopeState.SetEnabled(false); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Document_scope_never_follows_a_new_or_unowned_conversation(bool useAll)
    {
        if (useAll) ChatDocumentScopeState.SetEnabled(true);
        else Assert.True(ChatDocumentScopeState.TryUseExplicitSources(new[] { "project-a-documents" }));

        Assert.NotNull(ChatDocumentScopeState.ToRequest(Owner));
        Assert.Null(ChatDocumentScopeState.ToRequest("another-conversation"));
        Assert.Null(ChatDocumentScopeState.ToRequest(null));
        Assert.False(ChatDocumentScopeState.BindConversation(Owner));
        Assert.NotNull(ChatDocumentScopeState.ToRequest(Owner));

        Assert.True(ChatDocumentScopeState.BindConversation("another-conversation"));
        Assert.Equal(0, ChatDocumentScopeState.SelectedCount);
        Assert.Null(ChatDocumentScopeState.ToRequest("another-conversation"));
        Assert.Null(ChatDocumentScopeState.ToRequest(Owner));
        Assert.True(ChatDocumentScopeState.TryUseExplicitSources(new[] { "project-b-documents" }));
        Assert.Null(ChatDocumentScopeState.ToRequest(Owner));
        Assert.Equal(new[] { "project-b-documents" }, ChatDocumentScopeState.ToRequest("another-conversation")!.SourceIds);
    }

}
