using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Live 2026-12-07: the quick tuning step put the chat model back, then the full optimization raced its isolated servers
/// beside it (two Qwen3.8-27B processes, 15.8 of 16.3 GB). The resident model must be stopped first and restored after.
/// </summary>
public sealed class RuntimeOptimizationResidentTextTests
{
    [Fact]
    public async Task A_serving_chat_model_is_stopped_before_measuring_and_reported_for_restore()
    {
        int stops = 0;
        bool restore = await RuntimeOptimizationService.ReleaseResidentTextAsync(
            _ => Task.FromResult(true), () => { stops++; return true; }, CancellationToken.None);

        Assert.True(restore);
        Assert.Equal(1, stops);
    }

    [Fact]
    public async Task No_serving_model_means_nothing_to_restore()
    {
        bool restore = await RuntimeOptimizationService.ReleaseResidentTextAsync(
            _ => Task.FromResult(false), () => true, CancellationToken.None);

        Assert.False(restore);
    }

    [Fact]
    public async Task A_model_that_will_not_stop_fails_the_run_instead_of_measuring_beside_it()
    {
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RuntimeOptimizationService.ReleaseResidentTextAsync(_ => Task.FromResult(true), () => false, CancellationToken.None));

        Assert.Contains("did not stop", error.Message);
    }
}
