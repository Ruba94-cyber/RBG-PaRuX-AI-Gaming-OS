using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechPackageEnvironmentLossTests
{
    private sealed class FrozenTime : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    [Fact]
    public async Task Queued_reader_that_observes_absence_retires_the_earlier_positive_snapshot()
    {
        var status = new SpeechPackageStatusProbe(new FrozenTime());
        var admission = new SpeechProcessAdmission(() => false);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int probeCalls = 0;
        async Task<(int ExitCode, string Stdout)> Probe(long _, CancellationToken ct)
        {
            if (++probeCalls == 1)
            {
                await pending.Task.WaitAsync(ct);
                return (0, "True\nTrue");
            }
            return (0, "False\nFalse");
        }

        Task<SpeechEngineStatus> first = status.ReadAsync(admission, () => true, Probe, default);
        int observations = 0;
        Task<SpeechEngineStatus> queued = status.ReadAsync(admission, () => ++observations == 1, Probe, default);
        pending.SetResult();
        Assert.True((await first.WaitAsync(TimeSpan.FromSeconds(5))).SttInstalled);
        Assert.False((await queued.WaitAsync(TimeSpan.FromSeconds(5))).SttInstalled);
        Assert.Equal(2, observations);
        Assert.False((await status.ReadAsync(admission, () => true, Probe, default)).SttInstalled);
        Assert.Equal(2, probeCalls);
    }

    [Fact]
    public async Task Inflight_result_admitted_before_observed_absence_is_not_published_after_return()
    {
        var status = new SpeechPackageStatusProbe(new FrozenTime());
        var admission = new SpeechProcessAdmission(() => false);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int probeCalls = 0;
        async Task<(int ExitCode, string Stdout)> Probe(long _, CancellationToken ct)
        {
            if (++probeCalls == 1)
            {
                await pending.Task.WaitAsync(ct);
                return (0, "True\nTrue");
            }
            return (0, "False\nFalse");
        }

        Task<SpeechEngineStatus> first = status.ReadAsync(admission, () => true, Probe, default);
        Assert.False((await status.ReadAsync(admission, () => false, Probe, default)).SttInstalled);
        pending.SetResult();
        Assert.False((await first.WaitAsync(TimeSpan.FromSeconds(5))).SttInstalled);
        Assert.False((await status.ReadAsync(admission, () => true, Probe, default)).SttInstalled);
        Assert.Equal(2, probeCalls);
    }
}
