using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;
using static PaRuX.Server.Tests.StoryboardStillComparisonTests;

namespace PaRuX.Server.Tests;

public sealed class StoryboardStillAdoptionBatchTests
{
    internal const int Limit = 1024;
    internal const string English = "Reuse the saved image from storyboard scene 1 in scenes 2, 4, 5";

    [Theory]
    [InlineData(English, "2, 4, 5")]
    [InlineData("Riusa l’immagine salvata della scena 1 nelle scene 4, 2, 5 dello storyboard.", "4, 2, 5")]
    [InlineData("Reuse the saved image from storyboard scene 1 in scenes 2, 2, 5", "")]
    [InlineData("Reuse the saved image from storyboard scene 1 in scenes 2, 1, 5", "")]
    [InlineData("Reuse the saved image from storyboard scene 1 in scenes 2, 04, 5", "")]
    [InlineData("Reuse the saved image from storyboard scene 1 in scenes 2, 4, 5 and animate", "")]
    [InlineData("Reuse the saved image from storyboard scene 1 in scenes 2, 4, 5?", null)]
    public void WholeMessageBindsOnlyDistinctExplicitOrdinals(string text,string? expected)
    {
        var selection=StoryboardStillComparison.Parse(text);
        Assert.Equal(expected,selection?.AdoptTargets);
        Assert.Equal(expected is not null ? Story : null,Parse(text,RouteKind.ChatNormal).Action);
        if(expected is not null)
        {
            Assert.True(selection!.Value.PreviewOnly);
            Assert.Equal(expected.Length==0 ? 0 : 1,selection.Value.Second);
        }
    }

    [Theory]
    [InlineData("occupied")]
    [InlineData("narrated")]
    [InlineData("fork")]
    [InlineData("reordered")]
    [InlineData("changed-pin")]
    public void AnyUnsupportedTargetOrRetiredScopeWithholdsTheWholeBatch(string scenario)
    {
        var (owner,selection,reviewed,_,_) = Fixture();
        var board=ReadStoryboard(owner)!;
        var target=reviewed.Choices[1].Target;
        if(scenario=="occupied")
            owner.Messages.Add(AdoptionMarker(reviewed.Choices[1]));
        if(scenario=="narrated")
            owner.Messages.Add(new ChatMessage {Role="assistant",Content="Saved narration",
                CharacterReferenceOwnerId=owner.Id, CharacterReferenceAction=StoryNarration,
                CharacterStoryScopeId=board.ScopeId, CharacterStorySceneId=target.RevisionId});
        if(scenario=="fork") owner.ParentConversationId=Guid.NewGuid().ToString("N");
        if(scenario=="reordered")
            owner.Messages.Add(new ChatMessage {Role="user",Content="2",MessageId=Guid.NewGuid().ToString("N"),
                CharacterReferenceOwnerId=owner.Id,CharacterReferenceAction=StoryMove,
                CharacterStoryScopeId=board.ScopeId,CharacterStorySceneId=target.RevisionId});
        if(scenario=="changed-pin") CurrentComicPin(owner)!.Attachments[0].LocalPath="different.png";
        Assert.False(StoryboardStillComparison.MatchesAdoptionBatch(owner,selection,Limit,reviewed));
        if(scenario is not ("reordered" or "changed-pin")) Assert.Null(StoryboardStillComparison.Capture(owner,selection,Limit));
    }

    internal static (Conversation Owner, StoryboardStillComparison.Selection Selection, StoryboardStillComparison.AdoptionBatch Batch,
        ChatAttachment Original, string Unselected) Fixture()
    {
        var (owner,_,single,asset)=AdoptionFixture();
        for(int i=3;i<=5;i++)
            owner.Messages.Add(new ChatMessage { MessageId=Guid.NewGuid().ToString("N"),Role="user",
                Content=$"Scene {i} | Image {i} | Motion {i}", CharacterReferenceAction=StoryScene,
                CharacterReferenceOwnerId=owner.Id,CharacterStoryScopeId=single.Scope });
        var selection=StoryboardStillComparison.Parse(English)!.Value;
        var reviewed=Assert.IsType<StoryboardStillComparison.AdoptionBatch>(
            StoryboardStillComparison.CaptureAdoptionBatch(owner,selection,Limit));
        Assert.Equal(3,reviewed.Choices.Count);
        return (owner,selection,reviewed,asset,ReadStoryboard(owner)!.Scenes[2].RevisionId);
    }
}
