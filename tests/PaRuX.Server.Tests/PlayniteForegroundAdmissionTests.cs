using PaRuX.Contracts;
using PaRuX.Services;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteForegroundReturnWatchTests
{
    private static readonly Guid Epoch = Guid.Parse("120220ac-aace-4100-a000-a0100d001100");

    [Fact]
    public async Task Watch_waits_for_a_fresh_owned_close_and_retries_a_late_game_without_restarting_the_watch()
    {
        var clock = new TestClock();
        Queue<PlayniteStatusDto?> observations = new([
            Status(10), Status(10), Status(11), Status(12, game: true), Status(13), Status(14)]);
        var admissions = new List<long>();
        var outcome = await Watch(observations, clock, (witness, sequence, _) =>
        {
            Assert.Equal(Epoch, witness.LauncherEpoch);
            Assert.Equal(2, witness.ClosedCounter);
            Assert.True(sequence > witness.ProcessSequence);
            admissions.Add(sequence);
            return Task.FromResult(admissions.Count == 1 ? PlayniteReturnAdmission.Retry : PlayniteReturnAdmission.Dispatched);
        });
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, outcome);
        Assert.Equal(new long[] { 11, 14 }, admissions);
        Assert.Empty(observations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_frontend_or_uncorrelated_counter_can_never_inherit_the_previous_foreground_claim(bool stillRunning)
    {
        var clock = new TestClock();
        Queue<PlayniteStatusDto?> observations = new([Status(10),
            stillRunning ? Status(11, frontend: true) : Status(11, counter: 3),
            Status(12, counter: 3)]);
        var outcome = await Watch(observations, clock,
            (_, _, _) => throw new InvalidOperationException("No substitute foreground may be admitted."));
        Assert.Equal(PlayniteReturnWatchOutcome.SettledNoReturn, outcome);
    }

    [Fact]
    public async Task Unknown_observation_restarts_fresh_confirmation_but_does_not_change_the_owned_close()
    {
        var clock = new TestClock();
        Queue<PlayniteStatusDto?> observations = new([Status(10), null, Status(11), Status(12)]);
        int admissions = 0;
        var outcome = await Watch(observations, clock, (witness, sequence, _) =>
        {
            Assert.Equal(11, witness.ProcessSequence);
            Assert.Equal(12, sequence);
            Assert.Equal(2, witness.ClosedCounter);
            admissions++;
            return Task.FromResult(PlayniteReturnAdmission.Dispatched);
        });
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, outcome);
        Assert.Equal(1, admissions);
    }

    [Fact]
    public async Task A_stalled_watch_cannot_resume_a_stale_witness_or_spin_on_identical_status()
    {
        var clock = new TestClock();
        Queue<PlayniteStatusDto?> observations = new([Status(10), Status(11), Status(11), Status(11), Status(11)]);
        var outcome = await PlayniteReturnWatcher.RunAsync(_ => Task.FromResult(observations.Dequeue()),
            (_, _) => { clock.Advance(TimeSpan.FromSeconds(9)); return Task.CompletedTask; }, () => false,
            _ => { }, 1, false, false, false, "fixture", TimeSpan.FromSeconds(3), maxIdle: 5,
            expectedLauncherEpoch: Epoch, clock: clock,
            confirmForeground: (_, _, _) => throw new InvalidOperationException("A stalled/replayed status cannot focus."));
        Assert.Equal(PlayniteReturnWatchOutcome.TimedOut, outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fresh_confirmation_rechecks_optional_or_original_explicit_force_return(bool force)
    {
        var clock = new TestClock();
        var witness = new PlayniteReturnWitness(Epoch, 1, 2, 10, 0, force);
        Assert.Equal(force ? PlayniteReturnAdmission.Ready : PlayniteReturnAdmission.Retire,
            witness.Check(Status(11, enabled: false), 11, clock));
        Assert.Equal(PlayniteReturnAdmission.Retry, witness.Check(Status(10), 11, clock));
        Assert.Equal(PlayniteReturnAdmission.Retry, witness.Check(Status(11, game: true), 11, clock));
        Assert.Equal(PlayniteReturnAdmission.Retire, witness.Check(Status(11, frontend: true), 11, clock));
        Assert.Equal(PlayniteReturnAdmission.Retire, witness.Check(Status(11, counter: 3), 11, clock));
        var replaced = Status(1);
        replaced.Session.LauncherEpoch = Guid.NewGuid();
        Assert.Equal(PlayniteReturnAdmission.Retire, witness.Check(replaced, 11, clock));
    }

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("expired-queue", false)]
    [InlineData("expired-witness", false)]
    [InlineData("retired-view", false)]
    [InlineData("late-game", false)]
    public async Task Queued_foreground_must_still_own_both_monotonic_budgets_and_the_idle_desktop(string scenario, bool focus)
    {
        var clock = new TestClock();
        if (scenario == "expired-witness") clock.Advance(TimeSpan.FromMilliseconds(7900));
        Action? delayed = null;
        int focused = 0;
        var witness = new PlayniteReturnWitness(Epoch, 1, 2, 10, 0, false);
        var task = PlayniteReturnObservation.QueueForegroundAsync(witness, run => { delayed = run; return true; },
            () => scenario != "retired-view", () =>
            {
                if (scenario == "late-game") return false;
                focused++;
                return true;
            }, clock, default);
        if (scenario == "expired-queue") clock.Advance(TimeSpan.FromSeconds(2));
        if (scenario == "expired-witness") clock.Advance(TimeSpan.FromMilliseconds(150));
        delayed!();
        delayed(); // one dispatcher item cannot focus twice
        Assert.Equal(focus ? PlayniteReturnAdmission.Dispatched : PlayniteReturnAdmission.Retry, await task);
        Assert.Equal(focus ? 1 : 0, focused);
    }

    [Fact]
    public async Task Watch_cancellation_retires_an_already_queued_but_uncommitted_action()
    {
        var clock = new TestClock();
        Action? delayed = null;
        using var stop = new CancellationTokenSource();
        var witness = new PlayniteReturnWitness(Epoch, 1, 2, 10, 0, false);
        var result = PlayniteReturnObservation.QueueForegroundAsync(witness, run => { delayed = run; return true; },
            () => true, () => throw new InvalidOperationException("Cancelled action must not run."), clock, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        delayed!();
    }

    [Theory]
    [InlineData("snapshot-unavailable", "processSnapshotUnavailable")]
    [InlineData("ended-process", "gameProcessName")]
    [InlineData("frontend-running", "playniteRunning")]
    [InlineData("existing-owner", "paRuXLaunchedPlaynite")]
    [InlineData("closed-counter", "paRuXLaunchedClosedCounter")]
    [InlineData("window-state", "running")]
    [InlineData("owner-preference", "returnToPaRuXOnClose")]
    public void Whole_status_must_explicitly_supply_each_governing_field(string _, string missing)
    {
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var raw = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(Status(11), wire))!.AsObject();
        Assert.NotNull(PlayniteReturnObservation.ParseForegroundStatus(JsonSerializer.SerializeToElement(raw)));
        foreach (var group in raw)
            if (group.Value is System.Text.Json.Nodes.JsonObject nested && nested.Remove(missing)) break;
        Assert.Null(PlayniteReturnObservation.ParseForegroundStatus(JsonSerializer.SerializeToElement(raw)));
    }

    private static Task<PlayniteReturnWatchOutcome> Watch(Queue<PlayniteStatusDto?> statuses, TestClock clock,
        Func<PlayniteReturnWitness, long, CancellationToken, Task<PlayniteReturnAdmission>> confirm) =>
        PlayniteReturnWatcher.RunAsync(_ => Task.FromResult(statuses.Count != 0 ? statuses.Dequeue() : null),
            (delay, _) => { clock.Advance(delay); return Task.CompletedTask; }, () => false,
            _ => { }, 1, false, false, false, "fixture", TimeSpan.FromSeconds(3), maxIdle: 5,
            expectedLauncherEpoch: Epoch, clock: clock, confirmForeground: confirm);

    private static PlayniteStatusDto Status(long sequence, long counter = 2,
        bool game = false, bool frontend = false, bool enabled = true) => new()
    {
        Component = new() { Running = frontend },
        Settings = new() { ReturnToPaRuXOnClose = enabled },
        Session = new()
        {
            LauncherEpoch = Epoch, PaRuXLaunchedClosedCounter = counter, ProcessObservationSequence = sequence,
            GameSessionActive = game, TrackedProcessCount = game ? 1 : 0,
            PlayniteRunning = frontend, PaRuXLaunchedPlaynite = frontend
        }
    };

    private sealed class TestClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
