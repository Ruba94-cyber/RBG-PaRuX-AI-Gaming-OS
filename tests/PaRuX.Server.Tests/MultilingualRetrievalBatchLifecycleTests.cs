using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MultilingualRetrievalBatchLifecycleTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Idle_and_shutdown_do_not_retire_a_generation_between_slices_of_one_batch()
    {
        var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        Fixture.Resource original = fixture.Current!;
        Task<IReadOnlyList<int?>> pending = Task.Run(() => fixture.Run(5, 2, (start, size) =>
        {
            if (start == 0)
            {
                entered.SetResult();
                if (!release.Wait(Limit)) throw new TimeoutException("Test did not release its borrowed batch.");
            }
            Assert.Same(original, fixture.Current);
            Assert.False(original.Disposed);
            Assert.Equal(1, fixture.Active);
            return Enumerable.Range(start, size).Select(i => i == 2 ? (int?)null : i).ToArray();
        }));

        try
        {
            await entered.Task.WaitAsync(Limit);
            Assert.False(fixture.UnloadIdle());
            fixture.Close();
            Assert.Equal(0, original.DisposeCalls);
            Assert.Equal(new int?[] { null, null }, fixture.Run(2, 1, (_, _) =>
                throw new InvalidOperationException("Closed admission may not execute a slice.")));
            Assert.Equal(1, fixture.LoadChecks);
        }
        finally { release.Set(); }

        Assert.Equal(new int?[] { 0, 1, null, 3, 4 }, await pending.WaitAsync(Limit));
        Assert.Equal(1, original.DisposeCalls);
        Assert.Equal(0, fixture.Active);
        fixture.Close();
        Assert.Equal(1, original.DisposeCalls);
    }

    [Fact]
    public void Idle_first_reloads_one_generation_for_the_next_batch_and_shutdown_first_prevents_any_work()
    {
        var fixture = new Fixture();
        var old = fixture.Current!;
        Assert.True(fixture.UnloadIdle());
        Assert.True(old.Disposed);
        Fixture.Resource? reloaded = null;
        Assert.Equal(new int?[] { 0, 1, 2 }, fixture.Run(3, 2, (start, size) =>
        {
            reloaded ??= fixture.Current;
            Assert.NotSame(old, fixture.Current);
            Assert.Same(reloaded, fixture.Current);
            return Enumerable.Range(start, size).Select(i => (int?)i).ToArray();
        }));
        Assert.Equal(1, fixture.LoadChecks);
        Assert.Equal(0, fixture.Active);

        var closedFirst = new Fixture();
        var prior = closedFirst.Current!;
        closedFirst.Close();
        Assert.Equal(1, prior.DisposeCalls);
        Assert.Equal(new int?[] { null, null }, closedFirst.Run(2, 1, (_, _) =>
            throw new InvalidOperationException("Closed admission may not execute a slice.")));
        Assert.Equal(0, closedFirst.LoadChecks);
    }

    [Fact]
    public void Both_closed_real_providers_return_aligned_null_results_without_loading_files()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-multilingual-closed-");
        try
        {
            using var e5 = new MultilingualE5EmbeddingProvider(temp.FullName);
            using var reranker = new MultilingualRerankerProvider(temp.FullName);
            e5.Dispose();
            reranker.Dispose();
            var queries = Enumerable.Repeat("ordinary fixture text", 25).ToArray();
            Assert.Null(e5.TryEmbed("query"));
            var embedded = e5.TryEmbedBatch(queries);
            var scored = reranker.TryScoreBatch("query", queries);
            Assert.Equal(queries.Length, embedded.Count);
            Assert.Equal(queries.Length, scored.Count);
            Assert.All(embedded, item => Assert.Null(item));
            Assert.All(scored, item => Assert.Null(item));
            Assert.False(e5.IsLoaded);
            Assert.False(reranker.IsLoaded);
            Assert.Empty(temp.EnumerateFileSystemInfos());
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class Fixture
    {
        private readonly object _gate = new();
        private int _active, _loadChecks;
        private bool _closed;
        internal int Active => Volatile.Read(ref _active);
        internal int LoadChecks => Volatile.Read(ref _loadChecks);
        internal Resource? Current { get; private set; } = new();

        internal sealed class Resource
        {
            internal int DisposeCalls { get; private set; }
            internal bool Disposed => DisposeCalls != 0;
            internal void Dispose() => DisposeCalls++;
        }

        internal IReadOnlyList<int?> Run(int count, int size, Func<int, int, int?[]> slice) =>
            MultilingualRetrievalBatch.Run(count, size,
                () => InferenceIdleAdmission.TryEnter(_gate, ref _active, ref _closed),
                () =>
                {
                    Interlocked.Increment(ref _loadChecks);
                    lock (_gate) Current ??= new();
                    return true;
                }, slice, () =>
                {
                    if (InferenceIdleAdmission.ExitForShutdown(_gate, ref _active, ref _closed)) Retire();
                });

        internal bool UnloadIdle()
        {
            lock (_gate)
            {
                if (_closed || Active != 0 || Current == null) return false;
                Retire();
                return true;
            }
        }

        internal void Close()
        {
            if (InferenceIdleAdmission.Close(_gate, ref _active, ref _closed)) Retire();
        }

        private void Retire()
        {
            Resource? old;
            lock (_gate) { old = Current; Current = null; }
            old?.Dispose();
        }
    }
}
