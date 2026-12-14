using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicPanelRenderCoordinatorTests
{
    private static readonly ComicPanelScope Scope = new("chat", "story", "revision");

    [Fact]
    public async Task Persists_each_attempt_before_submission_and_completes_in_frozen_order()
    {
        var port = new FakePort();
        Assert.Equal(ComicPanelRunResult.Complete, await Run(port));
        Assert.Equal(Enumerable.Range(1, 3).SelectMany(n => new[]
        {
            $"{n}:Submitting", $"{n}:POST", $"{n}:Accepted", $"{n}:GET", $"{n}:Completed"
        }), port.Events);
        Assert.All(port.Items, row => Assert.Equal(ComicPanelPhase.Completed, row.State.Phase));
        Assert.Equal(3, port.Items.Select(row => row.Panel.PanelId).Distinct().Count());
    }

    [Fact]
    public async Task Missing_create_receipt_freezes_that_panel_and_neither_restart_mode_replays()
    {
        var port = new FakePort { MissingReceiptPanel = 2 };
        Assert.Equal(ComicPanelRunResult.NeedsReview, await Run(port));
        Assert.Equal(ComicPanelPhase.Completed, port.Items[0].State.Phase);
        Assert.Equal(ComicPanelPhase.Unconfirmed, port.Items[1].State.Phase);
        Assert.Equal(ComicPanelPhase.NotStarted, port.Items[2].State.Phase);
        string[] old = port.Events.ToArray();
        Assert.Equal(ComicPanelRunResult.NeedsReview, await Run(port));
        Assert.Equal(ComicPanelRunResult.NeedsReview, await Run(port, review: true));
        Assert.Equal(old, port.Events);
    }

    [Fact]
    public async Task Refusal_to_persist_changes_never_reaches_transport()
    {
        var port = new FakePort { AllowCommit = false };
        Assert.Equal(ComicPanelRunResult.StorageUnavailable, await Run(port));
        Assert.Empty(port.Events);
    }

    [Fact]
    public async Task Wrong_job_response_never_attaches_and_an_explicit_review_only_reads_the_known_job()
    {
        var port = new FakePort { WrongObservationPanel = 2 };
        Assert.Equal(ComicPanelRunResult.NeedsReview, await Run(port));
        Assert.Null(port.Items[1].State.Asset);
        Assert.Equal(ComicPanelPhase.Unconfirmed, port.Items[1].State.Phase);
        int start = port.Events.Count;
        port.WrongObservationPanel = 0;
        Assert.Equal(ComicPanelRunResult.NeedsReview, await Run(port, review: true));
        Assert.Equal(new[] { "2:GET", "2:Completed" }, port.Events.Skip(start));
        Assert.Equal(ComicPanelPhase.NotStarted, port.Items[2].State.Phase);
    }

    [Fact]
    public async Task Stop_cleans_up_only_known_job_without_erasing_prior_completed_panel()
    {
        using var stop = new CancellationTokenSource();
        var port = new FakePort { CancelDuringSecond = stop };
        Assert.Equal(ComicPanelRunResult.Stopped, await Run(port, ct: stop.Token));
        Assert.Equal(ComicPanelPhase.Completed, port.Items[0].State.Phase);
        Assert.Equal(ComicPanelPhase.Accepted, port.Items[1].State.Phase);
        Assert.Equal(ComicPanelPhase.NotStarted, port.Items[2].State.Phase);
        Assert.Equal(new[] { "2:STOP" }, port.Events.Where(e => e.EndsWith(":STOP")));
        int start = port.Events.Count;
        Assert.Equal(ComicPanelRunResult.NeedsReview, await Run(port, review: true));
        Assert.Equal(new[] { "2:GET", "2:Completed" }, port.Events.Skip(start));
    }

    [Fact]
    public async Task Cancelling_explicit_review_does_not_send_a_cancel_to_the_retained_job()
    {
        var port = new FakePort { WrongObservationPanel = 2 };
        Assert.Equal(ComicPanelRunResult.NeedsReview, await Run(port));
        using var stop = new CancellationTokenSource();
        port.CancelDuringSecond = stop;
        int start = port.Events.Count;
        Assert.Equal(ComicPanelRunResult.Stopped, await Run(port, review: true, ct: stop.Token));
        Assert.Equal(new[] { "2:GET" }, port.Events.Skip(start));
        Assert.Equal(ComicPanelPhase.Unconfirmed, port.Items[1].State.Phase);
    }

    [Fact]
    public async Task Snapshot_identity_and_reference_are_exact_and_never_derived_from_latest_image()
    {
        var port = new FakePort { WrongObservationPanel = 1 };
        Assert.Equal(ComicPanelRunResult.Invalid, await Run(port, reference: new("other-chat", "image-0", new string('a', 64))));
        Assert.Empty(port.Events);
        var reference = new ComicPanelReference("chat", "approved", new string('a', 64));
        Assert.Equal(ComicPanelRunResult.NeedsReview, await Run(port, reference: reference));
        Assert.Equal(reference, port.LastRequest?.Reference);
        Assert.Equal(ComicPanelRunResult.Invalid, await Run(port, review: true,
            reference: reference with { AttachmentId = "different" }));
        Assert.Equal(new[] { "1:Submitting", "1:POST", "1:Accepted", "1:GET", "1:Unconfirmed" }, port.Events);
    }

    [Fact]
    public async Task Reopened_panels_cannot_claim_the_same_attempt_even_with_distinct_jobs()
    {
        var port = new FakePort();
        string attempt = Guid.NewGuid().ToString("N");
        for (int i = 0; i < 2; i++)
            port.Items[i] = port.Items[i] with { State = new(ComicPanelPhase.Accepted,
                attempt, port.Items[i].Panel.PanelId) };
        Assert.Equal(ComicPanelRunResult.Invalid, await Run(port, review: true));
        Assert.Empty(port.Events);
    }

    [Fact]
    public async Task Reopened_completed_panels_cannot_share_one_attachment()
    {
        var port = new FakePort();
        for (int i = 0; i < 2; i++)
            port.Items[i] = port.Items[i] with { State = new(ComicPanelPhase.Completed,
                Guid.NewGuid().ToString("N"), port.Items[i].Panel.PanelId,
                new("same-output", new string('a', 64), 100, "image/png")) };
        Assert.Equal(ComicPanelRunResult.Invalid, await Run(port));
        Assert.Empty(port.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_observation_cannot_return_the_reference_or_reuse_another_panels_attachment(bool referenceAlias)
    {
        var port = new FakePort { OverrideSecondAttachment = "attachment-1" };
        ComicPanelReference? reference = referenceAlias
            ? new("chat", "attachment-1", new string('a', 64)) : null;
        Assert.Equal(ComicPanelRunResult.NeedsReview, await Run(port, reference: reference));
        int target = referenceAlias ? 0 : 1;
        Assert.Equal(ComicPanelPhase.Unconfirmed, port.Items[target].State.Phase);
        Assert.Null(port.Items[target].State.Asset);
        Assert.Equal(ComicPanelPhase.NotStarted, port.Items[target + 1].State.Phase);
        Assert.DoesNotContain($"{target + 1}:Completed", port.Events);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task Scope_loss_cleans_only_a_live_attempt_owned_by_this_run(bool onAcceptance, bool review, bool terminal)
    {
        var port = new FakePort { LoseScopeOnAcceptance = onAcceptance, LoseScopeOnObservation = !onAcceptance,
            UnconfirmedObservation = !terminal };
        if (review)
        {
            var panel = port.Items[0].Panel;
            port.Items[0] = new(panel, new(ComicPanelPhase.Accepted,
                Guid.NewGuid().ToString("N"), panel.PanelId));
        }
        Assert.Equal(ComicPanelRunResult.ScopeChanged, await Run(port, review: review));
        string[] expected = review ? ["1:GET"] :
            onAcceptance ? ["1:Submitting", "1:POST", "1:Accepted", "1:STOP"] :
            terminal ? ["1:Submitting", "1:POST", "1:Accepted", "1:GET"] :
            ["1:Submitting", "1:POST", "1:Accepted", "1:GET", "1:STOP"];
        Assert.Equal(expected, port.Events);
        Assert.Equal(ComicPanelPhase.Accepted, port.Items[0].State.Phase);
        Assert.Null(port.Items[0].State.Asset);
        Assert.Equal(ComicPanelPhase.NotStarted, port.Items[1].State.Phase);
    }

    private static Task<ComicPanelRunResult> Run(FakePort port, bool review = false, CancellationToken ct = default,
        ComicPanelReference? reference = null) =>
        new ComicPanelRenderCoordinator().RunAsync(Scope, port.Items.ToArray(), reference, port, review, ct);

    private sealed class FakePort : IComicPanelRenderPort
    {
        internal ComicPanelItem[] Items = Enumerable.Range(1, 3)
            .Select(n => new ComicPanelItem(ComicPanelPlan.New(n, $"Panel {n}", "Vivid frame"), new())).ToArray();
        internal readonly List<string> Events = [];
        internal int WrongObservationPanel;
        internal int MissingReceiptPanel;
        internal CancellationTokenSource? CancelDuringSecond;
        internal bool AllowCommit = true;
        internal ComicPanelRequest? LastRequest;
        internal string? OverrideSecondAttachment;
        internal bool LoseScopeOnAcceptance;
        internal bool LoseScopeOnObservation;
        internal bool UnconfirmedObservation;
        private bool _current = true;
        public bool IsCurrent(ComicPanelScope scope) => _current && scope == Scope;
        public Task<bool> CommitAsync(ComicPanelScope scope, ComicPanelPlan panel, ComicPanelState expected,
            ComicPanelState replacement, CancellationToken ct)
        {
            if (!AllowCommit || !IsCurrent(scope) || Items[panel.Number - 1] != new ComicPanelItem(panel, expected))
                return Task.FromResult(false);
            Events.Add($"{panel.Number}:{replacement.Phase}");
            Items[panel.Number - 1] = new(panel, replacement);
            if (LoseScopeOnAcceptance && replacement.Phase == ComicPanelPhase.Accepted) _current = false;
            return Task.FromResult(true);
        }
        public Task<ComicPanelJob?> CreateAsync(ComicPanelRequest request, CancellationToken ct)
        {
            LastRequest = request;
            Events.Add($"{request.Panel.Number}:POST");
            return Task.FromResult<ComicPanelJob?>(request.Panel.Number == MissingReceiptPanel ? null :
                new(request.Panel.PanelId, request.Reference is null ? "image" : "edit"));
        }
        public Task<ComicPanelObservation?> ObserveAsync(ComicPanelRequest request, ComicPanelJob job, CancellationToken ct)
        {
            Events.Add($"{request.Panel.Number}:GET");
            if (LoseScopeOnObservation) _current = false;
            if (UnconfirmedObservation)
                return Task.FromResult<ComicPanelObservation?>(new(job, ComicPanelRemotePhase.Unconfirmed));
            if (request.Panel.Number == 2 && CancelDuringSecond is { } stop)
            {
                CancelDuringSecond = null;
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            if (request.Panel.Number == WrongObservationPanel) job = job with { Id = Guid.NewGuid().ToString("N") };
            return Task.FromResult<ComicPanelObservation?>(new(job, ComicPanelRemotePhase.Completed,
                new(request.Panel.Number == 2 && OverrideSecondAttachment is { } alias ? alias : "attachment-" + request.Panel.Number,
                    new string('a', 64), 100, "image/png")));
        }
        public Task CancelOwnedAsync(ComicPanelRequest request, ComicPanelJob job, CancellationToken ct)
        {
            Assert.Equal(Items[request.Panel.Number - 1].State.JobId, job.Id);
            Events.Add($"{request.Panel.Number}:STOP");
            return Task.CompletedTask;
        }
    }
}
