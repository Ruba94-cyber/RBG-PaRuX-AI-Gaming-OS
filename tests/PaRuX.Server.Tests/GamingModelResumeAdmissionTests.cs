using System.Net;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GamingModelResumeAdmissionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Caller_cancellation_preserves_exact_pause_until_next_allowed_resume(bool beforeReview)
    {
        using var run = new Fixture();
        var original = await run.PauseForGamingAsync();
        using var caller = new CancellationTokenSource();
        if (beforeReview) caller.Cancel();
        Task<int> pending = run.Service.ResumeGamingPausedAsync(caller.Token);
        if (!beforeReview)
        {
            await run.Wire.HeadWaiting.Task.WaitAsync(run.Timeout);
            caller.Cancel();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(beforeReview ? 1 : 2, run.Wire.HeadCount);
        Assert.Equal(0, run.Wire.BodyCount);
        run.ExpectGamingPause(original);

        run.Wire.AllowHead.TrySetResult();
        Assert.Equal(1, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        run.Wire.AllowBody.TrySetResult();
        await run.ExpectSuccessorAsync(original);
    }

    [Fact]
    public async Task Simultaneous_returns_share_one_attempt_and_cancellation_after_acceptance_does_not_restore_it()
    {
        using var run = new Fixture();
        var original = await run.PauseForGamingAsync();
        using var caller = new CancellationTokenSource();
        Task<int> pending = run.Service.ResumeGamingPausedAsync(caller.Token);
        await run.Wire.HeadWaiting.Task.WaitAsync(run.Timeout);

        Assert.Equal(0, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        Assert.Equal(2, run.Wire.HeadCount);
        run.ExpectGamingPause(original);
        run.Wire.AllowHead.TrySetResult();
        Assert.Equal(1, await pending.WaitAsync(run.Timeout));
        await run.Wire.BodyWaiting.Task.WaitAsync(run.Timeout);
        caller.Cancel();

        Assert.Equal(0, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        run.Wire.AllowBody.TrySetResult();
        await run.ExpectSuccessorAsync(original);
        Assert.Equal(2, run.Wire.HeadCount);
    }

    [Fact]
    public async Task Gaming_reentry_during_review_leaves_only_the_original_pause_for_a_fresh_return()
    {
        using var run = new Fixture();
        var original = await run.PauseForGamingAsync();
        Task<int> stale = run.Service.ResumeGamingPausedAsync(run.Timeout);
        await run.Wire.HeadWaiting.Task.WaitAsync(run.Timeout);
        run.Gaming = true;
        run.Wire.AllowHead.TrySetResult();

        Assert.Equal(0, await stale.WaitAsync(run.Timeout));
        Assert.Equal(0, run.Wire.BodyCount);
        run.ExpectGamingPause(original);

        run.Gaming = false;
        Assert.Equal(1, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        run.Wire.AllowBody.TrySetResult();
        await run.ExpectSuccessorAsync(original);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_cancel_or_removal_before_admission_is_not_rolled_back_by_the_old_return(bool remove)
    {
        using var run = new Fixture();
        var original = await run.PauseForGamingAsync();
        Task<int> stale = run.Service.ResumeGamingPausedAsync(run.Timeout);
        await run.Wire.HeadWaiting.Task.WaitAsync(run.Timeout);

        Assert.True(remove ? run.Service.Remove(original.Id) : run.Service.Cancel(original.Id));
        run.Wire.AllowHead.TrySetResult();
        Assert.Equal(0, await stale.WaitAsync(run.Timeout));
        Assert.Equal(0, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        Assert.Equal(0, run.Wire.BodyCount);
        if (remove) Assert.Empty(run.Service.List());
        else Assert.Equal("cancelled", Assert.Single(run.Service.List()).Status);
    }

    [Fact]
    public async Task Explicit_resume_does_not_wait_for_background_review_or_allow_a_second_successor()
    {
        using var run = new Fixture();
        var original = await run.PauseForGamingAsync();
        Task<int> stale = run.Service.ResumeGamingPausedAsync(run.Timeout);
        await run.Wire.HeadWaiting.Task.WaitAsync(run.Timeout);

        // A later explicit action gets its own normal job even while the old HEAD is held.
        ModelDownloadStatus manual = await run.Service.CreateDownloadAsync(new() { ResumeFromDownloadId = original.Id }, run.Timeout);
        await run.Wire.BodyWaiting.Task.WaitAsync(run.Timeout);
        Assert.False(stale.IsCompleted);
        run.Wire.AllowHead.TrySetResult();
        Assert.Equal(0, await stale.WaitAsync(run.Timeout));
        Assert.Equal(0, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        run.Wire.AllowBody.TrySetResult();

        Assert.Equal(manual.Id, (await run.ExpectSuccessorAsync(original)).Id);
        Assert.Equal(3, run.Wire.HeadCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_or_cancelled_manual_keeps_pause_for_a_fresh_event_without_reviving_old_review(bool cancel)
    {
        using var run = new Fixture();
        var original = await run.PauseForGamingAsync();
        run.Wire.BlockThirdHead = true;
        Task<int> old = run.Service.ResumeGamingPausedAsync(run.Timeout);
        await run.Wire.HeadWaiting.Task.WaitAsync(run.Timeout);

        using var owner = CancellationTokenSource.CreateLinkedTokenSource(run.Timeout);
        Task<ModelDownloadStatus> manual = run.Service.CreateDownloadAsync(new() { ResumeFromDownloadId = original.Id }, owner.Token);
        await run.Wire.ThirdHeadWaiting.Task.WaitAsync(run.Timeout);
        Assert.Equal(0, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        if (cancel)
        {
            owner.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manual);
        }
        else
        {
            run.Space.Available = 0;
            run.Wire.AllowThirdHead.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => manual);
            run.Space.Available = long.MaxValue;
        }

        Assert.False(old.IsCompleted);
        run.ExpectGamingPause(original);
        run.Wire.AllowHead.TrySetResult();
        Assert.Equal(0, await old.WaitAsync(run.Timeout));
        Assert.Equal(0, run.Wire.BodyCount);
        run.ExpectGamingPause(original);

        Assert.Equal(1, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        run.Wire.AllowBody.TrySetResult();
        await run.ExpectSuccessorAsync(original);
        Assert.Equal(4, run.Wire.HeadCount);
    }

    [Fact]
    public async Task Two_overlapping_manual_reviews_block_auto_and_the_loser_cannot_reopen_an_accepted_pause()
    {
        using var run = new Fixture();
        var original = await run.PauseForGamingAsync();
        Task<ModelDownloadStatus> first = run.Service.CreateDownloadAsync(new() { ResumeFromDownloadId = original.Id }, run.Timeout);
        await run.Wire.HeadWaiting.Task.WaitAsync(run.Timeout);
        Assert.Equal(0, await run.Service.ResumeGamingPausedAsync(run.Timeout));

        ModelDownloadStatus second = await run.Service.CreateDownloadAsync(new() { ResumeFromDownloadId = original.Id }, run.Timeout);
        await run.Wire.BodyWaiting.Task.WaitAsync(run.Timeout);
        run.Wire.AllowHead.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);

        Assert.Equal(0, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        Assert.Equal(3, run.Wire.HeadCount);
        run.Wire.AllowBody.TrySetResult();
        Assert.Equal(second.Id, (await run.ExpectSuccessorAsync(original)).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Explicit_cancel_or_removal_also_retires_a_pending_manual_review(bool remove)
    {
        using var run = new Fixture();
        var original = await run.PauseForGamingAsync();
        Task<ModelDownloadStatus> attempt = run.Service.CreateDownloadAsync(new() { ResumeFromDownloadId = original.Id }, run.Timeout);
        await run.Wire.HeadWaiting.Task.WaitAsync(run.Timeout);
        Assert.True(remove ? run.Service.Remove(original.Id) : run.Service.Cancel(original.Id));
        run.Wire.AllowHead.TrySetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => attempt);
        Assert.Equal(0, await run.Service.ResumeGamingPausedAsync(run.Timeout));
        Assert.Equal(0, run.Wire.BodyCount);
        if (remove) Assert.Empty(run.Service.List());
        else Assert.Equal("cancelled", Assert.Single(run.Service.List()).Status);
    }

    private sealed class FreeSpace : IModelDestinationSpaceProvider
    {
        private long _bytes = long.MaxValue;
        public long Available { get => Interlocked.Read(ref _bytes); set => Interlocked.Exchange(ref _bytes, value); }
        public long? GetAvailableBytes(string destinationDirectory) => Available;
    }

    private sealed class Fixture : IDisposable
    {
        private const string Revision = "9a7c12bc01124d90908e029e733152c949f64f57";
        private const string FileName = "fixture-resume.gguf";
        private readonly CancellationTokenSource _lifetime = new(TimeSpan.FromSeconds(15));
        private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-gaming-resume-" + Guid.NewGuid().ToString("N"));
        private readonly IDisposable _library;
        private readonly HttpClient _client;
        private bool _gaming = true;
        public readonly PausedWire Wire = new();
        public readonly FreeSpace Space = new();
        public readonly ModelDownloadService Service;

        public Fixture()
        {
            Directory.CreateDirectory(_root);
            _library = ModelDownloadService.UseModelsDirectoryForTests(_root);
            _client = new HttpClient(Wire);
            Service = new ModelDownloadService(_client, _client, destinationSpaceProvider: Space) { GamingActive = () => Gaming };
        }

        public CancellationToken Timeout => _lifetime.Token;
        public bool Gaming { get => Volatile.Read(ref _gaming); set => Volatile.Write(ref _gaming, value); }

        public async Task<ModelDownloadStatus> PauseForGamingAsync()
        {
            var original = await Service.CreateDownloadAsync(new()
            {
                RepoId = "fixture/gaming-resume", FileName = FileName, Revision = Revision,
                DownloadUrl = $"https://huggingface.co/fixture/gaming-resume/resolve/{Revision}/{FileName}"
            }, Timeout);
            while (Service.Get(original.Id)?.Status != "paused") await Task.Delay(10, Timeout);
            ExpectGamingPause(original);
            Gaming = false;
            return original;
        }

        public void ExpectGamingPause(ModelDownloadStatus original)
        {
            var row = Assert.Single(Service.List());
            Assert.Equal(original.Id, row.Id);
            Assert.Equal("paused", row.Status);
            Assert.Equal("Paused for Gaming", row.Error);
        }

        public async Task<ModelDownloadStatus> ExpectSuccessorAsync(ModelDownloadStatus original)
        {
            ModelDownloadStatus successor;
            while (true)
            {
                successor = Assert.Single(Service.List().Where(row => row.Id != original.Id));
                if (successor.Status is "completed" or "failed" or "cancelled") break;
                await Task.Delay(10, Timeout);
            }
            Assert.Equal("completed", successor.Status);
            Assert.Equal(1, Wire.BodyCount);
            Assert.Equal(PausedWire.Bytes, File.ReadAllBytes(Path.Combine(_root, FileName)));
            return successor;
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            foreach (var row in Service.List()) Service.Cancel(row.Id);
            Wire.AllowHead.TrySetResult();
            Wire.AllowThirdHead.TrySetResult();
            Wire.AllowBody.TrySetResult();
            _client.Dispose();
            _library.Dispose();
            _lifetime.Dispose();
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private sealed class PausedWire : HttpMessageHandler
    {
        public static readonly byte[] Bytes = [1, 2, 3, 4, 5, 6, 7, 8];
        public readonly TaskCompletionSource HeadWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowHead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockThirdHead { get; set; }
        public readonly TaskCompletionSource ThirdHeadWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowThirdHead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource BodyWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowBody = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _heads;
        private int _bodies;
        public int HeadCount => Volatile.Read(ref _heads);
        public int BodyCount => Volatile.Read(ref _bodies);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Head)
            {
                int ordinal = Interlocked.Increment(ref _heads);
                if (ordinal == 2)
                {
                    HeadWaiting.TrySetResult();
                    await AllowHead.Task.WaitAsync(ct);
                }
                else if (ordinal == 3 && BlockThirdHead)
                {
                    ThirdHeadWaiting.TrySetResult();
                    await AllowThirdHead.Task.WaitAsync(ct);
                }
            }
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Interlocked.Increment(ref _bodies);
                BodyWaiting.TrySetResult();
                await AllowBody.Task.WaitAsync(ct);
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes) };
        }
    }
}
