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

    private sealed record VerifiedAdmission(CorporateHumanInstallationBootstrap Issuer, CorporateHumanCredentialWitness Identity,
        long Scope, long StartedAt, Func<bool> Current, IReadOnlyDictionary<SessionHandle, Entry>? Incumbents);

    internal SessionHandle? Begin(HttpContext host, string displayName, string password,
        CorporateHumanReviewStamp? shown = null, Func<bool>? stillReviewed = null) =>
        BeginVerified(host, displayName, password, shown, stillReviewed, captureIncumbents: false,
            admission => Publish(host, admission, desktopDigest: null));

    private T? BeginVerified<T>(HttpContext host, string displayName, string password,
        CorporateHumanReviewStamp? shown, Func<bool>? stillReviewed, bool captureIncumbents,
        Func<VerifiedAdmission, T?> publish) where T : class
    {
        if (!Allowed(host) || !CorporateNamedAccountReview.IsDisplayNameSafe(displayName)
            || password is not { Length: >= 15 and <= 128 }) return null;
        long scope, startedAt;
        Dictionary<SessionHandle, Entry>? incumbents;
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
            incumbents = captureIncumbents ? new(_sessions) : null;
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

            // Desktop stays provisional and non-addressable until its exact
            // reviewed local transport and durable vault revision permit issuance.
            return publish(new(issuer, identity, scope, startedAt, Current, incumbents));
        }
        finally
        {
            lock (_gate) _verifying = false;
        }
    }

    private SessionHandle? Publish(HttpContext host, VerifiedAdmission admission, byte[]? desktopDigest)
    {
        lock (_gate)
        {
            if (admission.Scope != _scope || host.RequestAborted.IsCancellationRequested || !ObserveTime(out long now)
                || _clock.GetElapsedTime(admission.StartedAt, now) >= VerificationBudget) return null;

            var exact = _sessions.Where(pair => SameAccount(pair.Value.Identity, admission.Identity)).ToArray();
            if (admission.Incumbents is { } before)
            {
                // In particular, a logout of the exact former handle must
                // win over a reauthentication begun before that logout.
                var reviewed = before.Where(pair => SameAccount(pair.Value.Identity, admission.Identity)).ToArray();
                if (exact.Length != reviewed.Length || exact.Any(pair =>
                    !before.TryGetValue(pair.Key, out var previous) || !ReferenceEquals(pair.Value, previous)))
                    return null;
            }
            if (_sessions.Count - exact.Length >= MaximumSessions) return null;

            // Create the complete replacement first. Never make an
            // intermediate, not-yet-issued session the current account handle.
            var handle = new SessionHandle();
            var entry = new Entry(admission.Identity, now) { DesktopCapabilityDigest = desktopDigest };
            _sessions.Add(handle, entry);
            foreach (var existing in exact) _sessions.Remove(existing.Key);
            return handle;
        }
    }

    private static bool SameAccount(CorporateHumanCredentialWitness left, CorporateHumanCredentialWitness right) =>
        left.Installation == right.Installation && left.AccountId == right.AccountId;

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

    internal CorporateNamedHumanSecurityHistory? ReadDesktopOwnSecurityHistory(HttpContext host, string capability, bool includeOfflineChecks = false) =>
        ReadAtNamedUse(host, ResolveDesktopTransport(host, capability), CorporateHumanRole.Operator,
            (issuer, identity, current) => issuer.ReadNamedOwnSecurityHistory(host, identity, current, includeOfflineChecks), retireOnUnavailable: false);

    internal SessionHandle? ReviewDesktopOperatorOperation(HttpContext host, string capability) =>
        ResolveDesktopTransport(host, capability) is { } handle && MayUse(host, handle, CorporateHumanRole.Operator) ? handle : null;

    internal CorporateNamedEmbeddingAssetCheck? RunDesktopEmbeddingAssetCheck(HttpContext host, string capability,
        SessionHandle reviewed, CorporateNamedOperatorAction action, Func<string, CancellationToken, string> observe, CancellationToken ct)
    {
        var current = ResolveDesktopTransport(host, capability);
        if (!ReferenceEquals(current, reviewed) || ct.IsCancellationRequested) return null;
        return ReadAtNamedUseWithCommit(host, current, CorporateHumanRole.Operator, (issuer, identity, live, commit) =>
            issuer.CheckNamedEmbeddingAsset(host, identity, () => !ct.IsCancellationRequested && live(),
                commit, action, observe, ct),
            retireOnUnavailable: false);
    }

    private T? ReadAtNamedUse<T>(HttpContext host, SessionHandle? handle, CorporateHumanRole required,
        Func<CorporateHumanInstallationBootstrap, CorporateHumanCredentialWitness, Func<bool>, T?> read,
        bool retireOnUnavailable = true) where T : class =>
        ReadAtNamedUseWithCommit(host, handle, required, (issuer, identity, current, _) => read(issuer, identity, current),
            retireOnUnavailable);

    private T? ReadAtNamedUseWithCommit<T>(HttpContext host, SessionHandle? handle, CorporateHumanRole required,
        Func<CorporateHumanInstallationBootstrap, CorporateHumanCredentialWitness, Func<bool>, Func<Action, bool>, T?> read,
        bool retireOnUnavailable) where T : class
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
            lock (_gate) return HasExactSession();
        }
        bool HasExactSession() => scope == _scope && ObserveTime(out long now) && IsLive(entry, now)
            && _sessions.TryGetValue(handle, out var latest) && ReferenceEquals(latest, entry);

        bool CommitWhileCurrent(Action commit)
        {
            if (!Current()) return false;
            // Keep the lock order vault -> session, as with reviewed sign-in
            // issuance. No filesystem probe or request callback under this gate.
            lock (_gate)
            {
                if (host.RequestAborted.IsCancellationRequested || !HasExactSession()) return false;
                commit();
                return true;
            }
        }
        if (issuer is not null && read(issuer, entry.Identity, Current, CommitWhileCurrent) is { } result && Current()) return result;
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
        Func<bool> stillReviewed, Func<Func<string?>, string?>? whileReviewed = null) =>
        BeginVerified(host, displayName, password, shown, stillReviewed, captureIncumbents: true, admission =>
        {
            string? CommitReviewed() => admission.Issuer.WithReviewedDesktopSessionIssue(host, admission.Identity,
                shown, admission.Current, () => IssueDesktopCapability(host, admission));
            return whileReviewed is null ? CommitReviewed() : whileReviewed(CommitReviewed);
        });

    private string? IssueDesktopCapability(HttpContext host, VerifiedAdmission admission)
    {
        if (!admission.Current()) return null;
        Span<byte> capability = stackalloc byte[32];
        byte[]? digest = null;
        bool issued = false;
        try
        {
            RandomNumberGenerator.Fill(capability);
            digest = SHA256.HashData(capability);
            string encoded = Convert.ToHexString(capability);
            if (!admission.Current() || Publish(host, admission, digest) is null) return null;
            issued = true;
            return encoded;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(capability);
            if (!issued && digest is not null) CryptographicOperations.ZeroMemory(digest);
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
