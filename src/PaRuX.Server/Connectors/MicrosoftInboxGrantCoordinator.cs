namespace PaRuX.Server.Connectors;

/// <summary>A Core-authenticated owner and account selected outside the browser, mail data, and model prompts.</summary>
internal sealed record MicrosoftInboxAccount(
    Guid OwnerSessionId, Guid TenantId, Guid AccountObjectId, string HomeAccountId, string Authority)
{
    // The composed connector requires the configured public native application ID.
    internal Guid ClientId { get; init; }

    internal GraphInboxOwnerApproval ReaderBinding => new(TenantId, AccountObjectId);

    internal bool IsValid =>
        OwnerSessionId != Guid.Empty && TenantId != Guid.Empty && AccountObjectId != Guid.Empty
        && HomeAccountId is { Length: > 0 and <= 256 } && HomeAccountId.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c))
        && string.Equals(Authority, "https://login.microsoftonline.com/" + TenantId.ToString("D") + "/v2.0",
            StringComparison.Ordinal);

    public override string ToString() => "Microsoft inbox account (redacted)";
}

/// <summary>
/// Trusted internal acquisition boundary. An eventual supported native SDK adapter must bind the acquisition
/// to the configured public application, approved authority and requested Graph resource. Compare signed-in
/// tenant/account/home-account and scopes/expiry using provider SDK metadata; Graph validates its opaque
/// access token, not this native client. Do not decode Graph bearer claims or accept an imported token.
/// https://learn.microsoft.com/en-us/entra/identity-platform/access-tokens
/// This trusted call must return its task promptly (no synchronous
/// waiting or callbacks into the coordinator before return). Never implement it with browser input or a bearer import.
/// </summary>
internal interface IMicrosoftInboxTrustedAcquirer
{
    Task<MicrosoftInboxAttestation?> AcquireAsync(MicrosoftInboxAccount selected, CancellationToken cancellationToken);
}

internal sealed class MicrosoftInboxAttestation(
    MicrosoftInboxAccount account, bool delegated, string audience, string scope, DateTimeOffset expiresUtc, string bearer)
{
    internal DateTimeOffset ExpiresUtc => expiresUtc;
    internal bool Matches(MicrosoftInboxAccount selected, DateTimeOffset now) =>
        selected == account && delegated && expiresUtc > now && MicrosoftGraphInboxGrant.IsValidBearer(bearer)
        && string.Equals(audience, MicrosoftGraphInboxGrant.GlobalAudience, StringComparison.Ordinal)
        && string.Equals(scope, MicrosoftGraphInboxGrant.BasicScope, StringComparison.Ordinal);

    internal MicrosoftGraphInboxGrant CreateGrant() => new(account.TenantId, account.AccountObjectId,
        ownerAuthorized: true, delegated, audience, scope, expiresUtc, bearer);

    public override string ToString() => "Microsoft inbox acquisition (redacted)";
}

/// <summary>Opaque, local-only request for the first owner decision; issuance itself grants nothing.</summary>
internal sealed record MicrosoftInboxAcquisitionPrompt(Guid IntentId)
{
    internal const string Scope = MicrosoftOAuthTransactions.MailReadBasicScope;
    internal const string ConsentText =
        "Connect to Microsoft to let PaRuX read basic Inbox message information for the selected account. " +
        "PaRuX will not read message bodies or attachments, send mail, or make changes.";

    public override string ToString() => "Microsoft inbox acquisition prompt (redacted)";
}

/// <summary>
/// One in-memory owner grant, one pending approval or acquisition, and one scoped read. This is internal groundwork: no route,
/// persistence, browser integration, or provider registration. No new work is admitted while a non-cooperative old
/// operation is still finishing. A sent request cannot be recalled: revocation cancels in-flight transport and
/// prevents old results from being returned, but is not a provider-side revocation.
/// </summary>
internal sealed class MicrosoftInboxGrantCoordinator : IDisposable
{
    internal static readonly TimeSpan AcquisitionIntentLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ConfirmationLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(12);
    private readonly object _gate = new();
    private readonly IMicrosoftInboxTrustedAcquirer _acquirer;
    private readonly InternetSettingsService _internet;
    private readonly TimeProvider _clock;
    private Session? _session;
    private PendingIntent? _pendingIntent;
    private int _acquiring, _reading;
    private bool _disposed;

