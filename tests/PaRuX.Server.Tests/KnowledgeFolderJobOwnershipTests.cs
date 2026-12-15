using System.Reflection;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeFolderJobOwnershipTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-folder-owner-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Concurrent_starts_have_one_worker_and_one_exact_cancel_owner()
    {
        using Rig rig = CreateRig();
        object settingsGate = typeof(KnowledgeSettingsStore)
            .GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rig.Service.Settings)!;
        using var holdFirstCheckpoint = new ManualResetEventSlim();
        using var workers = new CountdownEvent(2);
        int calls = 0;
        rig.Service.GamingActive = () =>
        {
            if (Interlocked.Increment(ref calls) <= 2)
            {
                workers.Signal();
                holdFirstCheckpoint.Wait(TimeSpan.FromSeconds(25));
            }
            return true;
        };

        var first = new StartThread(rig.Service, rig.SourceId);
        var second = new StartThread(rig.Service, rig.SourceId);
        try
        {
            // Both old starts must be past their check for an existing job before BuildOptions can proceed.
            // With atomic admission the second instead waits at the folder-owner boundary.
            lock (settingsGate)
            {
                first.EnterAndWaitForMonitorOrCompletion();
                second.EnterAndWaitForMonitorOrCompletion();
            }
            Assert.True(await first.Result.WaitAsync(TimeSpan.FromSeconds(25)));
            Assert.True(await second.Result.WaitAsync(TimeSpan.FromSeconds(25)));
            Assert.False(workers.Wait(TimeSpan.FromSeconds(1)), "A second worker entered indexing for the same source.");
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.True(rig.Service.Cancel(rig.SourceId));
            holdFirstCheckpoint.Set();
            await WaitForState(rig, "cancelled");
            Assert.False(rig.Service.Cancel(rig.SourceId));
            Assert.Equal(0, rig.Index.Stats(rig.SourceId).files);
        }
        finally
        {
            rig.Service.Cancel(rig.SourceId);
            holdFirstCheckpoint.Set();
        }
    }

    [Fact]
    public async Task Exact_pause_and_resume_never_control_a_replacement_run_for_the_same_folder()
    {
        using Rig rig = CreateRig();
        int gaming = 1;
        rig.Service.GamingActive = () => Volatile.Read(ref gaming) == 1;
        Assert.True(rig.Service.Start(rig.SourceId));
        await WaitForState(rig, "paused");
        Guid old = Assert.IsType<Guid>(rig.Service.Status(rig.SourceId)?.ControlRevision);
        Assert.True(rig.Service.CancelRun(rig.SourceId, old));
        await WaitForState(rig, "cancelled");

        Assert.True(rig.Service.Start(rig.SourceId));
        await WaitForState(rig, "paused");
        Guid current = Assert.IsType<Guid>(rig.Service.Status(rig.SourceId)?.ControlRevision);
        Assert.NotEqual(old, current);
        Assert.False(rig.Service.PauseRun(rig.SourceId, old));
        Assert.False(rig.Service.ResumeRun(rig.SourceId, old));
        Assert.False(rig.Service.PauseRun(rig.SourceId, Guid.Empty));
        Assert.False(rig.Service.ResumeRun(rig.SourceId, Guid.Empty));
        Assert.True(rig.Service.PauseRun(rig.SourceId, current));
        Assert.True(rig.Service.ResumeRun(rig.SourceId, current));
        Volatile.Write(ref gaming, 0);
        await WaitForState(rig, "done");
        Assert.Equal(2, rig.Index.Stats(rig.SourceId).files);
    }

    [Fact]
    public async Task Dispose_cancels_owned_work_without_waiting_for_an_inflight_provider()
    {
        using Rig rig = CreateRig();
        using var releaseProvider = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.OnBatch = () =>
        {
            entered.TrySetResult();
            releaseProvider.Wait(TimeSpan.FromSeconds(25));
        };

        Assert.True(rig.Service.Start(rig.SourceId));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(25));
            await Task.Run(rig.Service.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(rig.Service.Start(rig.SourceId));
        }
        finally { releaseProvider.Set(); }

        await WaitForState(rig, "cancelled");
        Assert.False(rig.Service.Resume(rig.SourceId));
        // The non-cooperative first document may have committed; the next file cannot start.
        Assert.InRange(rig.Index.Stats(rig.SourceId).files, 0, 1);
    }

    [Fact]
    public async Task Different_source_remains_independently_owned_while_the_first_is_cancelled()
    {
        using Rig rig = CreateRig();
        string otherPath = Path.Combine(_root, "other");
        Directory.CreateDirectory(otherPath);
        File.WriteAllText(Path.Combine(otherPath, "other.txt"), "Independent brake inspection checklist.");
        string otherSource = rig.Sources.AddSource(otherPath).Id;
        int gaming = 1;
        rig.Service.GamingActive = () => Volatile.Read(ref gaming) == 1;

        Assert.True(rig.Service.Start(rig.SourceId));
        Assert.True(rig.Service.Start(otherSource));
        await WaitForState(rig, "paused");
        await WaitForState(rig, "paused", otherSource);
        Assert.True(rig.Service.Cancel(rig.SourceId));
        await WaitForState(rig, "cancelled");
        Assert.Equal("paused", rig.Service.Status(otherSource)?.State);

        Volatile.Write(ref gaming, 0);
        await WaitForState(rig, "done", otherSource);
        Assert.Equal(0, rig.Index.Stats(rig.SourceId).files);
        Assert.Equal(1, rig.Index.Stats(otherSource).files);
    }

    [Fact]
    public async Task Dispose_does_not_release_index_during_an_admitted_auto_tick_or_admit_a_new_tick()
    {
        using Rig rig = CreateRig();
        _ = rig.Index.Stats(rig.SourceId); // create schema before holding the next real SQL open
        using var releaseQuery = new ManualResetEventSlim();
        var queryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int queries = 0;
        rig.Index.ConfigureConnectionForTests = _ =>
        {
            Interlocked.Increment(ref queries);
            queryEntered.TrySetResult();
            releaseQuery.Wait(TimeSpan.FromSeconds(25));
        };
        Task<bool> tick = Task.Run(rig.Service.TryAutoRecoverTick);
        try
        {
            await queryEntered.Task.WaitAsync(TimeSpan.FromSeconds(25));
            await Task.Run(rig.Service.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { releaseQuery.Set(); }

        Assert.False(await tick.WaitAsync(TimeSpan.FromSeconds(25)));
        int afterTick = Volatile.Read(ref queries);
        rig.Service.StartAutoRecovery(); // disposed services must ignore new timer requests
        Assert.Null(typeof(KnowledgeJobService).GetField("_recoveryTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(rig.Service));
        Assert.False(rig.Service.TryAutoRecoverTick());
        Assert.Equal(afterTick, Volatile.Read(ref queries));
    }

    private static async Task WaitForState(Rig rig, string expected, string? sourceId = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (true)
        {
            string? state = rig.Service.Status(sourceId ?? rig.SourceId)?.State;
            if (state == expected) return;
            Assert.DoesNotContain(state, new[] { "done", "failed" });
            await Task.Delay(10, timeout.Token);
        }
    }

    private Rig CreateRig()
    {
        string docs = Path.Combine(_root, "documents");
        Directory.CreateDirectory(docs);
        File.WriteAllText(Path.Combine(docs, "one.txt"), "Coolant pump inspection worksheet.");
        File.WriteAllText(Path.Combine(docs, "two.txt"), "Engine oil level notes.");
        var provider = new FixtureEmbedder();
        var sources = new RagStore(new EmbeddingService(Path.Combine(_root, "emb")), Path.Combine(_root, "rag"));
        var index = new KnowledgeIndex(Path.Combine(_root, "index.db"), new KnowledgeIndexOptions(), provider);
        var settings = new KnowledgeSettingsStore(Path.Combine(_root, "settings.json"));
        settings.Save(new KnowledgeSettings { Profile = KnowledgeProfile.Performance });
        var service = new KnowledgeJobService(sources, settings,
            index: index, ocr: new UnavailableOcrEngine("fixture"), embedder: provider)
        {
            GamingActive = () => false
        };
        return new Rig(service, index, provider, sources, sources.AddSource(docs).Id);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "index.db"));
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "rag", "rag.db"));
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private sealed class StartThread
    {
        private readonly Thread _thread;
        public Task<bool> Result { get; }

        public StartThread(KnowledgeJobService service, string sourceId)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Result = completion.Task;
            _thread = new Thread(() =>
            {
                try { completion.SetResult(service.Start(sourceId)); }
                catch (Exception ex) { completion.SetException(ex); }
            }) { IsBackground = true };
        }

        public void EnterAndWaitForMonitorOrCompletion()
        {
            _thread.Start();
            Assert.True(SpinWait.SpinUntil(() => Result.IsCompleted || (_thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(25)), "A fixture Start did not reach its admission monitor.");
        }
    }

    private sealed record Rig(KnowledgeJobService Service, KnowledgeIndex Index, FixtureEmbedder Provider,
        RagStore Sources, string SourceId) : IDisposable
    {
        public void Dispose() => Service.Dispose();
    }

    private sealed class FixtureEmbedder : IRetrievalEmbeddingProvider
    {
        public Action? OnBatch { get; set; }
        public RetrievalEmbeddingIdentity Identity { get; } = new("fixture", "fixture", "1", 3, "none");
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0.05f;
        public float[]? TryEmbed(string text) => [1f, 0f, 0f];
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts)
        {
            OnBatch?.Invoke();
            return texts.Select(TryEmbed).ToArray();
        }
    }
}
