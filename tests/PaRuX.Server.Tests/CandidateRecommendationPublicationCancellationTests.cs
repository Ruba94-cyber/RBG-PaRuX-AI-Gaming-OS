using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateRecommendationPublicationCancellationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-rec-publication-stop-");
    private readonly FakeRecRuntime _runtime = new();
    private const string Cancelled = "cancelled";

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Cancelling_at_the_real_file_replace_boundary_cannot_activate_a_promotion(int cancelAtReplace)
    {
        var proof = RecFx.Proof("fixture/challenger", "challenger.gguf", 'a',
            "fixture/original", "original.gguf", 'b');
        _runtime.Serve(proof.Incumbent);
        using var cts = new CancellationTokenSource();
        int replaces = 0;
        var store = new CandidateRecommendationStore(_root.FullName, beforeReplace: () =>
        {
            if (++replaces == cancelAtReplace) cts.Cancel();
        });

        var result = await Service(store, proof).PromoteAsync(proof.Challenger.Identity.CandidateKey,
            proof.Challenger.Identity.ManagedFileName, 0, true, cts.Token);
        var durable = new CandidateRecommendationStore(_root.FullName).Load();
        Assert.Null(durable.Active);
        Assert.Null(durable.Pending);
        Assert.Empty(_root.EnumerateFiles("*.tmp"));
        if (cancelAtReplace == 1)
        {
            Assert.Equal("cancelled_before_load", result.Reason);
            Assert.Equal(0, durable.Generation);
            Assert.Empty(_runtime.Loads);
            Assert.Equal(0, _runtime.Stops);
        }
        else
        {
            Assert.Equal(Cancelled, result.Reason);
            Assert.Equal(RecommendationTransitionResult.FailedRestored, result.Outcome);
            // dfe5d1ae9: the exact restore replaces the uncommitted model itself, with no separate stop in between.
            Assert.Equal(0, _runtime.Stops);
            Assert.True(_runtime.Running);
            Assert.Equal((RecFx.PathOf(proof.Incumbent), proof.Incumbent.Identity.LocalSha256), _runtime.Loaded);
            Assert.Equal(2, durable.Generation);
            Assert.Equal(new[] { RecFx.PathOf(proof.Challenger), RecFx.PathOf(proof.Incumbent) }, _runtime.Loads);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Cancelled_rollback_preserves_the_exact_active_and_previous_winners(int cancelAtReplace)
    {
        var (first, second) = await SeedWinners();
        _runtime.Loads.Clear();
        using var cts = new CancellationTokenSource();
        int replaces = 0;
        var mutation = new CandidateRecommendationStore(_root.FullName, beforeReplace: () =>
        {
            if (++replaces == cancelAtReplace) cts.Cancel();
        });
        var result = await Service(mutation, second).RollbackAsync(4, true, cts.Token);
        var durable = new CandidateRecommendationStore(_root.FullName).Load();
        Assert.Null(durable.Pending);
        Assert.Equal(second.ProofSha256, durable.Active?.Proof.ProofSha256);
        Assert.Equal(first.ProofSha256, durable.Previous?.Proof.ProofSha256);
        Assert.Empty(_root.EnumerateFiles("*.tmp"));
        if (cancelAtReplace == 1)
        {
            Assert.Equal("cancelled_before_load", result.Reason);
            Assert.Equal(4, durable.Generation);
            Assert.Empty(_runtime.Loads);
            Assert.Equal(0, _runtime.Stops);
        }
        else
        {
            Assert.Equal(Cancelled, result.Reason);
            Assert.Equal(RecommendationTransitionResult.FailedRestored, result.Outcome);
            // dfe5d1ae9: the exact restore replaces the uncommitted model itself, with no separate stop in between.
            Assert.Equal(0, _runtime.Stops);
            Assert.True(_runtime.Running);
            Assert.Equal((RecFx.PathOf(second.Challenger), second.Challenger.Identity.LocalSha256), _runtime.Loaded);
            Assert.Equal(6, durable.Generation);
            Assert.Equal(new[] { RecFx.PathOf(first.Challenger), RecFx.PathOf(second.Challenger) }, _runtime.Loads);
        }
    }

    [Fact]
    public async Task A_cancelled_withdraw_leaves_the_previously_committed_bytes_and_runtime_alone()
    {
        var (_, second) = await SeedWinners();
        _runtime.Loads.Clear();
        string path = Path.Combine(_root.FullName, CandidateRecommendationStore.FileName);
        byte[] before = File.ReadAllBytes(path);
        using var cts = new CancellationTokenSource();
        var store = new CandidateRecommendationStore(_root.FullName, beforeReplace: cts.Cancel);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Service(store, second).WithdrawAsync(4, true, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(4, store.Load().Generation);
        Assert.Empty(_runtime.Loads);
        Assert.Empty(_root.EnumerateFiles("*.tmp"));
    }

    [Fact]
    public async Task Cancellation_after_a_durable_commit_is_not_a_rollback_or_failure()
    {
        var proof = RecFx.Proof("fixture/challenger", "challenger.gguf", 'a',
            "fixture/original", "original.gguf", 'b');
        _runtime.Serve(proof.Incumbent);
        using var cts = new CancellationTokenSource();
        var store = new CandidateRecommendationStore(_root.FullName);
        var result = await Service(store, proof, phase => { if (phase == "after_commit") cts.Cancel(); })
            .PromoteAsync(proof.Challenger.Identity.CandidateKey, proof.Challenger.Identity.ManagedFileName, 0, true, cts.Token);
        Assert.True(cts.IsCancellationRequested);
        Assert.True(result.IsCommitted);
        Assert.Equal(2, store.Load().Generation);
        Assert.Equal(proof.ProofSha256, store.Load().Active?.Proof.ProofSha256);
        Assert.Single(_runtime.Loads);
        Assert.Empty(_root.EnumerateFiles("*.tmp"));
    }

    private async Task<(CandidateUtilityComparisonProof First, CandidateUtilityComparisonProof Second)> SeedWinners()
    {
        var store = new CandidateRecommendationStore(_root.FullName);
        var first = RecFx.Proof("fixture/first", "first.gguf", 'a', "fixture/original", "original.gguf", 'b');
        var second = RecFx.Proof("fixture/second", "second.gguf", 'c', "fixture/first", "first.gguf", 'a');
        _runtime.Serve(first.Incumbent);
        Assert.True((await Service(store, first).PromoteAsync(first.Challenger.Identity.CandidateKey,
            first.Challenger.Identity.ManagedFileName, 0, true, default)).IsCommitted);
        Assert.True((await Service(store, second).PromoteAsync(second.Challenger.Identity.CandidateKey,
            second.Challenger.Identity.ManagedFileName, 2, true, default)).IsCommitted);
        return (first, second);
    }

    private CandidateRecommendationService Service(CandidateRecommendationStore store, CandidateUtilityComparisonProof proof,
        Action<string>? phase = null) =>
        new(store, _runtime, new FakeRecProofs(proof), new FakeRecFence(_runtime),
            RecFx.Models, crashPoint: phase, pinRoot: _root.FullName);

    public void Dispose() => _root.Delete(recursive: true);
}
