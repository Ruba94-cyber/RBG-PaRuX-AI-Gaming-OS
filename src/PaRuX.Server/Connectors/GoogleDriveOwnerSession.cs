namespace PaRuX.Server.Connectors;

/// <summary>Trusted host identity, not caller/model input. A role/profile change permanently cancels its epoch.</summary>
internal sealed record GoogleDriveOwnerContext(Guid ProfileId, Guid OwnerSessionId, bool IsOwner, CancellationToken RoleEpoch)
{
    internal bool IsCurrent => ProfileId != Guid.Empty && OwnerSessionId != Guid.Empty && IsOwner
        && RoleEpoch.CanBeCanceled && !RoleEpoch.IsCancellationRequested;
    public override string ToString() => "Google Drive owner context (redacted)";
}

/// <summary>
/// Default-off, in-memory connector for one profile and one explicitly reviewed account/client/folder.
/// The future desktop owner boundary must attest the configured publisher client, the reviewed binding and live role
/// epoch; the injected source must attest a real Google delegated grant and return its ValueTask promptly.
/// No persistence, provider-side revocation, OAuth registration, or UI integration.
/// </summary>
internal sealed class GoogleDriveOwnerSession : IDisposable
{
    internal const string ConsentSummary = "Google grants PaRuX metadata access across the connected Drive account. "
        + "PaRuX requests metadata only for the selected folder and does not list its contents, download, or make changes.";
    private const string GoogleClientSuffix = ".apps.googleusercontent.com";
    private readonly object _gate = new();
    private readonly Guid _profileId;
    private readonly string _publisherClientId;
    private readonly InternetSettingsService _internet;
    private readonly GoogleDriveFolderReader _reader;
    private readonly AcquisitionFence _source;
    private readonly DispatchFence _dispatch;
    private Binding? _binding;
    private bool _reading;
    private bool _disposed;

    /// <summary>In-process identity for one local approval; contains no account, folder or credential.</summary>
    internal sealed class BindingReceipt { }

    private sealed record Binding(GoogleDriveOwnerContext Owner, GoogleDriveFolderApproval Reviewed,
        BindingReceipt Receipt, CancellationToken InternetEpoch, CancellationTokenSource Disconnected)
    {
        internal bool IsCurrent => Owner.IsCurrent && !InternetEpoch.IsCancellationRequested
            && !Disconnected.IsCancellationRequested;
    }

