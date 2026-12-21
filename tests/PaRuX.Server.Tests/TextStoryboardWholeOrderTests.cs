using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class TextStoryboardWholeOrderTests
{
    internal static string Id() => Guid.NewGuid().ToString("N");

    internal static Conversation Fixture()
    {
        var owner = new Conversation { Id = Id(), Title = "Whole story fixture" };
        owner.Messages.Add(new ChatMessage { MessageId = Id(), Role = "user", Content = "Original independent reference",
            Attachments = [new ChatAttachment { LocalPath = "fixture-only.png" }] });
        owner.Messages.Add(TextStoryboardPlanning.Prepare(owner, new(TextStoryStartCommand, "Story title"), Id())!.Marker);
        for (int i = 1; i <= 4; i++)
            owner.Messages.Add(TextStoryboardPlanning.Prepare(owner, new("scene", $"Scene {i}|Visual {i}|Motion {i}"), Id())!.Marker);
        return owner;
    }

    [Theory]
    [InlineData("Reorder text storyboard scenes: 3, 1, 4, 2", true)]
    [InlineData("Riordina le scene dello storyboard testuale: 3, 1, 4, 2", true)]
    [InlineData("Reorder text storyboard scenes: 3, 1, 3, 2", false)]
    [InlineData("Reorder text storyboard scenes: 3, 1, 2", false)]
    [InlineData("Reorder text storyboard scenes: 3, 1, 4, 02", false)]
    [InlineData("Reorder text storyboard scenes: 1, 2, 3, 4", false)]
    [InlineData("Reorder text storyboard scenes: 3, 1,\n4, 2", false)]
    [InlineData("Reorder text storyboard scenes: 3, 1, 4, 2 and render", false)]
    public void WholeMessageIsConsumedAndRequiresExactNontrivialPermutation(string text, bool accepted)
    {
        var owner = Fixture();
        var action = Parse(text, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, action.Action);
        Assert.True(IsTextStoryboardPrompt(action.Prompt));
        var command = ParseStoryCommand(action.Prompt);
        Assert.Equal(TextStoryboardPermutation, command.Operation);
        var before = ReadTextStoryboard(owner).Active!;
        var review = TextStoryboardPlanning.ReviewWholeOrder(owner, before, command);
        if (!accepted) Assert.Null(review);
        else
        {
            Assert.NotNull(review);
            Assert.Equal(new[] { 2, 4, 1, 3 }, review!.Inverse);
            Assert.Equal(new[] { before.Scenes[2], before.Scenes[0], before.Scenes[3], before.Scenes[1] }, review.After);
        }
    }

    [Fact]
    public void ExplicitInverseRestoresTheWholeOrderUsingOnlyLegacyRows()
    {
        var owner = Fixture();
        var before = ReadTextStoryboard(owner).Active!;
        var order = TextStoryboardPlanning.ReviewWholeOrder(owner, before, new(TextStoryboardPermutation, "3, 1, 4, 2"))!;
        var moves = TextStoryboardPlanning.StageWholeOrder(owner, order, [Id(), Id(), Id()]);
        Assert.NotNull(moves);
        Assert.Equal(2, moves!.Markers.Length);
        Assert.All(moves.Markers, row => Assert.Equal(StoryMove, row.CharacterReferenceAction));
        Assert.Equal(order.After, ReadTextStoryboard(owner).Active!.Scenes);
        Assert.NotNull(ReadTextStoryboard(owner).Active!.UndoMove);
        var inverse = TextStoryboardPlanning.ReviewWholeOrder(owner, moves.After, new(TextStoryboardPermutation,"2, 4, 1, 3"))!;
        Assert.NotNull(TextStoryboardPlanning.StageWholeOrder(owner, inverse, [Id(), Id(), Id()]));
        Assert.Equal(before.Scenes, ReadTextStoryboard(owner).Active!.Scenes);
        Assert.Single(owner.Messages[0].Attachments);
        Assert.Equal("fixture-only.png", owner.Messages[0].Attachments[0].LocalPath);
    }
}
