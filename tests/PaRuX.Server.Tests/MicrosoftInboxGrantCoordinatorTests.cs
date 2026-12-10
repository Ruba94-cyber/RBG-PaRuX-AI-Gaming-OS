using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MicrosoftInboxGrantCoordinatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-inbox-grant-" + Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new();
    private readonly MicrosoftInboxAccount _owner = Account();
    private readonly InternetSettingsService _internet;

    public MicrosoftInboxGrantCoordinatorTests()
    {
        _internet = new InternetSettingsService(_root);
        _internet.SetEnabled(true);
    }

    [Fact]
    public async Task Prompt_is_local_and_missing_or_wrong_decision_never_invokes_acquirer()
    {
        int invocations = 0;
        using var coordinator = Coordinator((selected, _) =>
        {
            invocations++;
            return Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected));
        });

        Assert.Null(await coordinator.PrepareAsync(_owner, Guid.NewGuid(), approved: true));
        var prompt = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(coordinator.TryCreateAcquisitionPrompt(_owner));
        Assert.Equal("https://graph.microsoft.com/Mail.ReadBasic", MicrosoftInboxAcquisitionPrompt.Scope);
        Assert.DoesNotContain(prompt.IntentId.ToString(), prompt.ToString(), StringComparison.Ordinal);
        Assert.Equal("Connect to Microsoft to let PaRuX read basic Inbox message information for the selected account. " +
            "PaRuX will not read message bodies or attachments, send mail, or make changes.", MicrosoftInboxAcquisitionPrompt.ConsentText);
        Assert.Null(coordinator.TryCreateAcquisitionPrompt(_owner));
        Assert.Null(await coordinator.PrepareAsync(_owner with { OwnerSessionId = Guid.NewGuid() }, prompt.IntentId, approved: true));
        Assert.Null(await coordinator.PrepareAsync(_owner with { TenantId = Guid.NewGuid() }, prompt.IntentId, approved: true));
        Assert.Null(await coordinator.PrepareAsync(_owner with { AccountObjectId = Guid.NewGuid() }, prompt.IntentId, approved: true));
        Assert.Null(await coordinator.PrepareAsync(_owner with { HomeAccountId = "another-home" }, prompt.IntentId, approved: true));
        Assert.Null(await coordinator.PrepareAsync(_owner with { Authority = "another-authority" }, prompt.IntentId, approved: true));
        Assert.Equal(0, invocations);

        Guid? separateDecision = await coordinator.PrepareAsync(_owner, prompt.IntentId, approved: true);
        Assert.NotNull(separateDecision);
        Assert.NotEqual(prompt.IntentId, separateDecision.Value);
        Assert.Null(await coordinator.PrepareAsync(_owner, prompt.IntentId, approved: true));
        Assert.Equal(1, invocations);
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead));
        Assert.False(coordinator.TryDecide(_owner, prompt.IntentId, approved: true));
        Assert.True(coordinator.TryDecide(_owner, separateDecision.Value, approved: true));
        Assert.NotNull(await coordinator.ReadAsync(_owner, GrantRead));
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("offline")]
    [InlineData("expiry")]
    [InlineData("disconnect")]
    [InlineData("cancel")]
    [InlineData("dispose")]
    public async Task Invalidated_prompt_cannot_dispatch_or_be_replayed(string how)
    {
        int invocations = 0;
        using var coordinator = Coordinator((selected, _) =>
        {
            invocations++;
            return Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected));
        });
        Guid intent = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(coordinator.TryCreateAcquisitionPrompt(_owner)).IntentId;

        switch (how)
        {
            case "decline": Assert.Null(await coordinator.PrepareAsync(_owner, intent, approved: false)); break;
            case "offline":
                _internet.SetEnabled(false);
                Assert.Null(coordinator.TryCreateAcquisitionPrompt(_owner));
                _internet.SetEnabled(true); // not the epoch in which the owner was prompted
                break;
            case "expiry": _clock.Advance(MicrosoftInboxGrantCoordinator.AcquisitionIntentLifetime); break;
            case "disconnect":
                Assert.False(coordinator.Disconnect(Guid.NewGuid()));
                Assert.True(coordinator.Disconnect(_owner.OwnerSessionId));
                break;
            case "cancel":
                using (var caller = new CancellationTokenSource())
                {
                    caller.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        coordinator.PrepareAsync(_owner, intent, approved: true, cancellationToken: caller.Token));
                }
                break;
            case "dispose": coordinator.Dispose(); break;
        }

        Assert.Null(await coordinator.PrepareAsync(_owner, intent, approved: true));
        Assert.Equal(0, invocations);
    }

    [Fact]
    public void Cancel_pending_intent_cannot_revoke_a_replacement_or_other_account()
    {
        int invocations = 0;
        using var coordinator = Coordinator((_, _) =>
        {
            invocations++;
            return Task.FromResult<MicrosoftInboxAttestation?>(null);
        });
        Guid first = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(coordinator.TryCreateAcquisitionPrompt(_owner)).IntentId;
        Assert.False(coordinator.TryCancelAcquisition(_owner with { AccountObjectId = Guid.NewGuid() }, first));
        Assert.False(coordinator.TryCancelAcquisition(_owner with { OwnerSessionId = Guid.NewGuid() }, first));
        Assert.True(coordinator.TryCancelAcquisition(_owner, first));
        Guid replacement = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(coordinator.TryCreateAcquisitionPrompt(_owner)).IntentId;
        Assert.False(coordinator.TryCancelAcquisition(_owner, first));
        Assert.False(coordinator.TryCancelAcquisition(_owner, Guid.Empty));
        Assert.True(coordinator.TryCancelAcquisition(_owner, replacement));
        Assert.Equal(0, invocations);
    }

    [Fact]
    public async Task Cancel_exact_inflight_acquisition_discards_its_completion_and_waits_for_drain()
    {
        CancellationToken observed = default;
        var held = new TaskCompletionSource<MicrosoftInboxAttestation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = Coordinator((_, ct) => { observed = ct; return held.Task; });
        Guid intent = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(coordinator.TryCreateAcquisitionPrompt(_owner)).IntentId;
        Task<Guid?> pending = coordinator.PrepareAsync(_owner, intent, approved: true);
        Assert.True(observed.CanBeCanceled);
        Assert.False(coordinator.TryCancelAcquisition(_owner, Guid.NewGuid()));
        Assert.True(coordinator.TryCancelAcquisition(_owner, intent));
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(observed.IsCancellationRequested);
        Assert.Null(coordinator.TryCreateAcquisitionPrompt(_owner));
        held.SetResult(null);
    }

    [Fact]
    public async Task Concurrent_decision_attempt_can_dispatch_the_acquirer_only_once()
    {
        int invocations = 0;
        var pending = new TaskCompletionSource<MicrosoftInboxAttestation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = Coordinator((_, _) => { Interlocked.Increment(ref invocations); return pending.Task; });
        Guid intent = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(coordinator.TryCreateAcquisitionPrompt(_owner)).IntentId;

        Task<Guid?> admitted = coordinator.PrepareAsync(_owner, intent, approved: true);
        Assert.Null(await coordinator.PrepareAsync(_owner, intent, approved: true));
        Assert.Null(coordinator.TryCreateAcquisitionPrompt(_owner));
        Assert.Equal(1, invocations);
        pending.SetResult(Attest(_owner));
        Assert.NotNull(await admitted);
    }

    [Fact]
    public async Task Synchronous_acquirer_failure_consumes_only_that_prompt_and_allows_a_new_explicit_approval()
    {
        int invocations = 0;
        using var coordinator = Coordinator((selected, _) =>
        {
            if (++invocations == 1) throw new InvalidOperationException("Fixture adapter is not configured.");
            return Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected));
        });

        Guid first = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(coordinator.TryCreateAcquisitionPrompt(_owner)).IntentId;
        Assert.Null(await coordinator.PrepareAsync(_owner, first, approved: true));
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead));
        Assert.Null(await coordinator.PrepareAsync(_owner, first, approved: true));
        Assert.Equal(1, invocations);

        Guid retry = Assert.IsType<MicrosoftInboxAcquisitionPrompt>(coordinator.TryCreateAcquisitionPrompt(_owner)).IntentId;
        Assert.NotEqual(first, retry);
        Assert.Equal(1, invocations);
        Guid? decision = await coordinator.PrepareAsync(_owner, retry, approved: true);
        Assert.NotNull(decision);
        Assert.Equal(2, invocations);
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead));
        Assert.True(coordinator.TryDecide(_owner, decision.Value, approved: true));
        Assert.NotNull(await coordinator.ReadAsync(_owner, GrantRead));
    }

    [Fact]
    public async Task Synchronous_reader_failure_closes_its_scoped_source_and_allows_a_fresh_owner_read()
    {
        using var coordinator = Coordinator((selected, _) => Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected)));
        await ConfirmAsync(coordinator);
        IMicrosoftGraphInboxGrantSource? abandoned = null;
        Assert.Null(await coordinator.ReadAsync(_owner, (source, _) =>
        {
            abandoned = source;
            throw new InvalidOperationException("Fixture reader is not configured.");
        }));

        Assert.NotNull(abandoned);
        Assert.Null(await abandoned.AcquireAsync(_owner.ReaderBinding, CancellationToken.None));
        Assert.NotNull(await coordinator.ReadAsync(_owner, GrantRead));
    }

    [Fact]
    public async Task Trusted_attestation_remains_unpublished_until_exact_owner_and_identity_confirm()
    {
        using var coordinator = Coordinator((selected, _) => Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected)));
        Guid decision = (await PrepareAfterOwnerApprovalAsync(coordinator))!.Value;
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead));
        Assert.False(coordinator.TryDecide(_owner with { OwnerSessionId = Guid.NewGuid() }, decision, approved: true));
        Assert.False(coordinator.TryDecide(_owner with { HomeAccountId = "different-home" }, decision, approved: true));
        Assert.False(coordinator.TryDecide(_owner, Guid.NewGuid(), approved: true));
        Assert.True(coordinator.TryDecide(_owner, decision, approved: true));
        Assert.False(coordinator.TryDecide(_owner, decision, approved: true));
        Assert.Null(await coordinator.ReadAsync(_owner with { HomeAccountId = "other-home" }, GrantRead));
        Assert.Equal(GraphInboxReadStatus.Success, (await coordinator.ReadAsync(_owner, GrantRead))?.Status);
    }

    [Fact]
    public async Task Decline_and_stale_confirmation_do_not_publish_and_cannot_be_replayed()
    {
        using var coordinator = Coordinator((selected, _) => Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected, hours: 3)));
        Guid declined = (await PrepareAfterOwnerApprovalAsync(coordinator))!.Value;
        Assert.True(coordinator.TryDecide(_owner, declined, approved: false));
        Assert.False(coordinator.TryDecide(_owner, declined, approved: true));
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead));

        Guid stale = (await PrepareAfterOwnerApprovalAsync(coordinator))!.Value;
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(coordinator.TryDecide(_owner, stale, approved: true));
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead));
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("object")]
    [InlineData("home")]
    [InlineData("authority")]
    [InlineData("scope")]
    [InlineData("audience")]
    [InlineData("application")]
    [InlineData("expiry")]
    [InlineData("malformed-bearer")]
    public async Task Nonmatching_or_expired_trusted_attestations_cannot_be_published(string mismatch)
    {
        var reported = mismatch switch
        {
            "tenant" => _owner with { TenantId = Guid.NewGuid() },
            "object" => _owner with { AccountObjectId = Guid.NewGuid() },
            "home" => _owner with { HomeAccountId = "other-home" },
            "authority" => _owner with { Authority = "https://login.microsoftonline.com/common/v2.0" },
            _ => _owner
        };
        using var coordinator = Coordinator((_, _) => Task.FromResult<MicrosoftInboxAttestation?>(new(
            reported, delegated: mismatch != "application",
            mismatch == "audience" ? "another-audience" : MicrosoftGraphInboxGrant.GlobalAudience,
            mismatch == "scope" ? "Mail.ReadBasic Mail.Read" : MicrosoftGraphInboxGrant.BasicScope,
            _clock.GetUtcNow().AddHours(mismatch == "expiry" ? 0 : 1),
            mismatch == "malformed-bearer" ? "synthetic=invalid" : "synthetic-fixture")));
        Assert.Null(await PrepareAfterOwnerApprovalAsync(coordinator));
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead));
    }

    [Fact]
    public async Task Offline_or_expired_policy_is_rechecked_at_grant_handoff_and_on_read_completion()
    {
        using var coordinator = Coordinator((selected, _) => Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected)));
        await ConfirmAsync(coordinator);
        bool expiryRechecked = false;
        Assert.Null(await coordinator.ReadAsync(_owner, async (source, cancellation) =>
        {
            _clock.Advance(TimeSpan.FromHours(1));
            expiryRechecked = await source.AcquireAsync(_owner.ReaderBinding, cancellation) == null;
            return Success();
        }));

        Assert.True(expiryRechecked);
        await ConfirmAsync(coordinator);
        bool offlineRechecked = false;
        Assert.Null(await coordinator.ReadAsync(_owner, async (source, cancellation) =>
        {
            _internet.SetEnabled(false);
            offlineRechecked = await source.AcquireAsync(_owner.ReaderBinding, cancellation) == null;
            return Success();
        }));
        Assert.True(offlineRechecked);
        Assert.Null(await PrepareAfterOwnerApprovalAsync(coordinator));
        _internet.SetEnabled(true);
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead)); // old Internet epoch cannot be revived
    }

    [Fact]
    public async Task Cancelled_acquisition_cannot_be_resurrected_by_its_late_result()
    {
        var provider = new TaskCompletionSource<MicrosoftInboxAttestation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = Coordinator((_, token) => { entered.SetResult(token); return provider.Task; });
        using var caller = new CancellationTokenSource();
        Task<Guid?> preparing = PrepareAfterOwnerApprovalAsync(coordinator, caller.Token);
        CancellationToken observed = await entered.Task;
        caller.Cancel();
        Assert.True(observed.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparing);
        Assert.Null(await PrepareAfterOwnerApprovalAsync(coordinator)); // non-cooperative acquirer still occupies its slot
        provider.SetResult(Attest(_owner));
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead));
    }

    [Fact]
    public async Task Disconnect_cancels_pending_acquisition_and_blocks_a_late_attestation()
    {
        var provider = new TaskCompletionSource<MicrosoftInboxAttestation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = Coordinator((_, token) => { entered.SetResult(token); return provider.Task; });
        Task<Guid?> preparing = PrepareAfterOwnerApprovalAsync(coordinator);

        CancellationToken observed = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(coordinator.Disconnect(_owner.OwnerSessionId));
        Assert.Null(await preparing.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(observed.IsCancellationRequested);
        provider.SetResult(Attest(_owner));
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead));
    }

    [Fact]
    public async Task Disconnect_invalidates_inflight_read_even_if_the_consumer_ignores_cancellation()
    {
        using var coordinator = Coordinator((selected, _) => Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected)));
        await ConfirmAsync(coordinator);
        var exchange = new TaskCompletionSource<GraphInboxReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<GraphInboxReadResult?> reading = coordinator.ReadAsync(_owner, async (source, token) =>
        {
            Assert.NotNull(await source.AcquireAsync(_owner.ReaderBinding, token));
            entered.SetResult(token);
            return await exchange.Task; // intentionally non-cooperative, no real transport
        });

        CancellationToken observed = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(coordinator.Disconnect(Guid.NewGuid()));
        Assert.True(coordinator.Disconnect(_owner.OwnerSessionId));
        Assert.Null(await reading.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(observed.IsCancellationRequested);

        await ConfirmAsync(coordinator);
        Assert.Null(await coordinator.ReadAsync(_owner, GrantRead)); // old operation still holds the read slot
        exchange.SetResult(Success());
    }

    [Fact]
    public async Task Scoped_source_never_hands_out_a_grant_for_other_account_or_after_the_read()
    {
        using var coordinator = Coordinator((selected, _) => Task.FromResult<MicrosoftInboxAttestation?>(Attest(selected)));
        await ConfirmAsync(coordinator);
        IMicrosoftGraphInboxGrantSource? captured = null;
        Assert.NotNull(await coordinator.ReadAsync(_owner, async (source, token) =>
        {
            captured = source;
            Assert.Null(await source.AcquireAsync(new GraphInboxOwnerApproval(_owner.TenantId, Guid.NewGuid()), token));
            Assert.NotNull(await source.AcquireAsync(_owner.ReaderBinding, token));
            Assert.Null(await source.AcquireAsync(_owner.ReaderBinding, token));
            return Success();
        }));
        Assert.NotNull(captured);
        Assert.Null(await captured.AcquireAsync(_owner.ReaderBinding, CancellationToken.None));
    }

    private async Task<GraphInboxReadResult> GrantRead(IMicrosoftGraphInboxGrantSource source, CancellationToken token)
    {
        Assert.NotNull(await source.AcquireAsync(_owner.ReaderBinding, token));
        return Success();
    }

    private Task<Guid?> PrepareAfterOwnerApprovalAsync(MicrosoftInboxGrantCoordinator coordinator, CancellationToken ct = default)
    {
        MicrosoftInboxAcquisitionPrompt? prompt = coordinator.TryCreateAcquisitionPrompt(_owner);
        return prompt == null ? Task.FromResult<Guid?>(null)
            : coordinator.PrepareAsync(_owner, prompt.IntentId, approved: true, cancellationToken: ct);
    }

    private async Task ConfirmAsync(MicrosoftInboxGrantCoordinator coordinator)
    {
        Guid? id = await PrepareAfterOwnerApprovalAsync(coordinator);
        Assert.NotNull(id);
        Assert.True(coordinator.TryDecide(_owner, id.Value, approved: true));
    }

    private MicrosoftInboxGrantCoordinator Coordinator(
        Func<MicrosoftInboxAccount, CancellationToken, Task<MicrosoftInboxAttestation?>> operation) =>
        new(new Acquirer(operation), _internet, _clock);

    private MicrosoftInboxAttestation Attest(MicrosoftInboxAccount account, int hours = 1) =>
        new(account, delegated: true, MicrosoftGraphInboxGrant.GlobalAudience, MicrosoftGraphInboxGrant.BasicScope,
            _clock.GetUtcNow().AddHours(hours), "synthetic-fixture");

    private static MicrosoftInboxAccount Account()
    {
        Guid tenant = Guid.NewGuid();
        return new(Guid.NewGuid(), tenant, Guid.NewGuid(), "synthetic-home",
            "https://login.microsoftonline.com/" + tenant.ToString("D") + "/v2.0");
    }

    private static GraphInboxReadResult Success() =>
        new(GraphInboxReadStatus.Success, [], new("synthetic", "inbox"), HasMore: false);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class Acquirer(Func<MicrosoftInboxAccount, CancellationToken, Task<MicrosoftInboxAttestation?>> operation)
        : IMicrosoftInboxTrustedAcquirer
    {
        public Task<MicrosoftInboxAttestation?> AcquireAsync(MicrosoftInboxAccount selected, CancellationToken cancellationToken) =>
            operation(selected, cancellationToken);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private long _stamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _stamp;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan elapsed) { _now += elapsed; _stamp += elapsed.Ticks; }
    }
}
