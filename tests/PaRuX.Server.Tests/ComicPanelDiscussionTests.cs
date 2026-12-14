using System.Text.Json;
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

    [Theory]
    [InlineData(1, "2")]
    [InlineData(3, "2,4")]
    [InlineData(5, "4")]
    public void Discussing_transitions_supplies_only_exact_immediate_neighbor_captions(int selected, string expectedNumbers)
    {
        ComicStoryPanel[] panels = Enumerable.Range(1, 5)
            .Select(i => new ComicStoryPanel(i, $"Caption {i}", $"Visual direction {i}")).ToArray();
        var draft = new ComicStoryDraft("Railway", "Narrative should not be sent.", "The same station.", panels);

        using var rendered = JsonDocument.Parse(
            ComicStoryDraftEndpoints.BuildSelectedPanelDiscussionPrompt("Does the transition make sense?", draft, panels[selected - 1]));
        var root = rendered.RootElement;
        Assert.Equal("Does the transition make sense?", root.GetProperty("question").GetString());
        Assert.Equal("The same station.", root.GetProperty("continuity").GetString());
        Assert.Equal(selected, root.GetProperty("panel").GetProperty("number").GetInt32());
        Assert.Equal($"Visual direction {selected}", root.GetProperty("panel").GetProperty("imagePrompt").GetString());
        Assert.False(root.TryGetProperty("narrative", out _));
        Assert.False(root.TryGetProperty("recentDiscussion", out _));
        var neighbors = root.GetProperty("adjacentCaptions").EnumerateArray().ToArray();
        Assert.Equal(expectedNumbers, string.Join(",", neighbors.Select(value => value.GetProperty("number").GetInt32())));
        Assert.All(neighbors, value =>
        {
            Assert.Equal($"Caption {value.GetProperty("number").GetInt32()}", value.GetProperty("caption").GetString());
            Assert.Equal(2, value.EnumerateObject().Count());
        });
    }

    [Fact]
    public void Single_panel_has_no_adjacent_context()
    {
        var draft = new ComicStoryDraft("Railway", "The train left.", "Same station.", [new(1, "The train leaves.", "A dark platform.")]);
        using var rendered = JsonDocument.Parse(
            ComicStoryDraftEndpoints.BuildSelectedPanelDiscussionPrompt("What happened?", draft, draft.Panels[0]));
        Assert.Empty(rendered.RootElement.GetProperty("adjacentCaptions").EnumerateArray());
    }

    [Fact]
    public void Selected_prompt_keeps_exact_dialogue_without_including_the_story_or_other_visuals()
    {
        var draft = new ComicStoryDraft("Railway", "Narrative should not be sent.", "The same station.",
            [new(1, "The train left.", "Neighbor art."), new(2, "We wait.", "Empty tracks.")]);
        var turn = new ComicStoryDiscussionTurn("Is that the railway keeper?", "Yes, that is the keeper.");
        using var rendered = JsonDocument.Parse(
            ComicStoryDraftEndpoints.BuildSelectedPanelDiscussionPrompt("What did he bring?", draft, draft.Panels[1], [turn]));
        JsonElement dialogue = Assert.Single(rendered.RootElement.GetProperty("recentDiscussion").EnumerateArray());
        Assert.Equal(turn.Question, dialogue.GetProperty("question").GetString());
        Assert.Equal(turn.Reply, dialogue.GetProperty("reply").GetString());
        Assert.DoesNotContain("Narrative should not be sent.", rendered.RootElement.GetRawText());
        Assert.DoesNotContain("Neighbor art.", rendered.RootElement.GetRawText());
    }

    [Fact]
    public void Request_must_select_exact_valid_panel_and_only_bounded_scoped_history()
    {
        var draft = new ComicStoryDraft("Railway", "It rained. The train left.", "Same station.",
            [new(1, "The train leaves.", "A dark platform."), new(2, "We wait.", "Empty tracks.")]);
        var request = new ComicStoryRequest(Guid.NewGuid().ToString("N"), "Why?", 2, draft, DiscussPanel: 2);
        Assert.Equal(draft.Panels[1], request.SelectedDiscussionPanel());
        Assert.True(ComicStoryDraftEndpoints.ValidRequest(request));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { DiscussPanel = 3 }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { DiscussDraft = null }));
        var recent = new ComicStoryDiscussionTurn("What has the keeper brought?", "A lantern.");
        Assert.True(ComicStoryDraftEndpoints.ValidRequest(request with { RecentDiscussion = [recent] }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { RecentDiscussion = [recent, recent, recent, recent] }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { RecentDiscussion = [recent with { Reply = "bad\nline" }] }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { RecentDiscussion = [] }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { ReviseNarrative = true }));
        Assert.False(ComicStoryDraftEndpoints.ValidRequest(request with { PanelRevision = new(1, ComicPanelField.Caption) }));
    }
}
