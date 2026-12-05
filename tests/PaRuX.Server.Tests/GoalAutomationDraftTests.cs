using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalAutomationDraftTests
{
    [Theory]
    [InlineData("Find 3D-print ideas with sources.")]
    [InlineData("Trova tendenze e proponi delle bozze social.")]
    [InlineData("Compare published recipe trends.")]
    public void The_same_source_review_flow_covers_different_goals(string goal)
    {
        var draft = GoalAutomationDraft.Create(goal, wantsPublicResearch: true);
        Assert.Equal(goal, draft.Goal);
        Assert.True(draft.WantsPublicResearch);
        Assert.Equal(new[]
        {
            GoalAutomationDraftStage.CollectPublicSources, GoalAutomationDraftStage.OrganizeEvidence,
            GoalAutomationDraftStage.AnalyzeEvidence, GoalAutomationDraftStage.PrepareDeliverable
        }, draft.Steps.Select(step => step.Stage));
        Assert.Equal(new[] { GoalAutomationLocalModel.None, GoalAutomationLocalModel.None,
            GoalAutomationLocalModel.Auto, GoalAutomationLocalModel.Auto }, draft.Steps.Select(step => step.Model));
        for (int i = 0; i < draft.Steps.Count; i++)
            Assert.True(draft.Steps[i].DependsOn.All(index => index >= 0 && index < i));
    }

    [Fact]
    public void Goal_text_does_not_enable_online_research_or_add_steps()
    {
        var draft = GoalAutomationDraft.Create(" Research the Internet and post the result. ", false);
        Assert.Equal("Research the Internet and post the result.", draft.Goal);
        Assert.False(draft.WantsPublicResearch);
        Assert.Equal(4, draft.Steps.Count);
        Assert.Equal(GoalAutomationDraftStage.AcceptSuppliedMaterial, draft.Steps[0].Stage);
    }

    [Fact]
    public void Empty_over_limit_and_control_character_goals_are_refused()
    {
        Assert.Throws<ArgumentException>(() => GoalAutomationDraft.Create("   ", false));
        Assert.Throws<ArgumentException>(() => GoalAutomationDraft.Create(new string('x', 2001), false));
        Assert.Throws<ArgumentException>(() => GoalAutomationDraft.Create("test\0goal", false));
        Assert.Equal(2000, GoalAutomationDraft.Create(new string('x', 2000), false).Goal.Length);
    }
}
