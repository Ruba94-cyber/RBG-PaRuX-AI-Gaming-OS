using PaRuX.Contracts;
using PaRuX.Server.CapabilityProfiler;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CapabilityProfilerBindingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-cap-probe-binding-" + Guid.NewGuid().ToString("N"));
    private readonly CapabilityProfilerStore _store;

    public CapabilityProfilerBindingTests() => _store = new CapabilityProfilerStore(_root);

    [Fact]
    public async Task Resident_profiling_attributes_results_to_the_captured_launch_without_resolving_a_role_assignment()
    {
        var actual = Target("resident.gguf");
        var client = new ProbeClient(_ => CompletionResult.Ok("fixture response"));
        var service = new CapabilityProfilerService(_store, client,
            _ => Task.FromResult<CapabilityProfilerService.ProfileTarget?>(actual),
            (_, _) => throw new InvalidOperationException("Profiling a resident model may not route or load another one."));
        CapabilityProfileRunDto run = await service.StartRunAsync(null, CancellationToken.None);

        Assert.Equal(actual.ModelPath, run.ModelPath);
        Assert.Equal(actual.ActiveRole, run.Role);
        var finished = await ReadTerminalAsync(run.Id);
        Assert.Equal(CapabilityProfileRunStatus.Completed, finished.Status);
        Assert.True(client.Calls > 0);
        Assert.Equal(client.Calls, _store.GetResultsForModel(actual.ModelPath).Count);
        Assert.Null(_store.GetModelSummary(Path.Combine(_root, "assigned-default.gguf")));
    }

    [Fact]
    public async Task Routed_path_without_the_matching_resident_launch_does_not_run()
    {
        var client = new ProbeClient(_ => throw new InvalidOperationException("No profiling call is expected."));
        var service = new CapabilityProfilerService(_store, client,
            _ => Task.FromResult<CapabilityProfilerService.ProfileTarget?>(Target("other.gguf")),
            (_, _) => Task.FromResult(new RuntimeLoadResult
            {
                Role = "coding", Success = true, ModelPath = Path.Combine(_root, "requested.gguf")
            }));

        CapabilityProfileRunDto run = await service.StartRunAsync("coding", CancellationToken.None);
        Assert.Equal(CapabilityProfileRunStatus.Error, run.Status);
        Assert.Empty(run.ModelPath);
        Assert.Equal(0, client.Calls);
        Assert.Empty(_store.GetResults(run.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_launch_generation_or_provider_never_creates_a_completed_mixed_profile(bool sameEndpoint)
    {
        var original = Target("resident.gguf");
        var current = original;
        var client = new ProbeClient(call =>
        {
            if (call == 2) current = sameEndpoint
                ? original with { LaunchGeneration = new object() }
                : original with { ProviderEndpoint = "http://127.0.0.1:1235" };
            return CompletionResult.Ok("fixture response");
        });
        var service = new CapabilityProfilerService(_store, client,
            _ => Task.FromResult<CapabilityProfilerService.ProfileTarget?>(current),
            (_, _) => throw new InvalidOperationException("No role change is expected."));

        var run = await service.StartRunAsync(null, CancellationToken.None);
        var finished = await ReadTerminalAsync(run.Id);
        Assert.Equal(CapabilityProfileRunStatus.Error, finished.Status);
        Assert.Contains("launch changed", finished.Error);
        Assert.Equal(2, client.Calls);
        Assert.Single(_store.GetResults(run.Id)); // The first sample is available for diagnostics.
        Assert.Null(_store.GetModelSummary(original.ModelPath)); // None are credited to capability.
    }

    [Fact]
    public async Task Provider_failure_is_not_counted_as_a_model_capability_failure()
    {
        var target = Target("resident.gguf");
        var client = new ProbeClient(call => call == 2 ? CompletionResult.Failure("fixture transport failure")
            : CompletionResult.Ok("fixture response"));
        var service = new CapabilityProfilerService(_store, client,
            _ => Task.FromResult<CapabilityProfilerService.ProfileTarget?>(target),
            (_, _) => throw new InvalidOperationException("No role change is expected."));
        var run = await service.StartRunAsync(null, CancellationToken.None);

        var finished = await ReadTerminalAsync(run.Id);
        Assert.Equal(CapabilityProfileRunStatus.Error, finished.Status);
        Assert.Contains("did not complete a probe", finished.Error);
        Assert.Single(_store.GetResults(run.Id));
        Assert.Null(_store.GetModelSummary(target.ModelPath));
    }

    [Fact]
    public async Task An_interrupted_probe_cannot_leave_the_profile_marked_running()
    {
        var target = Target("resident.gguf");
        var client = new ProbeClient(_ => throw new OperationCanceledException());
        var service = new CapabilityProfilerService(_store, client,
            _ => Task.FromResult<CapabilityProfilerService.ProfileTarget?>(target),
            (_, _) => throw new InvalidOperationException("No role change is expected."));
        var run = await service.StartRunAsync(null, CancellationToken.None);

        var finished = await ReadTerminalAsync(run.Id);
        Assert.Equal(CapabilityProfileRunStatus.Error, finished.Status);
        Assert.Contains("interrupted", finished.Error);
        Assert.Empty(_store.GetResults(run.Id));
    }

    private CapabilityProfilerService.ProfileTarget Target(string file) =>
        new(Path.Combine(_root, file), "standard", "http://127.0.0.1:1234", new object());

    private async Task<CapabilityProfileRunDto> ReadTerminalAsync(string id)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            if (_store.GetRun(id) is { } run && run.Status != CapabilityProfileRunStatus.Running) return run;
            await Task.Delay(TimeSpan.FromMilliseconds(20), limit.Token);
        }
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_root, "capability-profiles.db"));
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class ProbeClient(Func<int, CompletionResult> onCall) : ILocalCompletionClient
    {
        public int Calls { get; private set; }
        public Task<CompletionResult> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken) =>
            Task.FromResult(onCall(++Calls));
    }
}
