namespace PaRuX.Server.Connectors;

/// <summary>
/// Internal composition for one authenticated local owner/profile session. Never use as a global service.
/// No route, provider registration,
/// credential persistence, or browser workflow. A local opt-in admits prompts, not reads;
/// the grant coordinator still requires both exact per-account decisions.
/// </summary>
internal sealed class MicrosoftInboxConnector : IDisposable
{
    private readonly MicrosoftInboxGrantCoordinator _coordinator;
    private readonly Guid _ownerSessionId;
    private readonly Guid _publicClientId;
    private readonly bool _ownerOptedIn;
    private readonly TimeProvider _clock;
    private readonly Func<HttpMessageHandler> _transport;

    internal MicrosoftInboxConnector(IMicrosoftInboxTrustedAcquirer acquirer, InternetSettingsService internet,
        Guid ownerSessionId, Guid publicClientId, bool ownerOptedIn = false, TimeProvider? clock = null,
        Func<HttpMessageHandler>? testTransport = null)
    {
        if (ownerSessionId == Guid.Empty)
            throw new ArgumentException("A verified local owner session is required.", nameof(ownerSessionId));
        _ownerSessionId = ownerSessionId;
        _publicClientId = publicClientId;
        _ownerOptedIn = ownerOptedIn;
        _clock = clock ?? TimeProvider.System;
        _transport = testTransport ?? (() => MicrosoftGraphInboxReader.CreateGlobalTransport());
        _coordinator = new(acquirer, internet, _clock);
    }

    private bool Admits(MicrosoftInboxAccount selected) => _ownerOptedIn && _publicClientId != Guid.Empty
        && selected.OwnerSessionId == _ownerSessionId && selected.ClientId == _publicClientId && selected.IsValid;

    internal MicrosoftInboxAcquisitionPrompt? TryCreateAcquisitionPrompt(MicrosoftInboxAccount selected) =>
        Admits(selected) ? _coordinator.TryCreateAcquisitionPrompt(selected) : null;

    internal Task<Guid?> PrepareAsync(MicrosoftInboxAccount selected, Guid intentId, bool approved,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Admits(selected) ? _coordinator.PrepareAsync(selected, intentId, approved, ct) : Task.FromResult<Guid?>(null);
    }

    internal bool TryDecide(MicrosoftInboxAccount selected, Guid decisionId, bool approved) =>
        Admits(selected) && _coordinator.TryDecide(selected, decisionId, approved);

    internal Task<GraphInboxReadResult?> ReadAsync(MicrosoftInboxAccount selected, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Admits(selected) ? _coordinator.ReadAsync(selected, async (source, token) =>
        {
            token.ThrowIfCancellationRequested();
            using var reader = new MicrosoftGraphInboxReader(source, _transport(), _clock);
            return await reader.ReadAsync(selected.ReaderBinding, token).ConfigureAwait(false);
        }, ct) : Task.FromResult<GraphInboxReadResult?>(null);
    }

    internal bool TryCancelAcquisition(MicrosoftInboxAccount selected, Guid intentId) =>
        Admits(selected) && _coordinator.TryCancelAcquisition(selected, intentId);

    internal bool Disconnect(Guid ownerSessionId) =>
        ownerSessionId == _ownerSessionId && _coordinator.Disconnect(ownerSessionId);

    public void Dispose() => _coordinator.Dispose();
}
