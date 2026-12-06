using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchProposalStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-research-proposals-").FullName;
    private readonly TestClock _clock = new();
    private readonly string _phone = Guid.NewGuid().ToString("N");
    private readonly GoalResearchScope _scope = new("public design research", ["one.example.com"], 4);
    private GoalResearchApprovalStore Approvals => new(Path.Combine(_root, "approvals"));
    private GoalResearchProposalStore Inbox => new(Path.Combine(_root, "inbox"), _clock);
    private GoalResearchScheduleStore Schedules => new(Approvals, Path.Combine(_root, "schedules"), _clock);
    private SubmitGoalResearchProposalRequest Request() => new(Guid.NewGuid(), _scope, 60, "Private display ideas.", 3);
    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Proposal_does_not_change_approvals_or_schedules_and_retry_binds_exact_input()
    {
        var request = Request();
        var result = Inbox.Submit(_phone, request, default);
        Assert.Equal("pending_review", result.Status);
        Assert.Equal(request.RequestId, result.RequestId);
        Assert.Equal(_clock.Now.AddHours(24), result.ExpiresUtc);
        Assert.Empty(Approvals.ListRevisions());
        Assert.Empty(Schedules.ListRevisions());
        Assert.False(System.Text.Json.JsonSerializer.Serialize(result).Contains(request.PrivateGoal));
        Assert.Equal(result, Inbox.Submit(_phone, request, default));
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            Inbox.Submit(_phone, request with { PrivateGoal = "Changed goal" }, default));
        Assert.Equal(request.PrivateGoal, Assert.Single(Inbox.ListForOwner()).PrivateGoal);
    }

    [Fact]
    public void Owner_review_creates_only_exact_inactive_approval_and_never_grants_phone_access()
    {
        var request = Request();
        var result = Inbox.Submit(_phone, request, default);
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            Inbox.Review(result.ProposalId, new(true, false), _ => true, Approvals, default));
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            Inbox.Review(result.ProposalId, new(true, true), _ => false, Approvals, default));
        Assert.Empty(Approvals.ListRevisions());
        var decision = Inbox.Review(result.ProposalId, new(true, true), phone => phone == _phone, Approvals, default)!;
        Assert.Equal("approved", decision.Status);
        Assert.Equal(request.PrivateGoal, Approvals.ReadDraftRecipe(decision.ApprovalRevision!)!.PrivateGoal);
        Assert.Equal(_scope.SearchPhrase, Approvals.Read(decision.ApprovalRevision!)!.Scope.SearchPhrase);
        Assert.Empty(Schedules.ListRevisions());
        Assert.Empty(Inbox.ListForOwner());
        Assert.Null(Inbox.Review(result.ProposalId, new(true, true), _ => true, Approvals, default));
    }

    [Fact]
    public void Dismiss_and_expiry_do_not_become_approvals()
    {
        var first = Inbox.Submit(_phone, Request(), default);
        Assert.Equal("dismissed", Inbox.Review(first.ProposalId, new(false, true),
            _ => throw new Exception("Dismissing requires no phone credentials."), Approvals, default)!.Status);
        var second = Inbox.Submit(_phone, Request(), default);
        _clock.Now = _clock.Now.AddHours(24);
        Assert.Empty(Inbox.ListForOwner());
        Assert.Null(Inbox.Review(second.ProposalId, new(true, true), _ => true, Approvals, default));
        Assert.Empty(Approvals.ListRevisions());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reviewed_request_cannot_reopen_after_restart_and_private_payload_is_removed(bool approve)
    {
        var request = Request();
        var first = Inbox.Submit(_phone, request, default);
        Inbox.Review(first.ProposalId, new(approve, true), _ => true, Approvals, default);
        _clock.Now = _clock.Now.AddMinutes(1);
        Assert.Throws<InvalidGoalResearchRequestException>(() => Inbox.Submit(_phone, request, default));
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            Inbox.Submit(_phone, request with { PrivateGoal = "Changed goal" }, default));
        Assert.Empty(Inbox.ListForOwner());
        string inbox = File.ReadAllText(Path.Combine(_root, "inbox", "inbox.json"));
        Assert.False(inbox.Contains(request.PrivateGoal));
        Assert.False(inbox.Contains(request.Scope.SearchPhrase));
        var independent = Inbox.Submit(Guid.NewGuid().ToString("N"), request, default);
        Assert.Equal("pending_review", independent.Status);
        Assert.Equal(approve ? 1 : 0, Approvals.ListRevisions().Count);
        Assert.Empty(Schedules.ListRevisions());
    }

    [Fact]
    public void Recent_reviews_are_bounded_without_evicting_unexpired_request_ids()
    {
        var original = Request();
        for (int i = 0; i < 16; i++)
        {
            var pending = Inbox.Submit(_phone, i == 0 ? original : Request(), default);
            Inbox.Review(pending.ProposalId, new(false, true), _ => true, Approvals, default);
        }
        Assert.Throws<InvalidGoalResearchRequestException>(() => Inbox.Submit(_phone, original, default));
        Assert.Throws<InvalidOperationException>(() => Inbox.Submit(_phone, Request(), default));
        _clock.Now = _clock.Now.AddHours(24);
        Assert.Equal("pending_review", Inbox.Submit(_phone, Request(), default).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bounded_proposals_reject_edits_and_cancellation_does_not_write(bool changeTime)
    {
        Assert.Throws<OperationCanceledException>(() => Inbox.Submit(_phone, Request(), new CancellationToken(true)));
        Assert.Empty(Inbox.ListForOwner());
        for (int i = 0; i < 4; i++) Inbox.Submit(_phone, Request(), default);
        Assert.Throws<InvalidOperationException>(() => Inbox.Submit(_phone, Request(), default));
        string path = Path.Combine(_root, "inbox", "inbox.json");
        var rows = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        if (changeTime) rows[0]!["SubmittedUtc"] = _clock.Now.AddHours(1);
        else rows[0]!["Request"]!["PrivateGoal"] = "Edited after review.";
        string altered = rows.ToJsonString();
        File.WriteAllText(path, altered);
        Assert.Throws<InvalidOperationException>(() => Inbox.ListForOwner());
        Assert.Equal(altered, File.ReadAllText(path));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
