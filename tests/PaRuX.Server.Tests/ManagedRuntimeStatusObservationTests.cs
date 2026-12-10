using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedRuntimeStatusObservationTests
{
    [Fact]
    public async Task An_unchanged_exact_launch_and_port_accept_one_health_observation()
    {
        using var fixture = new Fixture();
        Assert.True(await fixture.RunAsync());
        Assert.Equal(1, fixture.HealthReads);
        Assert.Equal(2, fixture.OwnerReads);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("foreign")]
    [InlineData("ambiguous")]
    [InlineData("endpoint")]
    [InlineData("launch")]
    [InlineData("cancelled")]
    public async Task A_refusal_before_the_observation_never_reads_health(string change)
    {
        using var fixture = new Fixture();
        fixture.Change(change);
        Assert.False(await fixture.RunAsync());
        Assert.Equal(0, fixture.HealthReads);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("foreign")]
    [InlineData("ambiguous")]
    [InlineData("endpoint")]
    [InlineData("launch")]
    [InlineData("cancelled")]
    public async Task A_change_while_awaiting_health_discards_it(string change)
    {
        using var fixture = new Fixture();
        Task<bool> lookup = fixture.RunAsync(held: true);
        Assert.Equal(1, fixture.HealthReads);
        fixture.Change(change);
        fixture.Release.SetResult(true);
        Assert.False(await lookup);
    }

    [Fact]
    public async Task A_valid_owner_does_not_turn_an_unhealthy_answer_into_readiness()
    {
        using var fixture = new Fixture();
        Task<bool> lookup = fixture.RunAsync(held: true);
        fixture.Release.SetResult(false);
        Assert.False(await lookup);
        Assert.Equal(1, fixture.OwnerReads);
    }

    [Fact]
    public async Task A_cancelled_inflight_probe_is_not_readiness()
    {
        using var fixture = new Fixture();
        Task<bool> lookup = fixture.RunAsync(held: true);
        fixture.Change("cancelled");
        fixture.Release.SetCanceled();
        Assert.False(await lookup);
        Assert.Equal(1, fixture.OwnerReads);
    }

    private sealed record Launch(int Pid);
    private sealed class Fixture : IDisposable
    {
        private const int OriginalPort = 1234;
        private readonly Launch _launch = new(42);
        private Launch _current;
        private int _currentPort = OriginalPort;
        private IReadOnlyList<int> _owners = [42];
        private readonly CancellationTokenSource _cancel = new();
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int HealthReads;
        internal int OwnerReads;

        internal Fixture() => _current = _launch;
        public void Dispose() => _cancel.Dispose();

        internal Task<bool> RunAsync(bool held = false) => ManagedRuntimeStatusObservation.ObserveAsync(
            _launch, OriginalPort, () => _current, () => _currentPort,
            (launch, port) =>
            {
                OwnerReads++;
                Assert.Equal(OriginalPort, port);
                return _owners.Count > 0 && _owners.All(owner => owner == launch.Pid);
            },
            _ =>
            {
                HealthReads++;
                return held ? Release.Task : Task.FromResult(true);
            }, _cancel.Token);

        internal void Change(string kind)
        {
            switch (kind)
            {
                case "missing": _owners = []; break;
                case "foreign": _owners = [43]; break;
                case "ambiguous": _owners = [42, 43]; break;
                case "endpoint": _currentPort++; break;
                case "launch": _current = _launch with { }; break; // value-equal reference is a different launch
                case "cancelled": _cancel.Cancel(); break;
                default: throw new ArgumentException(nameof(kind));
            }
        }
    }
}