    internal MicrosoftInboxGrantCoordinator(IMicrosoftInboxTrustedAcquirer acquirer, InternetSettingsService internet,
        TimeProvider? clock = null)
    {
        _acquirer = acquirer ?? throw new ArgumentNullException(nameof(acquirer));
        _internet = internet ?? throw new ArgumentNullException(nameof(internet));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Called by the future trusted local owner surface before it prompts. Never invokes acquisition.</summary>
    internal MicrosoftInboxAcquisitionPrompt? TryCreateAcquisitionPrompt(MicrosoftInboxAccount selected)
    {
        if (!selected.IsValid) return null;
        lock (_gate)
        {
            PruneLocked();
            if (_disposed || _pendingIntent != null || _session != null || Volatile.Read(ref _acquiring) != 0)
                return null;

            CancellationToken internetEpoch = _internet.SwitchOffToken;
            if (internetEpoch.IsCancellationRequested) return null;
            var prompt = new MicrosoftInboxAcquisitionPrompt(Guid.NewGuid());
            _pendingIntent = new(selected, prompt.IntentId, internetEpoch, _clock.GetTimestamp());
            return prompt;
        }
    }

    /// <summary>
    /// A trusted local surface reports an explicit decision for this exact selected identity. This is
    /// distinct from the post-acquisition decision; accepting this prompt cannot publish an active grant.
    /// </summary>
    internal async Task<Guid?> PrepareAsync(MicrosoftInboxAccount selected, Guid intentId, bool approved,
        CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(ConfirmationLifetime, _clock);
        Session session;
        CancellationTokenSource linked;
        lock (_gate)
        {
            PruneLocked();
            if (_pendingIntent is not { } intent || intent.Id != intentId || intent.Account != selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }

            // A matching decline or canceled dispatch also consumes the prompt; it cannot be replayed.
            _pendingIntent = null;
            cancellationToken.ThrowIfCancellationRequested();
            if (!approved || _session != null || !IsCurrentEpoch(intent.InternetEpoch)
                || Interlocked.CompareExchange(ref _acquiring, 1, 0) != 0)
                return null;
            _session = session = new Session(selected, intent.Id, intent.InternetEpoch, _clock.GetTimestamp());
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Revoked, intent.InternetEpoch, deadline.Token);
        }

        using (linked)
        {
            bool prepared = false, started = false;
            try
            {
                Task<MicrosoftInboxAttestation?> operation;
                lock (_gate)
                {
                    // Serialize the synchronous handoff with local disconnect/disposal. Never
                    // await the trusted acquirer here; it must return its task promptly.
                    PruneLocked();
                    linked.Token.ThrowIfCancellationRequested();
                    if (!IsCurrentLocked(session)) return null;
                    operation = _acquirer.AcquireAsync(selected, linked.Token);
                    Track(operation, () => Interlocked.Exchange(ref _acquiring, 0));
                    started = true;
                }
                MicrosoftInboxAttestation? acquired = await operation.WaitAsync(linked.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    PruneLocked();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsCurrentLocked(session) || linked.IsCancellationRequested ||
                        acquired?.Matches(selected, _clock.GetUtcNow()) != true)
                        return null;
                    session.Attestation = acquired;
                    prepared = true;
                    return session.DecisionId;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
            finally
            {
                if (!prepared)
                    lock (_gate)
                        if (ReferenceEquals(_session, session)) RevokeLocked();
                if (!started) Interlocked.Exchange(ref _acquiring, 0);
            }
        }
    }

    /// <summary>Called only by a trusted local owner confirmation surface; decline clears the pending token.</summary>
    internal bool TryDecide(MicrosoftInboxAccount selected, Guid decisionId, bool approved)
    {
        lock (_gate)
        {
            PruneLocked();
            if (_session is not { Approved: false, Attestation: not null } session || session.Account != selected ||
                session.DecisionId != decisionId || !IsCurrentLocked(session))
                return false;
            if (approved) session.Approved = true;
            else RevokeLocked();
            return true;
        }
    }

    // Cancel only the exact pending/in-progress local consent; a stale UI
    // dismissal must not disconnect a replacement or an approved account.
    internal bool TryCancelAcquisition(MicrosoftInboxAccount selected, Guid intentId)
    {
        if (intentId == Guid.Empty) return false;
        lock (_gate)
        {
            PruneLocked();
            if (_pendingIntent is { } pending && pending.Id == intentId && pending.Account == selected)
            {
                _pendingIntent = null;
                return true;
            }
            if (_session is not { Approved: false } session || session.AcquisitionIntentId != intentId
                || session.Account != selected)
                return false;
            RevokeLocked();
            return true;
        }
    }

    internal bool Disconnect(Guid ownerSessionId)
    {
        lock (_gate)
        {
            if (_pendingIntent?.Account.OwnerSessionId == ownerSessionId)
            {
                _pendingIntent = null;
                return true;
            }
            if (_session is null || _session.Account.OwnerSessionId != ownerSessionId) return false;
            RevokeLocked();
            return true;
        }
    }

    /// <summary>
    /// Trusted integration must pass this source and cancellation token to the read-only Graph inbox reader.
    /// Never store either or retry using a less restrictive source. A missing result means no authorized output.
    /// </summary>
    internal async Task<GraphInboxReadResult?> ReadAsync(MicrosoftInboxAccount selected,
        Func<IMicrosoftGraphInboxGrantSource, CancellationToken, Task<GraphInboxReadResult>> read,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(ReadBudget, _clock);
        Session session;
        CancellationTokenSource linked;
        lock (_gate)
        {
            PruneLocked();
            if (_session is not { Approved: true } current || current.Account != selected || !IsCurrentLocked(current)
                || Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
                return null;
            session = current;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Revoked, session.InternetEpoch, deadline.Token);
        }

        using (linked)
        {
            var scoped = new ScopedRead(this, session, linked.Token);
            bool started = false;
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                Task<GraphInboxReadResult> operation = read(scoped, linked.Token);
                Track(operation, () => Interlocked.Exchange(ref _reading, 0));
                started = true;
                GraphInboxReadResult result = await operation.WaitAsync(linked.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    PruneLocked();
                    cancellationToken.ThrowIfCancellationRequested();
                    return scoped.Granted && IsCurrentLocked(session) && !linked.IsCancellationRequested ? result : null;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
            finally
            {
                lock (_gate) scoped.Closed = true;
                if (!started) Interlocked.Exchange(ref _reading, 0);
            }
        }
    }

    private bool IsCurrentEpoch(CancellationToken epoch) =>
        !epoch.IsCancellationRequested && _internet.SwitchOffToken == epoch;

    private bool IsCurrentLocked(Session session) =>
        !_disposed && ReferenceEquals(_session, session) && IsCurrentEpoch(session.InternetEpoch);

    private void PruneLocked()
    {
        if (_pendingIntent is { } pending && (_disposed || !IsCurrentEpoch(pending.InternetEpoch) ||
            _clock.GetElapsedTime(pending.Started) >= AcquisitionIntentLifetime))
            _pendingIntent = null;
        if (_session is not { } current) return;
        if (!IsCurrentLocked(current) ||
            (!current.Approved && _clock.GetElapsedTime(current.Started) >= ConfirmationLifetime) ||
            (current.Attestation is { } attestation && attestation.ExpiresUtc <= _clock.GetUtcNow()))
            RevokeLocked();
    }

    private void RevokeLocked()
    {
        if (_session is not { } current) return;
        _session = null;
        current.Attestation = null;
        Track(current.Cancellation.CancelAsync(), current.Cancellation.Dispose);
    }

    private static void Track(Task operation, Action finished) =>
        _ = operation.ContinueWith(task =>
        {
            _ = task.Exception;
            finished();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _pendingIntent = null;
            RevokeLocked();
        }
    }

    private sealed record PendingIntent(MicrosoftInboxAccount Account, Guid Id, CancellationToken InternetEpoch, long Started);

    private sealed class Session
    {
        internal Session(MicrosoftInboxAccount account, Guid acquisitionIntentId, CancellationToken internetEpoch, long started)
        {
            Account = account;
            AcquisitionIntentId = acquisitionIntentId;
            InternetEpoch = internetEpoch;
            Started = started;
            Revoked = Cancellation.Token;
        }

        internal MicrosoftInboxAccount Account { get; }
        internal Guid AcquisitionIntentId { get; }
        internal CancellationToken InternetEpoch { get; }
        internal long Started { get; }
        internal Guid DecisionId { get; } = Guid.NewGuid();
        internal CancellationTokenSource Cancellation { get; } = new();
        internal CancellationToken Revoked { get; }
        internal MicrosoftInboxAttestation? Attestation { get; set; }
        internal bool Approved { get; set; }
    }

    private sealed class ScopedRead(MicrosoftInboxGrantCoordinator owner, Session session, CancellationToken readToken)
        : IMicrosoftGraphInboxGrantSource
    {
        internal bool Granted { get; private set; }
        internal bool Closed { get; set; }

        public ValueTask<MicrosoftGraphInboxGrant?> AcquireAsync(GraphInboxOwnerApproval approval, CancellationToken cancellationToken)
        {
            lock (owner._gate)
            {
                owner.PruneLocked();
                if (Closed || Granted || readToken.IsCancellationRequested || cancellationToken.IsCancellationRequested ||
                    !owner.IsCurrentLocked(session) || !session.Approved || approval != session.Account.ReaderBinding ||
                    session.Attestation is not { } attestation)
                    return ValueTask.FromResult<MicrosoftGraphInboxGrant?>(null);
                Granted = true;
                return ValueTask.FromResult<MicrosoftGraphInboxGrant?>(attestation.CreateGrant());
            }
        }
    }
}
