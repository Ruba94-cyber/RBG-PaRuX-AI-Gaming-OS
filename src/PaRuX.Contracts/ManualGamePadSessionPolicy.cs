namespace PaRuX.Contracts;

/// <summary>Admission for an automatic per-game mapping change, never consent to arm forwarding.</summary>
public static class ManualGamePadSessionPolicy
{
    public static bool CanSwitchForManualLaunch(string? entryKind, bool usingAlternateEmulator,
        ManualGameLaunchResult? launch) =>
        !usingAlternateEmulator &&
        string.Equals(entryKind, ManualEntryKinds.Game, StringComparison.OrdinalIgnoreCase) &&
        launch is { Launched: true, StartState: GameStartStates.Verified, AutomaticReturnOnExit: true };
}

/// <summary>The identity of a verified game from a single authenticated Core lifetime.
/// Version orders controller receipts; it is not permission to control a Gaming workload.</summary>
public sealed record ManualGamePadSessionIdentity(Guid CoreEpoch, long Version, string GameId);

public sealed record ManualGamePadSessionReceipt(ManualGamePadSessionIdentity Identity, string TitleKey);

public sealed record ManualGamePadSessionStatus(ManualGamePadSessionIdentity Identity, string State);

public static class ManualGamePadSessionStates
{
    public const string Active = "active";
    public const string Ended = "ended";
    public const string Unknown = "unknown";
}

/// <summary>
/// Ordering guard for the desktop stop bridge. Feed only trusted ownership observations from
/// the authenticated Core connection, and replace this fence explicitly when that Core lifetime
/// changes. It does not read device/process state, start forwarding, or guess that a game stopped.
/// </summary>
public sealed class ManualGamePadSessionFence
{
    private readonly Guid _coreEpoch;
    private long _latestObservedVersion;
    public ManualGamePadSessionIdentity? Active { get; private set; }

    public ManualGamePadSessionFence(Guid coreEpoch)
    {
        if (coreEpoch == Guid.Empty) throw new ArgumentException("The Core lifetime identity is required.", nameof(coreEpoch));
        _coreEpoch = coreEpoch;
    }

    /// <summary>Called serially by the owning dispatcher. True is an exact newer session admission.</summary>
    public bool TryStart(ManualGamePadSessionIdentity? session)
    {
        if (!Accepts(session) || session!.Version <= _latestObservedVersion) return false;
        _latestObservedVersion = session.Version;
        Active = session;
        return true;
    }

    /// <summary>
    /// True only when this exact active session ended and the caller should restore the owner's
    /// default mapping. An explicit trusted stop seen before its start also fences that delayed start,
    /// but cannot unset an unrelated active mapping.
    /// </summary>
    public bool TryStop(ManualGamePadSessionIdentity? session)
    {
        if (!Accepts(session)) return false;
        _latestObservedVersion = Math.Max(_latestObservedVersion, session!.Version);
        if (Active != session) return false;
        Active = null;
        return true;
    }

    private bool Accepts(ManualGamePadSessionIdentity? session) =>
        session is { Version: > 0, GameId.Length: 32 } && session.CoreEpoch == _coreEpoch &&
        Guid.TryParseExact(session.GameId, "N", out var game) && game != Guid.Empty;
}
