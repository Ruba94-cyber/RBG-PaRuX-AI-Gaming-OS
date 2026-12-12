using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelDiscussionTests
{
    [Theory]
    [InlineData("Parliamo della vignetta due: Come cambia il tono?", 2, "Come cambia il tono?")]
    [InlineData("Discuss comic panel 1: Could it be clearer?", 1, "Could it be clearer?")]
    public void Question_targets_one_panel_without_changing_it(string text, int ordinal, string question)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.True(command.Valid);
        Assert.True(command.Discuss);
        Assert.False(command.RevisesSavedDraft);
        Assert.Equal(ordinal, command.DiscussPanel);
        Assert.Equal(question, command.Text);
    }

    [Theory]
    [InlineData("Discuss comic panel")]
    [InlineData("Discuss comic panel 0: Why?")]
    [InlineData("Discuss comic panel 13: Why?")]
    [InlineData("Parliamo della vignetta 2:")]
    [InlineData("Parliamo della vignetta prima: Test")]
    public void Incomplete_recognized_request_does_not_fall_through(string text)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(text));
        Assert.False(command.Valid);
        Assert.NotNull(command.DiscussPanel);
    }

    [Fact]
    public void Request_must_select_exact_valid_panel_without_other_modes_or_history()
    {
        var draft = new ComicStoryDraft("Railway", "It rained. The train left.", "Same station.",
            [new(1, "The train leaves.", "A dark platform."), new(2, "We wait.", "Empty tracks.")]);
        var request = new ComicStoryRequest(Guid.NewGuid().ToString("N"), "Why?", 2, draft, DiscussPanel: 2);
        Assert.Equal(draft.Panels[1], request.SelectedDiscussionPanel());
        Assert.True(ComicStoryDraftEndpoints.ValidRequest(request));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { DiscussPanel = 3 }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { DiscussDraft = null }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { RecentDiscussion = [] }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { ReviseNarrative = true }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { PanelRevision = new(1, ComicPanelField.Caption) }));
    }
}
