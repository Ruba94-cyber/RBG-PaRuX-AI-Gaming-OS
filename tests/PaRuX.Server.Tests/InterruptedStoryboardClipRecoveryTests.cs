using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class InterruptedStoryboardClipRecoveryTests
{
    [Theory]
    [InlineData("Recover the clip for storyboard scene 2")]
    [InlineData("Recupera la clip della scena 2 dello storyboard.")]
    [InlineData("/character story recover-clip 2")]
    public void Ordinary_chat_recovers_an_exact_scene_without_starting_render(string text)
    {
        var route = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt);
        Assert.Equal(ChatCharacterReferencePolicy.RecoverStoryboardClip, command.Operation);
        Assert.Equal(2, command.Number);
    }

    [Theory]
    [InlineData("match")]
    [InlineData("duplicate")]
    [InlineData("other-job")]
    [InlineData("foreign-owner")]
    [InlineData("running")]
    [InlineData("wrong-type")]
    [InlineData("wrong-scope")]
    [InlineData("wrong-still")]
    [InlineData("wrong-revision")]
    [InlineData("too-large")]
    [InlineData("webm")]
    [InlineData("noncanonical")]
    public void Core_selects_only_unique_completed_scoped_local_mp4(string condition)
    {
        string scope = Id(), scene = Id(), job = Id();
        string start = new('A', 64), sha = new('B', 64);
        var record = new MediaJobRecord
        {
            Id = job, Owner = condition == "foreign-owner" ? "device:test" : "desktop",
            Status = condition == "running" ? "running" : "completed",
            Type = condition == "wrong-type" ? "image" : "video",
            StoryClip = new(new(scope, scene), start,
                new("unused", condition == "webm" ? "video/webm" : "video/mp4",
                    condition == "too-large" ? StoryClipRecoveryRequest.MaximumBytes + 1 : 1024, sha))
        };
        var request = new StoryClipRecoveryRequest(condition == "wrong-scope" ? Id() : scope,
            condition == "other-job" ? Id() : condition == "noncanonical" ? Guid.NewGuid().ToString() : job,
            condition == "wrong-revision" ? Id() : scene, condition == "wrong-still" ? new('C', 64) : start);
        var selected = StoryClipProvenance.SelectRecovery(condition == "duplicate" ? [record, record] : [record], request);
        if (condition == "match") Assert.Same(record.StoryClip.Output, selected);
        else Assert.Null(selected);
    }

    private static string Id() => Guid.NewGuid().ToString("N");
}