    internal GoogleDriveOwnerSession(Guid profileId, string publisherClientId, InternetSettingsService internet,
        IGoogleDriveFolderGrantSource trustedSource, HttpMessageHandler transport, TimeSpan? testBudget = null)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("Expected a concrete profile.", nameof(profileId));
        if (publisherClientId == null || publisherClientId.Length <= GoogleClientSuffix.Length
            || !publisherClientId.EndsWith(GoogleClientSuffix, StringComparison.Ordinal)
            || !new GoogleDriveFolderApproval(profileId, "subject", publisherClientId, "folder").IsValid)
            throw new ArgumentException("Expected the configured public Google application identifier.", nameof(publisherClientId));
        _profileId = profileId;
        _publisherClientId = publisherClientId;
        _internet = internet ?? throw new ArgumentNullException(nameof(internet));
        _source = new(trustedSource ?? throw new ArgumentNullException(nameof(trustedSource)));
        _dispatch = new(transport ?? throw new ArgumentNullException(nameof(transport)));
        _reader = new(_source, internet, _dispatch, timeout: testBudget);
    }

    internal BindingReceipt? TryConnect(GoogleDriveOwnerContext owner, GoogleDriveFolderApproval reviewed, bool approved)
    {
        lock (_gate)
        {
            if (_binding is { IsCurrent: false }) ClearLocked();
            if (_disposed || _binding != null || _reading || _source.Busy || _dispatch.Busy || !approved || !owner.IsCurrent
                || owner.ProfileId != _profileId || !reviewed.IsValid || reviewed.OwnerSessionId != owner.OwnerSessionId
                || !string.Equals(reviewed.OAuthClientId, _publisherClientId, StringComparison.Ordinal))
                return null;
            CancellationToken internetEpoch = _internet.SwitchOffToken;
            if (internetEpoch.IsCancellationRequested || !_internet.GetEnabled()) return null;
            var receipt = new BindingReceipt();
            _binding = new(owner, reviewed, receipt, internetEpoch, new());
            return receipt;
        }
    }

    internal async Task<GoogleDriveFolderReadResult> ReadAsync(GoogleDriveOwnerContext owner, BindingReceipt? receipt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Binding binding;
        CancellationTokenSource linked;
        lock (_gate)
        {
            if (_disposed || _binding is not { } found || !Matches(found, owner, receipt))
                return new(GoogleDriveFolderReadStatus.GrantRequired);
            if (!found.IsCurrent)
            {
                ClearLocked();
                return new(found.InternetEpoch.IsCancellationRequested
                    ? GoogleDriveFolderReadStatus.Offline : GoogleDriveFolderReadStatus.GrantRequired);
            }
            if (_reading || _source.Busy || _dispatch.Busy) return new(GoogleDriveFolderReadStatus.Unavailable);
            binding = found;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, owner.RoleEpoch,
                found.InternetEpoch, found.Disconnected.Token);
            _reading = true;
        }
        try
        {
            var result = await _reader.ReadAsync(binding.Reviewed, linked.Token).ConfigureAwait(false);
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!binding.IsCurrent || !ReferenceEquals(_binding, binding)) return Ended(binding);
                return _internet.GetEnabled() ? result : new(GoogleDriveFolderReadStatus.Offline);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linked.IsCancellationRequested)
        {
            lock (_gate) return Ended(binding);
        }
        finally
        {
            linked.Dispose();
            lock (_gate) _reading = false;
        }
    }

    // Disconnect is local and allowed offline. It only clears the exact reviewed local binding.
    internal bool Disconnect(GoogleDriveOwnerContext owner, BindingReceipt? receipt)
    {
        lock (_gate)
        {
            if (_binding is not { } binding || !Matches(binding, owner, receipt)) return false;
            ClearLocked();
            return true;
        }
    }

    private static bool Matches(Binding binding, GoogleDriveOwnerContext owner, BindingReceipt? receipt) =>
        binding.Owner == owner && ReferenceEquals(binding.Receipt, receipt);

    private static GoogleDriveFolderReadResult Ended(Binding binding) =>
        new(binding.InternetEpoch.IsCancellationRequested ? GoogleDriveFolderReadStatus.Offline
            : GoogleDriveFolderReadStatus.GrantRequired);

    private void ClearLocked()
    {
        Binding? binding = _binding;
        _binding = null;
        if (binding != null)
        {
            var completion = binding.Disconnected.CancelAsync();
            _ = completion.ContinueWith(t =>
            {
                _ = t.Exception;
                binding.Disconnected.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ClearLocked();
        }
        _reader.Dispose();
    }

    private sealed class DispatchFence(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private int _busy;
        internal bool Busy => Volatile.Read(ref _busy) != 0;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                throw new HttpRequestException("The previous Drive request has not drained.");
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally { Volatile.Write(ref _busy, 0); }
        }
    }

    // The reader bounds the caller's wait. Keep a single slot occupied until the trusted acquisition actually ends,
    // even if its implementation ignores cancellation. No cached bearer or automatic retry.
    private sealed class AcquisitionFence(IGoogleDriveFolderGrantSource trusted) : IGoogleDriveFolderGrantSource
    {
        private int _busy;
        internal bool Busy => Volatile.Read(ref _busy) != 0;
        public async ValueTask<GoogleDriveFolderGrant?> AcquireAsync(GoogleDriveFolderApproval approval,
            CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var grant = await trusted.AcquireAsync(approval, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return grant;
            }
            finally { Volatile.Write(ref _busy, 0); }
        }
    }
}
