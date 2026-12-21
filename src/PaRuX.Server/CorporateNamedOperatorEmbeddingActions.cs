using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One fixed installed asset; no path operands, discovery, network, content read or mutation.</summary>
internal sealed class CorporateNamedOperatorEmbeddingActions(CorporateHumanSessionAuthority authority, TimeProvider clock,
    CorporateNamedOperatorAction action, Func<string, CancellationToken, string> observe)
{
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ScanDeadline = TimeSpan.FromSeconds(5);
    private readonly object _gate = new();
    private Reviewed? _pending;
    private bool _running;

    private sealed class Reviewed(string nonce, long reviewedAt, CorporateHumanSessionAuthority.SessionHandle human)
    {
        internal string Nonce { get; } = nonce;
        internal long ReviewedAt { get; } = reviewedAt;
        internal CorporateHumanSessionAuthority.SessionHandle Human { get; } = human;
    }

    internal CorporateNamedEmbeddingAssetCheck Run(HttpContext owner, CorporateNamedEmbeddingAssetRequest request)
    {
        if (request.Review is not string nonce)
        {
            var handle = authority.ReviewDesktopOperatorOperation(owner, request.Capability);
            if (handle is null) return Reply(CorporateNamedEmbeddingAssetCheck.Unavailable);
            lock (_gate)
            {
                if (_running) return Reply(CorporateNamedEmbeddingAssetCheck.Busy);
                string reviewed = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                _pending = new(reviewed, clock.GetTimestamp(), handle);
                return new(CorporateNamedEmbeddingAssetCheck.Ready, reviewed);
            }
        }

        // Authenticate the *present* human even on a wrong or expired nonce; the
        // unauthorised lane never receives probe/admission state.
        var current = authority.ReviewDesktopOperatorOperation(owner, request.Capability);
        if (current is null) return Reply(CorporateNamedEmbeddingAssetCheck.Unavailable);
        lock (_gate)
        {
            if (_running) return Reply(CorporateNamedEmbeddingAssetCheck.Busy);
            long now = clock.GetTimestamp();
            if (_pending is not { } pending || pending.Nonce != nonce || now < pending.ReviewedAt
                || clock.GetElapsedTime(pending.ReviewedAt, now) > ReviewLifetime
                || !ReferenceEquals(current, pending.Human))
                return Reply(CorporateNamedEmbeddingAssetCheck.Changed);
            _pending = null;
            _running = true;
        }

        try
        {
            // If an OS call ever stalls, admission remains closed until it
            // returns. Neither timeout nor a disconnected card starts overlap.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(owner.RequestAborted);
            budget.CancelAfter(ScanDeadline);
            var outcome = authority.RunDesktopEmbeddingAssetCheck(owner, request.Capability, current, action, observe, budget.Token);
            return !budget.IsCancellationRequested && outcome is not null ? outcome
                : Reply(CorporateNamedEmbeddingAssetCheck.Unavailable);
        }
        finally
        {
            lock (_gate) _running = false;
        }
    }

    private static CorporateNamedEmbeddingAssetCheck Reply(string state) => new(state, null);
}
