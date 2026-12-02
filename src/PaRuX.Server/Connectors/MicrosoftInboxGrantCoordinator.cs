namespace PaRuX.Server.Connectors;

/// <summary>A Core-authenticated owner and account selected outside the browser, mail data, and model prompts.</summary>
internal sealed record MicrosoftInboxAccount(
    Guid OwnerSessionId, Guid TenantId, Guid AccountObjectId, string HomeAccountId, string Authority)
{
    internal GraphInboxOwnerApproval ReaderBinding => new(TenantId, AccountObjectId);

    internal bool IsValid =>
        OwnerSessionId != Guid.Empty && TenantId != Guid.Empty && AccountObjectId != Guid.Empty
        && HomeAccountId is { Length: > 0 and <= 256 } && HomeAccountId.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c))
        && string.Equals(Authority, "https://login.microsoftonline.com/" + TenantId.ToString("D") + "/v2.0",
            StringComparison.Ordinal);

    public override string ToString() => "Microsoft inbox account (redacted)";
}

/// <summary>
/// Trusted internal acquisition boundary. An eventual supported provider adapter must validate the application,
/// issuer/signature as appropriate, Graph audience, delegated token type, tenant/account/home-account, scopes,
/// and real expiry before attesting a result. Never implement this with browser input or a bearer import.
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
        selected == account && delegated && expiresUtc > now && bearer is { Length: > 0 and <= 8192 }
        && string.Equals(audience, MicrosoftGraphInboxGrant.GlobalAudience, StringComparison.Ordinal)
        && string.Equals(scope, MicrosoftGraphInboxGrant.BasicScope, StringComparison.Ordinal);

    internal MicrosoftGraphInboxGrant CreateGrant() => new(account.TenantId, account.AccountObjectId,
        ownerAuthorized: true, delegated, audience, scope, expiresUtc, bearer);

    public override string ToString() => "Microsoft inbox acquisition (redacted)";
}

/// <summary>
/// One in-memory owner grant, one pending acquisition, and one scoped read. This is internal groundwork: no route,
/// persistence, browser integration, or provider registration. No new work is admitted while a non-cooperative old
/// operation is still finishing. A sent request cannot be recalled: revocation cancels in-flight transport and
/// prevents old results from being returned, but is not a provider-side revocation.
/// </summary>
internal sealed class MicrosoftInboxGrantCoordinator : IDisposable
{
    private static readonly TimeSpan ConfirmationLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(12);
    private readonly object _gate = new();
    private readonly IMicrosoftInboxTrustedAcquirer _acquirer;
    private readonly InternetSettingsService _internet;
    private readonly TimeProvider _clock;
    private Session? _session;
    private int _acquiring, _reading;
    private bool _disposed;

    internal MicrosoftInboxGrantCoordinator(IMicrosoftInboxTrustedAcquirer acquirer, InternetSettingsService internet,
        TimeProvider? clock = null)
    {
        _acquirer = acquirer ?? throw new ArgumentNullException(nameof(acquirer));
        _internet = internet ?? throw new ArgumentNullException(nameof(internet));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Acquisition cannot publish an active grant. Only the authenticated owner may see the opaque decision ID.</summary>
    internal async Task<Guid?> PrepareAsync(MicrosoftInboxAccount selected, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!selected.IsValid) return null;

        using var deadline = new CancellationTokenSource(ConfirmationLifetime, _clock);
        Session session;
        CancellationTokenSource linked;
        lock (_gate)
        {
            PruneLocked();
            if (_disposed || _session != null || !_internet.GetEnabled()) return null;
            CancellationToken internetEpoch = _internet.SwitchOffToken;
            if (internetEpoch.IsCancellationRequested || Interlocked.CompareExchange(ref _acquiring, 1, 0) != 0) return null;
            _session = session = new Session(selected, internetEpoch, _clock.GetTimestamp());
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Revoked, internetEpoch, deadline.Token);
        }

        using (linked)
        {
            bool prepared = false, started = false;
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                Task<MicrosoftInboxAttestation?> operation = _acquirer.AcquireAsync(selected, linked.Token);
                Track(operation, () => Interlocked.Exchange(ref _acquiring, 0));
                started = true;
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

    internal bool Disconnect(Guid ownerSessionId)
    {
        lock (_gate)
        {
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

    private bool IsCurrentLocked(Session session) =>
        !_disposed && ReferenceEquals(_session, session) && !session.InternetEpoch.IsCancellationRequested && _internet.GetEnabled();

    private void PruneLocked()
    {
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
            RevokeLocked();
        }
    }

    private sealed class Session
    {
        internal Session(MicrosoftInboxAccount account, CancellationToken internetEpoch, long started)
        {
            Account = account;
            InternetEpoch = internetEpoch;
            Started = started;
            Revoked = Cancellation.Token;
        }

        internal MicrosoftInboxAccount Account { get; }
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
