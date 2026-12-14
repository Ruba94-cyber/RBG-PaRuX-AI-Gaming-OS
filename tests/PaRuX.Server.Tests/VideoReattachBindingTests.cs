using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoReattachBindingTests
{
    [Theory]
    [InlineData("p1", "c1", 0)]
    [InlineData("p2", "c2", 1)]
    [InlineData("p1", null, 0)]
    [InlineData("p1", "c2", -1)]
    [InlineData("p1", "foreign", -1)]
    [InlineData("foreign", "c1", -1)]
    [InlineData(null, "c1", -1)]
    [InlineData(" ", "c1", -1)]
    public void Only_a_unique_noncontradictory_clip_is_bound(string? prompt, string? client, int expected)
    {
        Assert.Equal(expected, MediaJobService.FindVideoClipIndex(Plan("p1", "c1", "p2", "c2"), prompt, client));
    }

    [Theory]
    [InlineData("p1", "c1", "p1", "c2")]
    [InlineData("p1", "c1", "p2", "c1")]
    public void Duplicate_observed_identifiers_do_not_choose_a_first_match(
        string prompt1, string client1, string prompt2, string client2)
    {
        Assert.Equal(-1, MediaJobService.FindVideoClipIndex(Plan(prompt1, client1, prompt2, client2), prompt1, client1));
    }

    [Fact]
    public void An_exact_client_can_recover_lost_acknowledgement_without_adopting_a_sibling_prompt()
    {
        MediaJobRecord plan = Plan(null, "c1", "p2", "c2");
        Assert.Equal(0, MediaJobService.FindVideoClipIndex(plan, "observed", "c1"));
        Assert.Equal(-1, MediaJobService.FindVideoClipIndex(plan, "p2", "c1"));
        Assert.True(MediaJobService.TryGetReattachedVideoClients(plan, "observed", 0, "c1", out var clients));
        Assert.Equal(new[] { "c1" }, clients);
        plan.VideoClips[0].PromptId = "different";
        Assert.False(MediaJobService.TryGetReattachedVideoClients(plan, "observed", 0, "c1", out clients));
        Assert.Empty(clients);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("shared")]
    public void An_exact_saved_prompt_does_not_poll_missing_or_shared_saved_clients(string? savedClient)
    {
        MediaJobRecord plan = Plan("p1", savedClient, "p2", "shared");
        Assert.True(MediaJobService.TryGetReattachedVideoClients(plan, "p1", 0, null, out var clients));
        Assert.Empty(clients);
        Assert.False(MediaJobService.TryGetReattachedVideoClients(plan, "p1", 1, null, out _));
    }

    private static MediaJobRecord Plan(string? prompt1, string? client1, string? prompt2, string? client2) =>
        new()
        {
            VideoClips =
            [
                new() { PromptId = prompt1, ClientId = client1 },
                new() { PromptId = prompt2, ClientId = client2 }
            ],
            ClientIds = ["all-job-client-1", "all-job-client-2"]
        };
}
