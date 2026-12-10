using System.Threading.Channels;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Services;
using Xunit;
#if !LINKED_PAD_BRIDGE
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
#endif

namespace PaRuX.Server.Tests;

public sealed class ManualGamePadSessionBridgeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const string FirstGame = "25d4aa0e7d3c4fa2b8b9d930d420571d", SecondGame = "5612f51faae945c29d34ace47440ebc6";
    private static readonly Guid Epoch = new("f79cc64466ee47e899a176f915621381");

    [Fact]
    public async Task An_unarmed_pad_never_queries_or_changes_its_mapping()
    {
        await using var tracker = new ManualGamePadSessionTracker(
            (_, _) => throw new InvalidOperationException("Disarmed must not poll."), () => false,
            _ => throw new InvalidOperationException("Disarmed must not apply."),
            () => throw new InvalidOperationException("Disarmed must not restore."));
        await tracker.BeginAsync(Receipt(1, FirstGame));
    }

    [Fact]
    public async Task Transport_errors_foreign_ends_and_untrusted_status_do_not_restore_default()
    {
        var receipt = Receipt(1, FirstGame);
        using var tick = new SemaphoreSlim(0);
        int calls = 0, restored = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tracker = new ManualGamePadSessionTracker(
            (identity, _) => Interlocked.Increment(ref calls) switch
            {
                1 => Task.FromResult<ManualGamePadSessionStatus?>(new(identity, ManualGamePadSessionStates.Active)),
                2 => throw new HttpRequestException("inert transport error"),
                3 => Task.FromResult<ManualGamePadSessionStatus?>(new(identity with { GameId = SecondGame }, ManualGamePadSessionStates.Ended)),
                4 => Task.FromResult<ManualGamePadSessionStatus?>(new(identity, "not-a-proof")),
                _ => Task.FromResult<ManualGamePadSessionStatus?>(new(identity, ManualGamePadSessionStates.Ended))
            }, () => true, _ => Task.CompletedTask, () =>
            {
                Interlocked.Increment(ref restored); done.TrySetResult(); return Task.CompletedTask;
            }, ct => tick.WaitAsync(ct));
        await tracker.BeginAsync(receipt);
        tick.Release(4);
        await done.Task.WaitAsync(Timeout);
        Assert.Equal(5, calls);
        Assert.Equal(1, restored);
    }

    [Theory]
    [InlineData(ManualGamePadSessionStates.Ended, true)]
    [InlineData(ManualGamePadSessionStates.Unknown, false)]
    public async Task A_profile_notification_failure_still_observes_the_exact_exit_but_unknown_never_restores(
        string terminalState, bool expectedRestore)
    {
        using var tick = new SemaphoreSlim(0);
        var terminalObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        await using var tracker = new ManualGamePadSessionTracker((identity, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return Task.FromResult<ManualGamePadSessionStatus?>(new(identity, ManualGamePadSessionStates.Active));
            terminalObserved.TrySetResult();
            return Task.FromResult<ManualGamePadSessionStatus?>(new(identity, terminalState));
        }, () => true, _ => throw new InvalidOperationException("fixture: notification after apply"),
            () => { restored.SetResult(); return Task.CompletedTask; }, ct => tick.WaitAsync(ct));
        await tracker.BeginAsync(Receipt(1, FirstGame));
        tick.Release();
        await terminalObserved.Task.WaitAsync(Timeout);
        if (expectedRestore) await restored.Task.WaitAsync(Timeout);
        await tracker.DisposeAsync();
        Assert.Equal(expectedRestore, restored.Task.IsCompleted);
    }

    [Fact]
    public async Task Older_in_flight_end_cannot_clear_the_new_exact_session_and_owner_stop_disposes_its_watch()
    {
        var older = Receipt(4, FirstGame);
        var newer = Receipt(5, SecondGame);
        using var tick = new SemaphoreSlim(0);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = Channel.CreateUnbounded<string>();
        int oldProbes = 0;
        await using var tracker = new ManualGamePadSessionTracker(
            async (identity, _) =>
            {
                if (identity == older.Identity && Interlocked.Increment(ref oldProbes) > 1)
                {
                    pending.SetResult();
                    await finishOld.Task; // Late result even though the real request should cancel.
                    return new(identity, ManualGamePadSessionStates.Ended);
                }
                return new(identity, ManualGamePadSessionStates.Active);
            },
            () => true,
            item => { changed.Writer.TryWrite(item.Identity.GameId); return Task.CompletedTask; },
            () => { changed.Writer.TryWrite("default"); return Task.CompletedTask; },
            ct => tick.WaitAsync(ct));

        await tracker.BeginAsync(older);
        Assert.Equal(FirstGame, await changed.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        tick.Release();
        await pending.Task.WaitAsync(Timeout);
        await tracker.BeginAsync(newer);
        Assert.Equal(SecondGame, await changed.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
        finishOld.SetResult();
        Assert.True(await tracker.RunOwnerActionAsync(() => Task.FromResult(true), discardWatch: () => true));
        await tracker.DisposeAsync();
        Assert.False(changed.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_retires_the_exact_watch_only_when_disarm_is_confirmed(bool confirmed)
    {
        using var tick = new SemaphoreSlim(0);
        var watching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int probes = 0, restores = 0;
        bool mayBegin = true;
        var receipt = Receipt(1, FirstGame);
        await using var tracker = new ManualGamePadSessionTracker((identity, _) =>
        {
            Assert.Equal(receipt.Identity, identity);
            return Task.FromResult<ManualGamePadSessionStatus?>(Interlocked.Increment(ref probes) switch
            {
                1 => new(identity, ManualGamePadSessionStates.Active),
                2 => new(identity with { GameId = SecondGame }, ManualGamePadSessionStates.Ended),
                _ => new(identity, ManualGamePadSessionStates.Ended)
            });
        }, () => true, _ => Task.CompletedTask, () =>
        {
            Interlocked.Increment(ref restores); restored.TrySetResult(); return Task.CompletedTask;
        }, ct =>
        {
            watching.TrySetResult();
            return tick.WaitAsync(ct);
        }, mayBegin: () => mayBegin);

        Assert.True(await tracker.BeginAsync(receipt));
        await watching.Task.WaitAsync(Timeout);
        Assert.Equal(confirmed, await tracker.RunOwnerActionAsync(() =>
        {
            mayBegin = false;
            return Task.FromResult(confirmed);
        }, discardWatchAfter: disarmed => disarmed));
        Assert.False(await tracker.BeginAsync(Receipt(2, SecondGame)));
        Assert.Equal(1, probes);
        tick.Release(2);
        if (!confirmed) await restored.Task.WaitAsync(Timeout);
        await tracker.DisposeAsync();

        Assert.Equal(confirmed ? 1 : 3, probes);
        Assert.Equal(confirmed ? 0 : 1, restores);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Owner_rearms_during_same_game_only_after_exact_fresh_core_proof(bool unknownFirst)
    {
        using var tick = new SemaphoreSlim(0);
        bool armed = true;
        string state = ManualGamePadSessionStates.Active;
        var receipt = Receipt(5, FirstGame);
        int reads = 0, applied = 0, restores = 0;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tracker = new ManualGamePadSessionTracker((identity, _) =>
        {
            reads++;
            return Task.FromResult<ManualGamePadSessionStatus?>(new(identity, state));
        }, () => armed, item =>
        {
            Assert.Equal(receipt, item);
            applied++;
            return Task.CompletedTask;
        }, () =>
        {
            restores++;
            ended.TrySetResult();
            return Task.CompletedTask;
        }, ct => applied == 1 ? PassiveWait(ct) : tick.WaitAsync(ct));

        Assert.True(await tracker.BeginAsync(receipt));
        Assert.True(await tracker.BeginAsync(receipt)); // ordinary live duplicate
        Assert.Equal(1, reads);
        Assert.Equal(1, applied);

        Assert.True(await tracker.RunOwnerActionAsync(() => { armed = false; return Task.FromResult(true); },
            discardWatchAfter: confirmed => confirmed));
        Assert.False(await tracker.BeginAsync(receipt)); // no implicit forwarding
        Assert.Equal(1, reads);
        armed = true; // explicit owner Start in the existing UI
        Assert.False(await tracker.BeginAsync(receipt with { TitleKey = "other profile" }));
        Assert.Equal(1, reads);
        if (unknownFirst)
        {
            state = ManualGamePadSessionStates.Unknown;
            Assert.False(await tracker.BeginAsync(receipt));
            Assert.Equal(1, applied);
            state = ManualGamePadSessionStates.Active;
        }
        Assert.True(await tracker.BeginAsync(receipt));
        Assert.Equal(unknownFirst ? 3 : 2, reads);
        Assert.Equal(2, applied);

        state = ManualGamePadSessionStates.Ended;
        tick.Release();
        await ended.Task.WaitAsync(Timeout);
        Assert.Equal(1, restores);

        state = ManualGamePadSessionStates.Active;
        Assert.False(await tracker.BeginAsync(receipt)); // finished version cannot replay
        Assert.Equal(2, applied);
    }

    [Fact]
    public async Task Active_status_received_after_deadline_does_not_change_the_profile()
    {
        int probes = 0, applied = 0;
        var receipt = Receipt(1, FirstGame);
        await using var tracker = new ManualGamePadSessionTracker(
            async (identity, ct) =>
            {
                if (Interlocked.Increment(ref probes) == 1) await AwaitCancellationAsync(ct);
                return new(identity, ManualGamePadSessionStates.Active);
            }, () => true, _ => { applied++; return Task.CompletedTask; }, () => Task.CompletedTask,
            PassiveWait, observationTimeout: TimeSpan.FromMilliseconds(100));

        await tracker.BeginAsync(receipt).WaitAsync(Timeout);
        Assert.Equal(0, applied);
        // Rejecting a late response must not consume the receipt or advance the fence.
        await tracker.BeginAsync(receipt).WaitAsync(Timeout);
        Assert.Equal(1, applied);
    }

    [Fact]
    public async Task End_received_after_deadline_does_not_restore_until_fresh_matching_end()
    {
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int probes = 0;
        await using var tracker = new ManualGamePadSessionTracker(
            async (identity, ct) =>
            {
                switch (Interlocked.Increment(ref probes))
                {
                    case 1: return new(identity, ManualGamePadSessionStates.Active);
                    case 2: await AwaitCancellationAsync(ct); break;
                    default:
                        next.TrySetResult();
                        // Fast, immediate proof is supplied by the next poll, not by an expired poll.
                        break;
                }
                return new(identity, ManualGamePadSessionStates.Ended);
            }, () => true, _ => Task.CompletedTask,
            () => { restored.TrySetResult(); return Task.CompletedTask; },
            _ => Task.CompletedTask,
            observationTimeout: TimeSpan.FromMilliseconds(100));

        await tracker.BeginAsync(Receipt(1, FirstGame)).WaitAsync(Timeout);
        // If the expired end restored the profile, the watch never asks again.
        await restored.Task.WaitAsync(Timeout);
        Assert.True(next.Task.IsCompletedSuccessfully);
        Assert.Equal(3, probes);
    }

    private static Task PassiveWait(CancellationToken ct) => Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct);

    private static async Task AwaitCancellationAsync(CancellationToken ct)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = ct.Register(() => cancelled.TrySetResult());
        await cancelled.Task.WaitAsync(Timeout);
    }

    [Fact]
    public void Core_ledger_replies_only_for_the_exact_receipt_and_distinguishes_loss_of_observation_from_exit()
    {
        var ledger = new ManualGamePadSessionLedger();
        var first = ledger.TryRegister(1, FirstGame, "authoritative title key")!;
        Assert.Equal("authoritative title key", first.TitleKey);
        Assert.Equal(ManualGamePadSessionStates.Active, ledger.Get(first.Identity)?.State);
        Assert.Null(ledger.Get(first.Identity with { CoreEpoch = Guid.NewGuid() }));
        Assert.Null(ledger.Get(first.Identity with { GameId = SecondGame }));
        var second = ledger.TryRegister(2, SecondGame, "other title")!;
        ledger.Finish(first.Identity, exactExitConfirmed: false);
        ledger.Finish(first.Identity, exactExitConfirmed: true);
        Assert.Equal(ManualGamePadSessionStates.Unknown, ledger.Get(first.Identity)?.State);
        Assert.Equal(ManualGamePadSessionStates.Active, ledger.Get(second.Identity)?.State);
        ledger.Finish(second.Identity, exactExitConfirmed: true);
        ledger.Finish(second.Identity, exactExitConfirmed: false);
        Assert.Equal(ManualGamePadSessionStates.Ended, ledger.Get(second.Identity)?.State);
        for (int i = 3; i <= 17; i++) Assert.NotNull(ledger.TryRegister(i, FirstGame, "fixture"));
        Assert.Null(ledger.Get(first.Identity));
    }

#if !LINKED_PAD_BRIDGE
    [Theory]
    [InlineData("desktop", HttpStatusCode.OK)]
    [InlineData("browser", HttpStatusCode.Forbidden)]
    [InlineData("paired", HttpStatusCode.Forbidden)]
    public async Task Status_route_only_returns_exact_owned_receipts_to_the_desktop(string owner, HttpStatusCode expected)
    {
        using var sessions = new ManualGameSessionService(null!, null!, null!);
        var receipt = sessions.PadSessions.TryRegister(3, FirstGame, "seen only in launch")!;
        sessions.PadSessions.Finish(receipt.Identity, exactExitConfirmed: true);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(sessions);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = owner;
            await next(context);
        });
        GamingEndpoints.MapManualPadSessionStatus(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        string Route(string id, Guid epoch) => $"/api/v1/gaming/library/{id}/controller-session?epoch={epoch:D}&version=3";
        using var response = await client.GetAsync(Route(FirstGame, receipt.Identity.CoreEpoch));
        Assert.Equal(expected, response.StatusCode);
        if (owner == "desktop")
        {
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal(new ManualGamePadSessionStatus(receipt.Identity, ManualGamePadSessionStates.Ended),
                await response.Content.ReadFromJsonAsync<ManualGamePadSessionStatus>());
            using var foreign = await client.GetAsync(Route(SecondGame, receipt.Identity.CoreEpoch));
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            using var stale = await client.GetAsync(Route(FirstGame, Guid.NewGuid()));
            Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);
        }
    }
#endif

    private static ManualGamePadSessionReceipt Receipt(long version, string id) =>
        new(new ManualGamePadSessionIdentity(Epoch, version, id), "authored title");
}
