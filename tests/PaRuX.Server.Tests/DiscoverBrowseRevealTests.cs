using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoverBrowseRevealTests
{
    [Fact]
    public void The_first_render_only_expands_one_group_and_keeps_all_pinned_rows()
    {
        var reveal = new DiscoveredBrowseReveal<string>();
        var render = reveal.Begin("model");
        var catalogue = Enumerable.Range(0, 700).ToArray();
        bool Pinned(int row) => row is 390 or 650;
        var chat = reveal.Window("chat", catalogue, Pinned);
        Assert.Equal([0, 1, 2, 3, 4, 5, 390, 650], chat.Visible);
        Assert.Equal(692, chat.HiddenCount);
        Assert.Equal(12, chat.NextRevealCount);
        Assert.True(reveal.TryChange(render, "chat", chat, more: true));
        Assert.False(reveal.TryChange(render, "chat", chat, more: true));
        Assert.Equal(20, reveal.Window("chat", catalogue, Pinned).Visible.Count);
        Assert.Equal(8, reveal.Window("vision", catalogue, Pinned).Visible.Count);
    }

    [Fact]
    public void A_new_render_retires_old_buttons_and_a_different_search_restarts_the_window()
    {
        var reveal = new DiscoveredBrowseReveal<string>();
        var catalogue = Enumerable.Range(0, 100).ToArray();
        object render = reveal.Begin(" chat ");
        var first = reveal.Window("chat", catalogue, _ => false);
        Assert.True(reveal.TryChange(render, "chat", first, more: true));
        var later = reveal.Begin("CHAT");
        Assert.False(reveal.TryChange(render, "chat", first, more: true));
        var expanded = reveal.Window("chat", catalogue, _ => false);
        Assert.Equal(18, expanded.Visible.Count);
        Assert.True(reveal.TryChange(later, "chat", expanded, more: false));
        Assert.Equal(6, reveal.Window("chat", catalogue, _ => false).Visible.Count);
        var latest = reveal.Begin("chat");
        Assert.True(reveal.TryChange(latest, "chat", first, more: true));
        reveal.Begin("different");
        Assert.Equal(6, reveal.Window("chat", catalogue, _ => false).Visible.Count);
    }

    [Fact]
    public void The_pin_predicate_is_sampled_once_per_entry_for_a_consistent_count()
    {
        int calls = 0;
        var catalogue = Enumerable.Range(0, 20).ToArray();
        var result = DiscoveredListWindow.Compute(catalogue, value =>
        {
            calls++;
            return value == 12;
        }, DiscoveredListWindow.DefaultLimit);
        Assert.Equal(20, calls);
        Assert.Equal(7, result.Visible.Count);
        Assert.Equal(13, result.HiddenCount);
    }
}
