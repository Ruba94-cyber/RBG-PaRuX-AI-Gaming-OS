using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkerSupervisorTests
{
    private static readonly byte[] Fixture = "inert meeting text fixture, not an archive"u8.ToArray();
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Exact_duplex_lease_roundtrips_and_publishes_only_after_confirmed_cleanup()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new ArchiveWorkerSupervisor();
        byte[] reply = await OrdinaryReply();
        InertLease? lease = null;
        var launcher = new InertLauncher((identity, handoff, work, cleanup) =>
        {
            lease = new InertLease(identity, reply, async (stop, token) =>
            {
                Assert.False(stop);
                Assert.Equal(cleanup, token); // Same absolute deadline supplied before launch.
                Assert.NotEqual(work, token);
                held.SetResult();
                await finish.Task.WaitAsync(token);
            });
            Assert.True(handoff.TryTransfer(lease));
            return Task.FromResult(ArchiveWorkerLaunchOutcome.Transferred);
        });

        Task<ArchiveWorkerSupervisorResult> pending = supervisor.RunAsync(launcher, Fixture, default);
        await held.Task.WaitAsync(TestDeadline);
        Assert.False(pending.IsCompleted);
        Assert.Equal(ArchiveWorkerSupervisorStatus.Rejected,
            (await supervisor.RunAsync(launcher, Fixture, default)).Status);
        Assert.Equal(1, launcher.Calls);
        finish.SetResult();
        var result = await pending.WaitAsync(TestDeadline);
        Assert.Equal(ArchiveWorkerSupervisorStatus.Published, result.Status);
        Assert.Equal(ArchiveWorkerStatus.Complete, result.WorkerStatus);
        Assert.Equal(new ArchiveWorkerText("minutes.txt", "Quarterly minutes."), Assert.Single(result.Records));
        using var request = new MemoryStream(lease!.RequestBytes, writable: false);
        Assert.True(lease.CompletedRequest);
        Assert.Equal(Fixture, (await ArchiveWorkerRequest.ReadAsync(request, default)).ToArray());
        Assert.Equal(1, lease.CleanupCalls);
        var cleanRefusal = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
        Assert.Equal(ArchiveWorkerSupervisorStatus.Discarded,
            (await supervisor.RunAsync(cleanRefusal, Fixture, default)).Status);
        Assert.Equal(1, cleanRefusal.Calls);
    }

    [Fact]
    public async Task An_admitted_memory_request_is_not_changed_by_a_later_caller_edit()
    {
        byte[] callerBuffer = Fixture.ToArray();
        byte[] reply = await OrdinaryReply();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InertLease? lease = null;
        var supervisor = new ArchiveWorkerSupervisor();
        var launcher = new InertLauncher(async (identity, handoff, work, _) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(work);
            lease = new InertLease(identity, reply);
            Assert.True(handoff.TryTransfer(lease));
            return ArchiveWorkerLaunchOutcome.Transferred;
        });

        var pending = supervisor.RunAsync(launcher, callerBuffer, default);
        await entered.Task.WaitAsync(TestDeadline);
        callerBuffer.AsSpan().Fill(0x20);
        release.SetResult();

        Assert.Equal(ArchiveWorkerSupervisorStatus.Published, (await pending.WaitAsync(TestDeadline)).Status);
        using var request = new MemoryStream(lease!.RequestBytes, writable: false);
        Assert.Equal(Fixture, (await ArchiveWorkerRequest.ReadAsync(request, default)).ToArray());
    }

    [Fact]
    public async Task Canceled_late_offer_remains_launcher_owned_and_holds_gate_until_proved_clean()
    {
        using var caller = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] reply = await OrdinaryReply();
        var supervisor = new ArchiveWorkerSupervisor();
        InertLease? untransferred = null;
        var launcher = new InertLauncher(async (identity, handoff, work, cleanup) =>
        {
            waiting.TrySetResult();
            await late.Task.WaitAsync(cleanup);
            untransferred = new InertLease(identity, reply);
            Assert.True(work.IsCancellationRequested);
            Assert.False(cleanup.IsCancellationRequested);
            Assert.False(handoff.TryTransfer(untransferred));
            await untransferred.StopAndDisposeAsync(stop: true, cleanup);
            return ArchiveWorkerLaunchOutcome.RefusedCleanly;
        });
        Task<ArchiveWorkerSupervisorResult> pending = supervisor.RunAsync(launcher, Fixture, caller.Token);
        await waiting.Task.WaitAsync(TestDeadline);
        caller.Cancel();
        Assert.Equal(ArchiveWorkerSupervisorStatus.Rejected,
            (await supervisor.RunAsync(launcher, Fixture, default)).Status);
        late.SetResult();
        var result = await pending.WaitAsync(TestDeadline);
        Assert.Equal(ArchiveWorkerSupervisorStatus.Discarded, result.Status);
        Assert.Empty(result.Records);
        Assert.Equal(1, launcher.Calls);
        Assert.Equal(1, untransferred!.CleanupCalls);
        Assert.Empty(untransferred.RequestBytes);
        var cleanRefusal = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
        await supervisor.RunAsync(cleanRefusal, Fixture, default);
        Assert.Equal(1, cleanRefusal.Calls);
    }

    [Fact]
    public async Task Acquisition_that_outlives_total_deadline_is_quarantined_even_after_an_eventual_fault()
    {
        var launchTask = new TaskCompletionSource<ArchiveWorkerLaunchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new ArchiveWorkerSupervisor(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(100));
        ArchiveWorkerHandoff? closedHandoff = null;
        Guid attempt = default;
        var launcher = new InertLauncher((id, handoff, _, _) =>
        {
            attempt = id;
            closedHandoff = handoff;
            return launchTask.Task;
        });
        var result = await supervisor.RunAsync(launcher, Fixture, default).WaitAsync(TestDeadline);
        Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, result.Status);
        Assert.Empty(result.Records);
        var late = new InertLease(attempt, await OrdinaryReply());
        Assert.False(closedHandoff!.TryTransfer(late));
        await late.StopAndDisposeAsync(stop: true, default); // Launcher-owned fixture cleanup only.
        launchTask.SetException(new IOException("Inert late failure."));
        Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed,
            (await supervisor.RunAsync(launcher, Fixture, default)).Status);
        Assert.Equal(1, launcher.Calls);
    }

    [Fact]
    public async Task An_invalid_lease_never_gets_a_request_or_cleanup_from_the_supervisor()
    {
        byte[] reply = await OrdinaryReply();
        var unrelated = new InertLease(Guid.Empty, reply);
        var supervisor = new ArchiveWorkerSupervisor();
        var launcher = new InertLauncher((_, handoff, _, _) =>
        {
            Assert.False(handoff.TryTransfer(unrelated));
            return Task.FromResult(ArchiveWorkerLaunchOutcome.Unconfirmed);
        });
        var result = await supervisor.RunAsync(launcher, Fixture, default);
        Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, result.Status);
        Assert.Empty(result.Records);
        Assert.Equal(0, unrelated.CleanupCalls);
        Assert.Empty(unrelated.RequestBytes);
    }

    [Fact]
    public async Task Canceling_the_request_with_a_reply_already_waiting_stops_ownership_without_publication()
    {
        using var caller = new CancellationTokenSource();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] reply = await OrdinaryReply();
        var supervisor = new ArchiveWorkerSupervisor();
        InertLease? owned = null;
        var launcher = new InertLauncher((identity, handoff, work, deadline) =>
        {
            owned = new InertLease(identity, reply, (stop, cleanup) =>
            {
                Assert.True(stop);
                Assert.True(work.IsCancellationRequested);
                Assert.Equal(deadline, cleanup);
                Assert.False(cleanup.IsCancellationRequested);
                return Task.CompletedTask;
            }, finishRequest: token =>
            {
                writing.SetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
            Assert.True(handoff.TryTransfer(owned));
            return Task.FromResult(ArchiveWorkerLaunchOutcome.Transferred);
        });
        var run = supervisor.RunAsync(launcher, Fixture, caller.Token);
        await writing.Task.WaitAsync(TestDeadline);
        caller.Cancel();
        var result = await run.WaitAsync(TestDeadline);
        Assert.Equal(ArchiveWorkerSupervisorStatus.Discarded, result.Status);
        Assert.Empty(result.Records);
        Assert.Equal(1, owned!.CleanupCalls);
        Assert.False(owned.CompletedRequest);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Definitive_worker_failure_cancels_the_blocked_request_before_owned_cleanup(bool nonzeroExit)
    {
        using var encoded = new MemoryStream();
        await ArchiveWorkerProtocol.WriteAsync(encoded, nonzeroExit
            ? new(ArchiveWorkerStatus.Complete, [new ArchiveWorkerText("inert.txt", "Ordinary fixture")])
            : new(ArchiveWorkerStatus.Failed, []), default);
        var supervisor = new ArchiveWorkerSupervisor();
        InertLease? owned = null;
        using var caller = new CancellationTokenSource();
        var launcher = new InertLauncher((identity, handoff, work, deadline) =>
        {
            owned = new InertLease(identity, encoded.ToArray(), (stop, cleanup) =>
            {
                Assert.True(stop);
                Assert.True(work.IsCancellationRequested);
                Assert.Equal(deadline, cleanup);
                return Task.CompletedTask;
            }, finishRequest: token => Task.Delay(Timeout.InfiniteTimeSpan, token),
                exitCode: nonzeroExit ? 7 : 0);
            Assert.True(handoff.TryTransfer(owned));
            return Task.FromResult(ArchiveWorkerLaunchOutcome.Transferred);
        });

        var pending = supervisor.RunAsync(launcher, Fixture, caller.Token);
        try
        {
            var verdict = await pending.WaitAsync(TestDeadline);
            Assert.Equal(ArchiveWorkerSupervisorStatus.Discarded, verdict.Status);
            Assert.Empty(verdict.Records);
            Assert.Equal(1, owned!.CleanupCalls);
            Assert.False(owned.CompletedRequest);
            var retry = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
            Assert.Equal(ArchiveWorkerSupervisorStatus.Discarded,
                (await supervisor.RunAsync(retry, Fixture, default)).Status);
            Assert.Equal(1, retry.Calls);
        }
        finally
        {
            caller.Cancel();
            await pending.WaitAsync(TestDeadline);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Local_transport_failure_starts_cleanup_even_when_cancellation_callback_has_not_returned(bool releaseBeforeDeadline)
    {
        using var encoded = new MemoryStream();
        await ArchiveWorkerProtocol.WriteAsync(encoded, new(ArchiveWorkerStatus.Failed, []), default);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisor = new ArchiveWorkerSupervisor(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(250));
        var launcher = new InertLauncher((identity, handoff, work, deadline) =>
        {
            var lease = new InertLease(identity, encoded.ToArray(), (stop, _) =>
            {
                Assert.True(stop);
                Assert.True(work.IsCancellationRequested);
                cleaned.TrySetResult();
                return Task.CompletedTask;
            }, finishRequest: token =>
            {
                _ = token.Register(() =>
                {
                    started.TrySetResult();
                    try { release.Task.GetAwaiter().GetResult(); }
                    finally { callbackExited.TrySetResult(); }
                });
                return release.Task;
            });
            Assert.True(handoff.TryTransfer(lease));
            return Task.FromResult(ArchiveWorkerLaunchOutcome.Transferred);
        });

        var pending = Task.Run(() => supervisor.RunAsync(launcher, Fixture, default));
        var retry = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
        try
        {
            await started.Task.WaitAsync(TestDeadline);
            await cleaned.Task.WaitAsync(TimeSpan.FromSeconds(1));
            if (releaseBeforeDeadline) release.TrySetResult();
            var result = await pending.WaitAsync(TestDeadline);
            Assert.Equal(releaseBeforeDeadline ? ArchiveWorkerSupervisorStatus.Discarded
                : ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, result.Status);
            Assert.Empty(result.Records);
            var next = await supervisor.RunAsync(retry, Fixture, default);
            Assert.Equal(releaseBeforeDeadline ? ArchiveWorkerSupervisorStatus.Discarded
                : ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, next.Status);
            Assert.Equal(releaseBeforeDeadline ? 1 : 0, retry.Calls);
        }
        finally
        {
            release.TrySetResult();
            await pending.WaitAsync(TestDeadline);
            await callbackExited.Task.WaitAsync(TestDeadline);
        }
    }

    [Theory]
    [InlineData("request", true)]
    [InlineData("request", false)]
    [InlineData("reply", true)]
    [InlineData("reply", false)]
    [InlineData("exit", true)]
    [InlineData("exit", false)]
    public async Task Confirmed_process_cleanup_is_not_proof_that_managed_operations_have_ended(
        string operation, bool settledBeforeDeadline)
    {
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stalledReply = new StalledSource();
        var supervisor = new ArchiveWorkerSupervisor(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(250));
        byte[] reply = await OrdinaryReply();
        Task<int> Hold() { entered.TrySetResult(); return release.Task; }
        void Release()
        {
            release.TrySetResult(0);
            stalledReply.Finish.TrySetResult(0);
        }

        var launcher = new InertLauncher((identity, handoff, work, _) =>
        {
            var lease = new InertLease(identity, reply, (stop, _) =>
            {
                Assert.True(stop);
                Assert.True(work.IsCancellationRequested);
                cleaned.TrySetResult();
                return Task.CompletedTask;
            }, finishRequest: operation == "request" ? _ => Hold() : null,
                outputPipe: operation == "reply" ? stalledReply : null,
                exit: operation == "exit" ? _ => Hold() : null);
            Assert.True(handoff.TryTransfer(lease));
            return Task.FromResult(ArchiveWorkerLaunchOutcome.Transferred);
        });
        var retry = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
        var pending = supervisor.RunAsync(launcher, Fixture, caller.Token);
        try
        {
            await (operation == "reply" ? stalledReply.Entered.Task : entered.Task).WaitAsync(TestDeadline);
            caller.Cancel();
            await cleaned.Task.WaitAsync(TestDeadline);
            if (settledBeforeDeadline)
            {
                Assert.False(pending.IsCompleted);
                Assert.Equal(ArchiveWorkerSupervisorStatus.Rejected,
                    (await supervisor.RunAsync(retry, Fixture, default)).Status);
                Release();
            }

            var result = await pending.WaitAsync(TestDeadline);
            Assert.Equal(settledBeforeDeadline ? ArchiveWorkerSupervisorStatus.Discarded
                : ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, result.Status);
            Assert.Empty(result.Records);
            Release();
            var next = await supervisor.RunAsync(retry, Fixture, default);
            Assert.Equal(settledBeforeDeadline ? ArchiveWorkerSupervisorStatus.Discarded
                : ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, next.Status);
            Assert.Equal(settledBeforeDeadline ? 1 : 0, retry.Calls);
        }
        finally
        {
            Release();
            await pending.WaitAsync(TestDeadline);
        }
    }

    [Fact]
    public async Task Cleanup_failure_discards_even_an_exact_complete_reply_and_blocks_another_launch()
    {
        byte[] reply = await OrdinaryReply();
        var supervisor = new ArchiveWorkerSupervisor();
        var launcher = new InertLauncher((identity, handoff, _, _) =>
        {
            var lease = new InertLease(identity, reply, (_, _) => Task.FromException(new IOException("Inert cleanup failure.")));
            Assert.True(handoff.TryTransfer(lease));
            return Task.FromResult(ArchiveWorkerLaunchOutcome.Transferred);
        });
        var result = await supervisor.RunAsync(launcher, Fixture, default);
        Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, result.Status);
        Assert.Empty(result.Records);
        Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed,
            (await supervisor.RunAsync(launcher, Fixture, default)).Status);
        Assert.Equal(1, launcher.Calls);
    }

    [Fact]
    public async Task Pre_cancellation_and_invalid_request_do_not_acquire_any_process()
    {
        var supervisor = new ArchiveWorkerSupervisor();
        var launcher = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
        Assert.Equal(ArchiveWorkerSupervisorStatus.Rejected,
            (await supervisor.RunAsync(launcher, ReadOnlyMemory<byte>.Empty, default)).Status);
        Assert.Equal(ArchiveWorkerSupervisorStatus.Discarded,
            (await supervisor.RunAsync(launcher, Fixture, new CancellationToken(canceled: true))).Status);
        Assert.Equal(0, launcher.Calls);
    }

    [Fact]
    public async Task Source_admission_sends_only_the_exact_private_snapshot_and_leaves_the_source_open()
    {
        byte[] sourceBytes = [0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c, 1, 2, 3];
        byte[] original = sourceBytes.ToArray();
        using var source = new MemoryStream(sourceBytes, writable: false);
        var supervisor = new ArchiveWorkerSupervisor();
        byte[] reply = await OrdinaryReply();
        InertLease? lease = null;
        var launcher = new InertLauncher((id, offer, _, _) =>
        {
            sourceBytes[^1] = 4;
            lease = new InertLease(id, reply);
            Assert.True(offer.TryTransfer(lease));
            return Task.FromResult(ArchiveWorkerLaunchOutcome.Transferred);
        });

        var result = await supervisor.RunFromSourceAsync(launcher, source, sourceBytes.Length, default);
        Assert.Equal(ArchiveWorkerSupervisorStatus.Published, result.Status);
        Assert.Equal(1, launcher.Calls);
        Assert.True(source.CanRead);
        using var request = new MemoryStream(lease!.RequestBytes, writable: false);
        Assert.Equal(original, (await ArchiveWorkerRequest.ReadAsync(request, default)).ToArray());
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(-1, false, false)]
    [InlineData(1, false, false)]
    [InlineData(0, true, false)]
    [InlineData(0, false, true)]
    public async Task An_incomplete_extra_or_ineligible_source_never_reaches_a_launcher(int lengthDelta,
        bool wrongFormat, bool writable)
    {
        byte[] bytes = [0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c, 1];
        if (wrongFormat) bytes[0] = 0;
        using var source = new MemoryStream(bytes, writable);
        var launcher = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
        int length = lengthDelta == 0 && !wrongFormat && !writable
            ? ArchiveWorkerRequest.MaxCompressedBytes + 1 : bytes.Length + lengthDelta;

        var result = await new ArchiveWorkerSupervisor().RunFromSourceAsync(launcher, source, length, default);

        Assert.Equal(ArchiveWorkerSupervisorStatus.Rejected, result.Status);
        Assert.Equal(0, launcher.Calls);
        Assert.True(source.CanRead);
    }

    [Fact]
    public async Task Pre_cancelled_source_is_not_read()
    {
        using var source = new StalledSource();
        var launcher = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));

        var result = await new ArchiveWorkerSupervisor().RunFromSourceAsync(launcher, source, 6, new(canceled: true));

        Assert.Equal(ArchiveWorkerSupervisorStatus.Discarded, result.Status);
        Assert.False(source.Entered.Task.IsCompleted);
        Assert.Equal(0, launcher.Calls);
    }

    [Fact]
    public async Task A_stalled_source_is_not_replaced_or_sent_to_any_launcher()
    {
        var supervisor = new ArchiveWorkerSupervisor(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(100));
        using var source = new StalledSource();
        var launcher = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
        Task<ArchiveWorkerSupervisorResult> pending = supervisor.RunFromSourceAsync(launcher, source, 6, default);
        await source.Entered.Task.WaitAsync(TestDeadline);
        try
        {
            Assert.Equal(ArchiveWorkerSupervisorStatus.Rejected, (await supervisor.RunAsync(launcher, Fixture, default)).Status);
            Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, (await pending.WaitAsync(TestDeadline)).Status);
            Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed,
                (await supervisor.RunAsync(launcher, Fixture, default)).Status);
            Assert.Equal(0, launcher.Calls);
        }
        finally { source.Finish.TrySetResult(0); }
    }

    [Fact]
    public async Task Quarantined_source_keeps_its_cancelled_token_alive_until_that_read_drains()
    {
        var supervisor = new ArchiveWorkerSupervisor(TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(200));
        using var source = new StalledSource();
        var launcher = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
        var attempt = supervisor.RunFromSourceAsync(launcher, source, 6, default);
        var work = await source.ReadToken.Task.WaitAsync(TestDeadline);
        try
        {
            var result = await attempt.WaitAsync(TestDeadline);
            Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, result.Status);
            Assert.True(work.IsCancellationRequested);
            Assert.True(work.WaitHandle.WaitOne(0));
            int observed = 0;
            using (work.Register(() => observed++)) Assert.Equal(1, observed);
            Assert.True(source.CanRead);
        }
        finally { source.Finish.TrySetResult(0); }

        using var proofBudget = new CancellationTokenSource(TestDeadline);
        while (!IsDisposed(work)) await Task.Delay(10, proofBudget.Token);
        Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed,
            (await supervisor.RunAsync(launcher, Fixture, default)).Status);
        Assert.Equal(0, launcher.Calls);

        static bool IsDisposed(CancellationToken token)
        {
            try { _ = token.WaitHandle; return false; }
            catch (ObjectDisposedException) { return true; }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_owned_source_is_retired_only_after_its_exact_snapshot_settles(bool readFaults)
    {
        var supervisor = new ArchiveWorkerSupervisor(TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(200));
        var source = new StalledSource();
        var launcher = new InertLauncher((_, _, _, _) => Task.FromResult(ArchiveWorkerLaunchOutcome.RefusedCleanly));
        try
        {
            Task? drain;
            using (var owner = new ArchiveSourceLifetime(source))
            {
                var attempt = supervisor.RunFromSourceAsync(launcher, owner.Stream, 6, default);
                var result = await attempt.WaitAsync(TestDeadline);
                Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, result.Status);
                drain = result.PendingSourceRead;
                owner.DeferUntil(drain);
            }
            Assert.NotNull(drain);
            Assert.False(drain.IsCompleted);
            Assert.False(source.Disposed.Task.IsCompleted);
            Assert.True(source.CanRead);

            var refusal = await supervisor.RunFromSourceAsync(launcher, source, 6, default);
            Assert.Equal(ArchiveWorkerSupervisorStatus.ContainmentUnconfirmed, refusal.Status);
            Assert.Null(refusal.PendingSourceRead);
            Assert.Equal(0, launcher.Calls);

            if (readFaults) source.Finish.TrySetException(new IOException("Synthetic read failure."));
            else source.Finish.TrySetResult(0);
            await source.Disposed.Task.WaitAsync(TestDeadline);
            Assert.True(drain.IsFaulted);
            Assert.False(source.CanRead);
        }
        finally { source.Finish.TrySetResult(0); }
    }

    [Fact]
    public void Ordinary_owning_scope_disposes_on_return_without_an_ingress_task()
    {
        var source = new StalledSource();
        using (var owner = new ArchiveSourceLifetime(source)) Assert.Same(source, owner.Stream);
        Assert.True(source.Disposed.Task.IsCompleted);
        Assert.False(source.CanRead);
    }

    private sealed class StalledSource() : MemoryStream(Array.Empty<byte>(), writable: false)
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<int> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) Disposed.TrySetResult();
        }

        internal TaskCompletionSource<CancellationToken> ReadToken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadToken.TrySetResult(cancellationToken);
            Entered.TrySetResult();
            return new(Finish.Task); // Ordinary non-cooperative I/O fixture; no bytes or archive are decoded.
        }
    }

    private static async Task<byte[]> OrdinaryReply()
    {
        using var output = new MemoryStream();
        await ArchiveWorkerProtocol.WriteAsync(output,
            new(ArchiveWorkerStatus.Complete, [new ArchiveWorkerText("minutes.txt", "Quarterly minutes.")]), default);
        return output.ToArray();
    }

    private sealed class InertLauncher(
        Func<Guid, ArchiveWorkerHandoff, CancellationToken, CancellationToken, Task<ArchiveWorkerLaunchOutcome>> run)
        : IArchiveWorkerSupervisorLauncher
    {
        internal int Calls { get; private set; }

        public Task<ArchiveWorkerLaunchOutcome> LaunchAsync(Guid identity, ArchiveWorkerHandoff handoff,
            CancellationToken workCancellation, CancellationToken cleanupDeadline)
        {
            Calls++;
            return run(identity, handoff, workCancellation, cleanupDeadline);
        }
    }

    private sealed class InertLease(Guid identity, byte[] reply, Func<bool, CancellationToken, Task>? clean = null,
        Func<CancellationToken, Task>? finishRequest = null, int exitCode = 0, Stream? outputPipe = null,
        Func<CancellationToken, Task<int>>? exit = null) : IArchiveWorkerDuplexLease
    {
        private readonly InertWritePipe _request = new();
        public Guid Identity { get; } = identity;
        public Stream Output { get; } = outputPipe ?? new MemoryStream(reply, writable: false);
        public Stream Request => _request;
        internal byte[] RequestBytes => _request.Bytes;
        internal int CleanupCalls { get; private set; }
        internal bool CompletedRequest { get; private set; }

        public async Task CompleteRequestAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (finishRequest is not null) await finishRequest(cancellationToken);
            CompletedRequest = true;
        }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => exit?.Invoke(cancellationToken) ?? Task.FromResult(exitCode);

        public async Task StopAndDisposeAsync(bool stop, CancellationToken cancellationToken)
        {
            CleanupCalls++;
            try
            {
                if (clean is not null) await clean(stop, cancellationToken);
            }
            finally
            {
                Output.Dispose();
                Request.Dispose();
            }
        }
    }

    private sealed class InertWritePipe : Stream
    {
        private readonly MemoryStream _memory = new();
        internal byte[] Bytes => _memory.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() => _memory.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _memory.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => _memory.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing) _memory.Dispose();
            base.Dispose(disposing);
        }
    }
}
