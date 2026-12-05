using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchApprovalStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-goal-approval-").FullName;

    [Fact]
    public void One_approval_survives_restart_and_a_scope_change_gets_a_different_revision()
    {
        GoalResearchApprovalStore store = new(_root);
        var hosts = new List<string> { "One.example.com", "two.example.com" };
        var original = new GoalResearchScope("report design trends", hosts, 4);
        var first = store.Approve(new(original, 60, true));
        hosts.Add("three.example.com");

        GoalResearchApprovalStore restarted = new(_root);
        var read = restarted.Read(first.Revision);
        Assert.NotNull(read);
        Assert.Equal("report design trends", read!.Scope.SearchPhrase);
        Assert.Equal(new[] { "one.example.com", "two.example.com" }.AsEnumerable(), read.Scope.ApprovedHosts);
        Assert.Equal(60, read.IntervalMinutes);

        var second = restarted.Approve(new(original, 60, true));
        var cadenceChanged = restarted.Approve(new(first.Scope, 120, true));
        Assert.NotEqual(first.Revision, second.Revision);
        Assert.NotEqual(first.Revision, cadenceChanged.Revision);
        Assert.Equal(first.ApprovedUtc, restarted.Approve(new(first.Scope, 60, true)).ApprovedUtc);
        Assert.Equal(3, Directory.GetFiles(_root, "*.json").Length);
    }

    [Fact]
    public void Changed_or_unreadable_approval_cannot_be_used_or_silently_overwritten()
    {
        GoalResearchApprovalStore store = new(_root);
        var request = new ApproveGoalResearchScopeRequest(new("report design trends", ["one.example.com"], 4), 60, true);
        var receipt = store.Approve(request);
        string path = Path.Combine(_root, receipt.Revision + ".json");
        string changed = File.ReadAllText(path).Replace("report design trends", "other public data", StringComparison.Ordinal);
        File.WriteAllText(path, changed);

        Assert.Throws<InvalidOperationException>(() => store.Read(receipt.Revision));
        Assert.Throws<InvalidOperationException>(() => store.Approve(request));
        Assert.Equal(changed, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 59)]
    [InlineData(true, 43201)]
    public void Missing_approval_or_out_of_range_interval_writes_nothing(bool confirmed, int minutes)
    {
        GoalResearchApprovalStore store = new(_root);
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            store.Approve(new(new("report design trends", ["one.example.com"], 4), minutes, confirmed)));
        Assert.Empty(Directory.GetFiles(_root));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
