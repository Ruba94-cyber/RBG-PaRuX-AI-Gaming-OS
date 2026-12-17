using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelBenchmarkInputBindingTests : IDisposable
{
    private readonly DirectoryInfo _history = Directory.CreateTempSubdirectory("parux-benchmark-input-fixture-");
    private readonly DirectoryInfo _models = Directory.CreateDirectory(Path.Combine(ModelDownloadService.ModelsDirectory,
        "parux-benchmark-fixture-" + Guid.NewGuid().ToString("N")));

    private string FileWith(string name, byte[] bytes)
    {
        string path = Path.Combine(_models.FullName, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mutated_queued_file_or_later_split_part_never_reaches_runner(bool split)
    {
        string active = FileWith("current.gguf", [1]);
        string queued = FileWith(split ? "queued-00001-of-00002.gguf" : "queued.gguf", [2]);
        string changed = split ? FileWith("queued-00002-of-00002.gguf", [3]) : queued;
        var runner = new ControlledRunner(active);
        var service = new ModelBenchmarkService(new ModelBenchmarkStore(_history.FullName), runner);
        var first = Start(service, active);
        try
        {
            await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var later = Start(service, queued);
            DateTime originalWrite = File.GetLastWriteTimeUtc(changed);
            File.WriteAllBytes(changed, [10, 11, 12]);
            File.SetLastWriteTimeUtc(changed, originalWrite);
            runner.Exit.TrySetResult(true);
            Assert.Equal("completed", (await WaitAsync(service, first.Id)).Status);
            var outcome = await WaitAsync(service, later.Id);
            Assert.Equal("failed", outcome.Status);
            Assert.Null(outcome.TokensPerSecond);
            Assert.Equal(0, runner.OtherCalls);
        }
        finally { runner.Exit.TrySetResult(true); }
    }

    [Fact]
    public async Task Unchanged_complete_split_retains_existing_native_runner_entry_point()
    {
        string entry = FileWith("whole-00001-of-00002.gguf", [1, 2]);
        FileWith("whole-00002-of-00002.gguf", [3]);
        var runner = new ControlledRunner(waitOn: null);
        var service = new ModelBenchmarkService(new ModelBenchmarkStore(_history.FullName), runner);

        var completed = await WaitAsync(service, Start(service, entry).Id);
        Assert.Equal("completed", completed.Status);
        Assert.Equal(45, completed.TokensPerSecond);
        Assert.Null(completed.InputFileObservation);
        Assert.Null(ModelBenchmarkInput.ReadSingleFileObservation(new FileInfo(entry)));
        Assert.Equal(entry, runner.LastPath);
    }

    [Fact]
    public async Task Cancelling_a_runner_that_returns_success_late_cannot_credit_throughput()
    {
        string path = FileWith("cancel.gguf", [15]);
        var runner = new ControlledRunner(path);
        var service = new ModelBenchmarkService(new ModelBenchmarkStore(_history.FullName), runner);

        var created = Start(service, path);
        try
        {
            await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(service.Cancel(created.Id));
            runner.Exit.TrySetResult(true);
            var cancelled = await WaitAsync(service, created.Id);
            Assert.Equal("cancelled", cancelled.Status);
            Assert.Null(cancelled.TokensPerSecond);
        }
        finally { runner.Exit.TrySetResult(true); }
    }

    [Fact]
    public async Task Active_file_is_read_shared_on_Windows_or_rechecked_if_host_allows_replace()
    {
        string path = FileWith("running.gguf", [16]);
        var runner = new ControlledRunner(path);
        var service = new ModelBenchmarkService(new ModelBenchmarkStore(_history.FullName), runner);

        var created = Start(service, path);
        try
        {
            await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (OperatingSystem.IsWindows())
            {
                Assert.ThrowsAny<IOException>(() => File.WriteAllBytes(path, [17, 18]));
                runner.Exit.TrySetResult(true);
                Assert.Equal("completed", (await WaitAsync(service, created.Id)).Status);
            }
            else
            {
                DateTime originalWrite = File.GetLastWriteTimeUtc(path);
                File.Move(path, path + ".fixture-old");
                File.WriteAllBytes(path, [17, 18]);
                File.SetLastWriteTimeUtc(path, originalWrite);
                runner.Exit.TrySetResult(true);
                var outcome = await WaitAsync(service, created.Id);
                Assert.Equal("failed", outcome.Status);
                Assert.Null(outcome.TokensPerSecond);
            }
        }
        finally { runner.Exit.TrySetResult(true); }
    }

    [Fact]
    public async Task Incomplete_split_is_rejected_before_it_can_be_queued()
    {
        string path = FileWith("missing-00001-of-00002.gguf", [20]);
        var runner = new ControlledRunner(waitOn: null);
        var service = new ModelBenchmarkService(new ModelBenchmarkStore(_history.FullName), runner);
        ModelBenchmarkRun? accidentallyQueued = null;
        Exception? refusal = Record.Exception(() => { accidentallyQueued = Start(service, path); });
        if (accidentallyQueued is not null) await WaitAsync(service, accidentallyQueued.Id);
        Assert.IsType<InvalidDataException>(refusal);
        Assert.Empty(service.ListRuns());
    }

    private static ModelBenchmarkRun Start(ModelBenchmarkService service, string path) =>
        service.Start(new ModelBenchmarkRequest { ModelPath = path, Label = "Benchmark fixture" });

    private static async Task<ModelBenchmarkRun> WaitAsync(ModelBenchmarkService service, string id)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            if (service.Get(id) is { Status: "completed" or "failed" or "cancelled" } row) return row;
            await Task.Delay(20);
        }
        throw new TimeoutException("The benchmark fixture did not finish.");
    }

    private sealed class ControlledRunner(string? waitOn) : IModelBenchmarkRunner
    {
        private int _otherCalls;
        internal int OtherCalls => Volatile.Read(ref _otherCalls);
        internal string? LastPath { get; private set; }
        internal TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ModelBenchmarkMeasurement> RunAsync(string path, CancellationToken ignoredCancellation)
        {
            LastPath = path;
            if (path == waitOn)
            {
                Entered.TrySetResult(true);
                await Exit.Task;
            }
            else Interlocked.Increment(ref _otherCalls);
            return new ModelBenchmarkMeasurement(45, 128, 3, "CUDA", "CUDA | Fixture GPU");
        }
    }

    public void Dispose()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_history.FullName, "model-benchmarks.db"));
                if (Directory.Exists(_models.FullName)) _models.Delete(recursive: true);
                if (Directory.Exists(_history.FullName)) _history.Delete(recursive: true);
                return;
            }
            catch (IOException) when (attempt < 5) { Thread.Sleep(20); }
        }
    }
}
