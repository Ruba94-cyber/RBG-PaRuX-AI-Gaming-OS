using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Staged in-process named-human admission. No HTTP, dependency registration, startup hook,
/// settings, persistence, token serialization, or grant to a desktop/paired/browser principal.</summary>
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
    }

    internal SessionHandle? Begin(HttpContext host, string displayName, string password)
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
                if (!Allowed(host) || !issuer.SameConfiguredRoots(bootstrap()) || !Allowed(host)) return false;
                lock (_gate) return scope == _scope && ObserveTime(out long now)
                    && _clock.GetElapsedTime(startedAt, now) < VerificationBudget;
            }

            var identity = issuer.VerifyNamedHuman(host, displayName, password, Current);
            if (identity is null || !issuer.IsCurrentNamedHuman(host, identity, Current) || !Current()) return null;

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
    internal bool MayUse(HttpContext host, SessionHandle? handle, CorporateHumanRole required)
    {
        if (!Allowed(host) || handle is null || required is not (CorporateHumanRole.Viewer or CorporateHumanRole.Operator))
            return false;
        Entry entry;
        long scope;
        lock (_gate)
        {
            if (!ObserveTime(out long now)) return false;
            RemoveExpired(now);
            if (!_sessions.TryGetValue(handle, out entry!)) return false;
            if (required == CorporateHumanRole.Operator && entry.Identity.Role != CorporateHumanRole.Operator)
                return false;
            scope = _scope;
        }

        var issuer = bootstrap();
        bool Current()
        {
            if (!Allowed(host) || issuer is null || !issuer.SameConfiguredRoots(bootstrap()) || !Allowed(host)) return false;
            lock (_gate) return scope == _scope && ObserveTime(out long now) && IsLive(entry, now)
                && _sessions.TryGetValue(handle, out var latest) && ReferenceEquals(latest, entry);
        }
        if (issuer is not null && issuer.IsCurrentNamedHuman(host, entry.Identity, Current) && Current()) return true;
        lock (_gate) _sessions.Remove(handle);
        return false;
    }

    internal void End(HttpContext host, SessionHandle? handle)
    {
        if (!Allowed(host) || handle is null) return;
        lock (_gate) _sessions.Remove(handle);
    }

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
