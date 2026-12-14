using System.Security.Cryptography;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiffusersBenchmarkSnapshotTests
{
    [Fact]
    public async Task Campaign_and_worker_share_one_lease_and_release_after_the_last_confirmed_owner()
    {
        using var root = new TinySnapshot();
        var tracked = new TrackedLease(await root.VerifyAsync(default));
        var campaign = await DiffusersBenchmarkSnapshot.OpenAsync(_ => Task.FromResult<IDisposable>(tracked), default);
        var resident = campaign.Retain();
        Assert.Equal(0, tracked.Disposals);

        campaign.Dispose();
        campaign.Dispose();
        Assert.Equal(0, tracked.Disposals);
        Assert.Throws<ObjectDisposedException>(() => campaign.Retain());

        resident.Dispose();
        resident.Dispose();
        Assert.Equal(1, tracked.Disposals);
    }

    [Fact]
    public async Task Same_length_invalid_snapshot_refuses_even_though_passive_layout_is_ready()
    {
        using var root = new TinySnapshot();
        File.WriteAllBytes(root.FilePath, [1, 5, 3]);
        Assert.True(PinnedLocalMediaSnapshot.HasExpectedLengths(root.Directory, root.Entries));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            DiffusersBenchmarkSnapshot.OpenAsync(root.VerifyAsync, default));
        Assert.Equal(PinnedLocalMediaSnapshot.IdentityMismatch, error.Message);
    }

    [Fact]
    public async Task Late_verified_result_after_cancellation_closes_the_provisional_handles()
    {
        using var root = new TinySnapshot();
        using var cancellation = new CancellationTokenSource();
        TrackedLease? tracked = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DiffusersBenchmarkSnapshot.OpenAsync(async token =>
            {
                tracked = new TrackedLease(await root.VerifyAsync(token));
                cancellation.Cancel();
                return tracked;
            }, cancellation.Token));
        Assert.NotNull(tracked);
        Assert.Equal(1, tracked.Disposals);
    }

    [Fact]
    public async Task Already_canceled_admission_never_opens_snapshot()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        int reads = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DiffusersBenchmarkSnapshot.OpenAsync(_ =>
            {
                reads++;
                throw new InvalidOperationException("Unexpected file verification.");
            }, cancellation.Token));
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Cold_process_blocks_following_campaigns_until_its_exact_exit_is_confirmed()
    {
        using var root = new TinySnapshot();
        var tracked = new TrackedLease(await root.VerifyAsync(default));
        var campaign = await DiffusersBenchmarkSnapshot.OpenAsync(_ => Task.FromResult<IDisposable>(tracked), default);
        var cold = campaign.Retain();
        var gate = new DiffusersBenchmarkSnapshot.ColdExitGate();
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task observed = gate.Track(() => signal.Task, () => signal.Task.IsCompletedSuccessfully, cold.Dispose);
        campaign.Dispose();
        Assert.Equal(0, tracked.Disposals);
        Assert.False(observed.IsCompleted);
        Assert.Throws<InvalidOperationException>(gate.RequireNoPending);
        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = gate.Track(
                () => throw new InvalidOperationException("No observer for another worker may start."),
                () => false, () => throw new InvalidOperationException("No other pin is owned."));
        });

        signal.SetResult();
        await observed;
        Assert.Equal(1, tracked.Disposals);
        gate.RequireNoPending();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unconfirmed_wait_blocks_and_can_recover_only_after_passive_exact_exit(bool observationThrows)
    {
        var gate = new DiffusersBenchmarkSnapshot.ColdExitGate();
        bool exited = false;
        int releases = 0;
        await gate.Track(
            () => observationThrows ? Task.FromException(new InvalidOperationException("Missing observation.")) : Task.CompletedTask,
            () => exited, () => releases++);
        Assert.Throws<InvalidOperationException>(gate.RequireNoPending);
        Assert.Equal(0, releases);

        exited = true;
        gate.RequireNoPending();
        gate.RequireNoPending();
        Assert.Equal(1, releases);
    }

    [Fact]
    public async Task A_late_exact_observer_never_releases_the_next_worker_slot()
    {
        var gate = new DiffusersBenchmarkSnapshot.ColdExitGate();
        bool firstExited = false, secondExited = false;
        int firstReleased = 0, secondReleased = 0;
        var firstSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task first = gate.Track(() => firstSignal.Task, () => firstExited, () => firstReleased++);
        firstExited = true;
        gate.RequireNoPending(); // The original observer has not returned yet.
        Task second = gate.Track(() => secondSignal.Task, () => secondExited, () => secondReleased++);

        firstSignal.SetResult();
        await first;
        Assert.Equal(1, firstReleased);
        Assert.Equal(0, secondReleased);
        Assert.Throws<InvalidOperationException>(gate.RequireNoPending);
        secondExited = true;
        secondSignal.SetResult();
        await second;
        Assert.Equal(1, secondReleased);
        gate.RequireNoPending();
    }

    [Fact]
    public void Actual_benchmark_verifies_before_residency_or_clocks_and_passes_same_owner_to_resident()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var server = Path.Combine(root.FullName, "src", "PaRuX.Server");
        string campaign = File.ReadAllText(Path.Combine(server, "ManagedDiffusersWarmBenchmarkService.cs"));
        int verified = campaign.IndexOf("using var snapshot = await DiffusersBenchmarkSnapshot.OpenAsync(linked.Token)", StringComparison.Ordinal);
        int prep = campaign.IndexOf("_runtime.PrepareForExclusiveMediaAsync", StringComparison.Ordinal);
        int stop = campaign.IndexOf("_process.StopMedia()", StringComparison.Ordinal);
        int firstClock = campaign.IndexOf("var coldClock = Stopwatch.StartNew()", StringComparison.Ordinal);
        int early = campaign.IndexOf("DiffusersBenchmarkSnapshot.RequirePriorColdExit();", StringComparison.Ordinal);
        int acquire = campaign.IndexOf(".AcquireAsync(", StringComparison.Ordinal);
        int queued = campaign.IndexOf("DiffusersBenchmarkSnapshot.RequirePriorColdExit();", acquire, StringComparison.Ordinal);
        Assert.True(early >= 0 && early < acquire && acquire < queued && queued < verified
            && verified < prep && prep < stop && stop < firstClock);
        Assert.Contains("GenerateBenchmarkAsync(challenge, snapshot, linked.Token)", campaign, StringComparison.Ordinal);
        Assert.Contains(".StartAsync(_runtime, mediaLease, snapshot, linked.Token)", campaign, StringComparison.Ordinal);
        string engine = File.ReadAllText(Path.Combine(server, "ManagedDiffusersImageEngine.cs"));
        Assert.Contains("GenerateCoreAsync(request, progress, null, ct)", engine, StringComparison.Ordinal);
        Assert.Contains("snapshot.HoldUntilColdExit(process)", engine, StringComparison.Ordinal);
        string resident = File.ReadAllText(Path.Combine(server, "ManagedDiffusersResidentSession.cs"));
        Assert.Contains("session._benchmarkSnapshot = snapshot.Retain();", resident, StringComparison.Ordinal);
        Assert.Contains("Interlocked.Exchange(ref _benchmarkSnapshot, null)?.Dispose();", resident, StringComparison.Ordinal);
        string lease = File.ReadAllText(Path.Combine(server, "DiffusersBenchmarkSnapshot.cs"));
        Assert.Contains("DiffusersZImageLocalSnapshot.OpenVerifiedAsync(ManagedDiffusersImageEngine.ModelRoot", lease, StringComparison.Ordinal);
    }

    private sealed class TrackedLease(IDisposable inner) : IDisposable
    {
        internal int Disposals { get; private set; }
        public void Dispose()
        {
            Disposals++;
            inner.Dispose();
        }
    }

    private sealed class TinySnapshot : IDisposable
    {
        private readonly DirectoryInfo _root = System.IO.Directory.CreateTempSubdirectory("parux-diffusers-snapshot-");
        internal string Directory => _root.FullName;
        internal string FilePath => Path.Combine(Directory, "weights.safetensors");
        internal IReadOnlyList<PinnedLocalMediaSnapshot.Entry> Entries { get; }

        internal TinySnapshot()
        {
            byte[] weightBytes = [1, 2, 3];
            File.WriteAllBytes(FilePath, weightBytes);
            Entries = [new("weights.safetensors", weightBytes.Length, Convert.ToHexString(SHA256.HashData(weightBytes)), true)];
        }

        internal Task<IDisposable> VerifyAsync(CancellationToken ct) =>
            PinnedLocalMediaSnapshot.OpenVerifiedAsync(Directory, Entries, ct);

        public void Dispose() => _root.Delete(recursive: true);
    }
}
