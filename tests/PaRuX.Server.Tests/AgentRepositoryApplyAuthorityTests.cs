using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AgentRepositoryApplyAuthorityTests
{
    [Theory]
    [InlineData(null, null, "/fixture/original", "/fixture/original", true)]
    [InlineData("/fixture/adopted", "/fixture/adopted", "/fixture/adopted", "/fixture/adopted", true)]
    [InlineData("/fixture/card", "/fixture/rebound", "/fixture/original", "/fixture/original", false)]
    [InlineData(null, "/fixture/rebound", "/fixture/original", "/fixture/original", false)]
    [InlineData("/fixture/shadow", "/fixture/shadow", "/fixture/original", "/fixture/replaced", false)]
    [InlineData("/fixture/shadow", "/fixture/shadow", "/fixture/original", null, false)]
    [InlineData(null, null, null, null, false)]
    public void Exact_destination_binds_explicit_adoption_and_resolved_shadow_target(
        string? reviewedCard, string? currentCard, string? reviewedTarget, string? currentTarget, bool expected) =>
        Assert.Equal(expected, AgentRepositoryApplyAuthority.MatchesReviewedDestination(
            reviewedCard, currentCard, reviewedTarget, currentTarget));

    [Fact]
    public void Single_primary_from_task_repository_set_is_authoritative()
    {
        var set = new AgentRepositorySetDto
        {
            TaskId = "task-1",
            Repositories = new List<AgentRepositoryAuthorityDto>
            {
                new() { Alias = "primary", WorkspaceRoot = @"C:\repo", IsPrimary = true }
            }
        };

        Assert.Equal(@"C:\repo", AgentRepositoryApplyAuthority.RequireSinglePrimaryRoot(set, "task-1"));
    }

    [Fact]
    public void Wrong_task_or_missing_primary_cannot_authorize_apply()
    {
        var set = new AgentRepositorySetDto
        {
            TaskId = "task-1",
            Repositories = new List<AgentRepositoryAuthorityDto>
            {
                new() { Alias = "primary", WorkspaceRoot = @"C:\repo", IsPrimary = false }
            }
        };

        Assert.Throws<System.IO.InvalidDataException>(() => AgentRepositoryApplyAuthority.RequireSinglePrimaryRoot(set, "task-1"));
        set.Repositories[0].IsPrimary = true;
        Assert.Throws<System.IO.InvalidDataException>(() => AgentRepositoryApplyAuthority.RequireSinglePrimaryRoot(set, "different-task"));
        set.Repositories.Add(new AgentRepositoryAuthorityDto { Alias = "other", WorkspaceRoot = @"C:\other" });
        Assert.Throws<System.IO.InvalidDataException>(() => AgentRepositoryApplyAuthority.RequireSinglePrimaryRoot(set, "task-1"));
    }
}
