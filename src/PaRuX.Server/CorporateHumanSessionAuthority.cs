using System.Security.Cryptography;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Process-local named-human admission. A scoped desktop transport can carry an ephemeral
/// capability; neither that transport nor any existing device/browser route becomes a named-human grant.</summary>
internal sealed class CorporateHumanSessionAuthority(Func<bool> corporate,
    Func<CorporateHumanInstallationBootstrap?> bootstrap, TimeProvider? timeProvider = null)
{
    internal const int MaximumSessions = 32;
    internal const int MaximumAttemptsPerWindow = 8;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AttemptWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan VerificationBudget = TimeSpan.FromSeconds(10);
    private readonly object _gate = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<SessionHandle, Entry> _sessions = new();
    private readonly Queue<long> _attempts = new();
    private long _lastTimestamp = long.MinValue;
    private long _scope;
    private bool _verifying;

    /// <summary>A process-local object reference; an invented or another Core's handle cannot authorize anything.</summary>
    internal sealed class SessionHandle
    {
        public override string ToString() => nameof(SessionHandle);
    }

    private sealed class Entry(CorporateHumanCredentialWitness identity, long issuedAt)
    {
        internal CorporateHumanCredentialWitness Identity { get; } = identity;
        internal long IssuedAt { get; } = issuedAt;
        internal byte[]? DesktopCapabilityDigest { get; set; }
    }

    internal SessionHandle? Begin(HttpContext host, string displayName, string password,
        CorporateHumanReviewStamp? shown = null, Func<bool>? stillReviewed = null)
    {
        if (!Allowed(host) || !CorporateNamedAccountReview.IsDisplayNameSafe(displayName)
            || password is not { Length: >= 15 and <= 128 }) return null;
        long scope, startedAt;
        lock (_gate)
        {
            if (_verifying || !ObserveTime(out long now)) return null;
            RemoveExpired(now);
            while (_attempts.TryPeek(out long at) && _clock.GetElapsedTime(at, now) >= AttemptWindow) _attempts.Dequeue();
            if (_attempts.Count >= MaximumAttemptsPerWindow) return null;
            startedAt = now;
            _attempts.Enqueue(now);
            _verifying = true;
            scope = _scope;
        }
        try
        {
            var issuer = bootstrap();
            if (issuer is null) return null;
            bool Current()
            {
                if (!Allowed(host) || !issuer.SameConfiguredRoots(bootstrap()) || !Allowed(host)
                    || !(stillReviewed?.Invoke() ?? true)) return false;
                lock (_gate) return scope == _scope && ObserveTime(out long now)
                    && _clock.GetElapsedTime(startedAt, now) < VerificationBudget;
            }

            var identity = issuer.VerifyNamedHuman(host, displayName, password, Current, shown);
            if (identity is null || !issuer.IsCurrentNamedHuman(host, identity, Current, shown) || !Current()) return null;

            lock (_gate)
            {
                if (scope != _scope || host.RequestAborted.IsCancellationRequested || !ObserveTime(out long now)
                    || _clock.GetElapsedTime(startedAt, now) >= VerificationBudget) return null;
                // One live handle per exact account on this authority. Successful
                // reauthentication can replace that handle but cannot evict other people.
                foreach (var existing in _sessions.Where(pair => pair.Value.Identity.Installation == identity.Installation
                             && pair.Value.Identity.AccountId == identity.AccountId).ToArray())
                    _sessions.Remove(existing.Key);
                if (_sessions.Count >= MaximumSessions) return null;
                var handle = new SessionHandle();
                _sessions.Add(handle, new(identity, now));
                return handle;
            }
        }
        finally
        {
            lock (_gate) _verifying = false;
        }
    }

    /// <summary>Checks an exact current human grant for immediate admission only. A durable action
    /// must revalidate at its own commit boundary; no existing route trusts this as a transport role.</summary>
    internal bool MayUse(HttpContext host, SessionHandle? handle, CorporateHumanRole required) =>
        ReadAtNamedUse(host, handle, required, (issuer, identity, current) =>
            issuer.IsCurrentNamedHuman(host, identity, current) ? Admission.Instance : null) is not null;

    private sealed class Admission
    {
        internal static Admission Instance { get; } = new();
    }

    internal CorporateNamedHumanOwnAccess? ReadDesktopOwnAccess(HttpContext host, string capability) =>
        ReadAtNamedUse(host, ResolveDesktopTransport(host, capability), CorporateHumanRole.Viewer,
            (issuer, identity, current) => issuer.ReadNamedOwnAccess(host, identity, current));

    internal CorporateNamedHumanSecurityHistory? ReadDesktopOwnSecurityHistory(HttpContext host, string capability) =>
        ReadAtNamedUse(host, ResolveDesktopTransport(host, capability), CorporateHumanRole.Operator,
            (issuer, identity, current) => issuer.ReadNamedOwnSecurityHistory(host, identity, current), retireOnUnavailable: false);

    internal SessionHandle? ReviewDesktopOperatorOperation(HttpContext host, string capability) =>
        ResolveDesktopTransport(host, capability) is { } handle && MayUse(host, handle, CorporateHumanRole.Operator) ? handle : null;

    internal CorporateNamedEmbeddingAssetCheck? RunDesktopEmbeddingAssetCheck(HttpContext host, string capability,
        SessionHandle reviewed, Func<string, CancellationToken, string> observe, CancellationToken ct)
    {
        var current = ResolveDesktopTransport(host, capability);
        if (!ReferenceEquals(current, reviewed) || ct.IsCancellationRequested) return null;
        return ReadAtNamedUse(host, current, CorporateHumanRole.Operator, (issuer, identity, live) =>
            issuer.CheckNamedEmbeddingAsset(host, identity, () => !ct.IsCancellationRequested && live(), observe, ct),
            retireOnUnavailable: false);
    }

    private T? ReadAtNamedUse<T>(HttpContext host, SessionHandle? handle, CorporateHumanRole required,
        Func<CorporateHumanInstallationBootstrap, CorporateHumanCredentialWitness, Func<bool>, T?> read,
        bool retireOnUnavailable = true) where T : class
    {
        if (!Allowed(host) || handle is null || required is not (CorporateHumanRole.Viewer or CorporateHumanRole.Operator))
            return null;
        Entry entry;
        long scope;
        lock (_gate)
        {
            if (!ObserveTime(out long now)) return null;
            RemoveExpired(now);
            if (!_sessions.TryGetValue(handle, out entry!)) return null;
            if (required == CorporateHumanRole.Operator && entry.Identity.Role != CorporateHumanRole.Operator)
                return null;
            scope = _scope;
        }

        var issuer = bootstrap();
        bool Current()
        {
            if (!Allowed(host) || issuer is null || !issuer.SameConfiguredRoots(bootstrap()) || !Allowed(host)) return false;
            lock (_gate) return scope == _scope && ObserveTime(out long now) && IsLive(entry, now)
                && _sessions.TryGetValue(handle, out var latest) && ReferenceEquals(latest, entry);
        }
        if (issuer is not null && read(issuer, entry.Identity, Current) is { } result && Current()) return result;
        // A corrupt audit projection must not itself end or alter a human
        // session; any later action still checks the exact durable witness.
        if (retireOnUnavailable)
            lock (_gate) _sessions.Remove(handle);
        return null;
    }

    internal void End(HttpContext host, SessionHandle? handle)
    {
        if (!Allowed(host) || handle is null) return;
        lock (_gate) _sessions.Remove(handle);
    }

    internal string? BeginDesktopTransport(HttpContext host, string displayName, string password, CorporateHumanReviewStamp shown,
        Func<bool> stillReviewed)
    {
        if (Begin(host, displayName, password, shown, stillReviewed) is not { } handle) return null;
        if (!MayUse(host, handle, CorporateHumanRole.Viewer) || !stillReviewed())
        {
            lock (_gate) _sessions.Remove(handle);
            return null;
        }
        Span<byte> capability = stackalloc byte[32];
        bool issued = false;
        try
        {
            RandomNumberGenerator.Fill(capability);
            lock (_gate)
            {
                if (host.RequestAborted.IsCancellationRequested || !ObserveTime(out long now)
                    || !_sessions.TryGetValue(handle, out var entry) || !IsLive(entry, now)
                    || entry.DesktopCapabilityDigest is not null)
                    return null;
                entry.DesktopCapabilityDigest = SHA256.HashData(capability);
                issued = true;
                return Convert.ToHexString(capability);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(capability);
            if (!issued)
                lock (_gate) _sessions.Remove(handle);
        }
    }

    internal bool IsDesktopTransportActive(HttpContext host, string capability) =>
        ResolveDesktopTransport(host, capability) is { } handle && MayUse(host, handle, CorporateHumanRole.Viewer);

    internal void EndDesktopTransport(HttpContext host, string capability)
    {
        // Remove the exact presently resolved handle (not an account name or
        // latest handle); a delayed sign-out cannot touch its successor.
        if (ResolveDesktopTransport(host, capability) is { } handle) End(host, handle);
    }

    private SessionHandle? ResolveDesktopTransport(HttpContext host, string capability)
    {
        if (!Allowed(host) || !CorporateNamedHumanSignIn.IsCapability(capability)) return null;
        Span<byte> raw = stackalloc byte[32];
        Span<byte> digest = stackalloc byte[32];
        try
        {
            if (Convert.FromHexString(capability, raw, out _, out int bytes) != System.Buffers.OperationStatus.Done || bytes != raw.Length)
                return null;
            SHA256.HashData(raw, digest);
            lock (_gate)
            {
                if (!ObserveTime(out long now)) return null;
                RemoveExpired(now);
                SessionHandle? match = null;
                foreach (var (handle, entry) in _sessions)
                    if (entry.DesktopCapabilityDigest is { } pin && CryptographicOperations.FixedTimeEquals(pin, digest))
                        match = handle;
                return match;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    internal bool ObserveOwnerTransportScope(HttpContext host) => Allowed(host);

    private bool Allowed(HttpContext host)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(host)) return false;
        if (corporate()) return !host.RequestAborted.IsCancellationRequested;
        lock (_gate)
        {
            _sessions.Clear();
            _scope++;
        }
        return false;
    }

    private bool ObserveTime(out long now)
    {
        now = _clock.GetTimestamp();
        if (now >= _lastTimestamp)
        {
            _lastTimestamp = now;
            return true;
        }
        _sessions.Clear();
        _scope++;
        return false; // Neither open a new attempt window nor revive sessions on clock regression.
    }

    private bool IsLive(Entry session, long now) => _clock.GetElapsedTime(session.IssuedAt, now) < SessionLifetime;

    private void RemoveExpired(long now)
    {
        foreach (var item in _sessions.Where(pair => !IsLive(pair.Value, now)).ToArray())
            _sessions.Remove(item.Key);
    }
}
