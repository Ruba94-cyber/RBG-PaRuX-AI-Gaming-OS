using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

internal enum CorporateHumanVaultOutcome { Applied, Denied, ReviewChanged, InvalidCredential, Unavailable }
internal enum CorporateHumanAuditAction { EnrollDisabled = 1, ChangeAccess, RevokeSessions, ResetCredential, RenameAccount }

/// <summary>Internal admission witness only; transport identities and user-facing account rows cannot mint it.</summary>
internal sealed class CorporateHumanCredentialWitness(string installation, string accountId, CorporateHumanRole role, long generation)
{
    internal string Installation { get; } = installation;
    internal string AccountId { get; } = accountId;
    internal CorporateHumanRole Role { get; } = role;
    internal long Generation { get; } = generation;
}

internal sealed record CorporateHumanReviewStamp(string InstallationId, long RegistryRevision);

internal sealed record CorporateHumanVaultResult(CorporateHumanVaultOutcome Outcome,
    long? Revision = null, CorporateHumanAccount? Account = null);

internal sealed record CorporateHumanOwnerAudit(long Revision, DateTimeOffset EventUtc, string Actor,
    CorporateHumanAuditAction Action, string AccountId, CorporateHumanRole Role, bool Enabled, long SessionGeneration);

internal sealed record CorporateHumanOwnerAuditPage(long ThroughRevision, long FirstRetainedRevision,
    long EarlierEventsNotRetained, IReadOnlyList<CorporateHumanOwnerAudit> Entries);

/// <summary>
/// Staged offline account administration, not a login provider or transport role store.
/// A future owner-only registration must supply an independent stable installation identity
/// and a private, already provisioned local directory. Initialization is an explicit action.
/// Protected metadata, credentials and attributable owner events are never ordinary backup state.
/// </summary>
internal sealed partial class CorporateHumanAccountVault
{
    internal const string FileName = "corporate-human-accounts.db";
    private const int MaximumProtectedText = 384 * 1024;
    private const int MaximumAuditText = 16 * 1024;
    private const int MaximumRetainedAuditEvents = 4096;
    private const int MaximumFileBytes = 32 * 1024 * 1024;
    private const string OwnerActor = "desktop-owner";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions Wire = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 5,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly string _directory;
    private readonly string _path;
    private readonly string _installationId;
    private readonly ISecretProtector _protector;
    private readonly Func<bool> _corporate;
    private readonly TimeProvider _clock;
    private readonly int _retainAuditEvents;
    private readonly PasswordHasher<CorporateHumanAccount> _credentials = new();

    private sealed record Payload(string Registry, Dictionary<string, string> Verifiers, long FirstRetainedAuditRevision);
    private sealed record State(CorporateHumanAccountRegistry Registry, Dictionary<string, string> Verifiers, long FirstRetainedAuditRevision);

    /// <summary>No directory creation, process activation, or non-Windows production fallback.</summary>
    internal static CorporateHumanAccountVault? ForWindows(string privateDirectory, string installationId) =>
        OperatingSystem.IsWindows() && CorporateMode.IsActive
            ? new(privateDirectory, installationId, new DpapiSecretProtector(), () => CorporateMode.IsActive)
            : null;

    internal CorporateHumanAccountVault(string privateDirectory, string installationId, ISecretProtector protector,
        Func<bool> corporate, TimeProvider? clock = null, int retainAuditEvents = MaximumRetainedAuditEvents)
    {
        if (!Path.IsPathFullyQualified(privateDirectory) || retainAuditEvents is < 1 or > MaximumRetainedAuditEvents
            || CorporateHumanAccountRegistry.TryCreate(installationId, 0, []) is null)
            throw new ArgumentException("Private local account vault configuration is invalid.");
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateDirectory));
        _path = Path.Combine(_directory, FileName);
        _installationId = installationId;
        _protector = protector;
        _corporate = corporate;
        _clock = clock ?? TimeProvider.System;
        _retainAuditEvents = retainAuditEvents;
    }

    private bool Authorized(HttpContext owner) => _corporate() && DesktopOwnerRouteExtensions.IsDesktopOwner(owner);

    internal CorporateHumanVaultOutcome Initialize(HttpContext owner)
    {
        if (!Authorized(owner)) return CorporateHumanVaultOutcome.Denied;
        string stage = Path.Combine(_directory, FileName + "." + Guid.NewGuid().ToString("N") + ".init");
        bool ownsStage = false;
        try
        {
            DemandPrivateDirectory();
            if (VaultFilesExist(_path)) return CorporateHumanVaultOutcome.ReviewChanged;

            // Reserve a new sibling, not the live path. Failed protection, a
            // rejected transaction, or loss of owner scope must allow a retry.
            var reservation = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) reservation.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var reserved = new FileStream(stage, reservation)) ownsStage = true;
            if (!LocalFileProtection.RestrictToCurrentUser(stage)) return CorporateHumanVaultOutcome.Unavailable;
            using (var db = OpenExisting(stage))
            using (var write = db.BeginTransaction(deferred: false))
            using (var command = db.CreateCommand())
            {
                var initial = new State(CorporateHumanAccountRegistry.TryCreate(_installationId, 0, [])!,
                    new(StringComparer.Ordinal), 1);
                command.Transaction = write;
                command.CommandText = """
                    CREATE TABLE vault (singleton INTEGER PRIMARY KEY CHECK(singleton=1), revision INTEGER NOT NULL, payload TEXT NOT NULL);
                    CREATE TABLE owner_audit (revision INTEGER PRIMARY KEY, payload TEXT NOT NULL);
                    INSERT INTO vault VALUES (1, 0, $state);
                    """;
                command.Parameters.AddWithValue("$state", ProtectState(initial));
                command.ExecuteNonQuery();
                if (!Authorized(owner)) return CorporateHumanVaultOutcome.Denied;
                write.Commit();
            }

            // Closed SQLite stage, no journal needed at the destination.
            DemandPrivateDirectory();
            if (!ObserveFile(stage) || SidecarsExist(stage)) return CorporateHumanVaultOutcome.Unavailable;
            if (VaultFilesExist(_path)) return CorporateHumanVaultOutcome.ReviewChanged;
            if (!Authorized(owner)) return CorporateHumanVaultOutcome.Denied;
            try { File.Move(stage, _path, overwrite: false); }
            catch (IOException) when (File.Exists(_path)) { return CorporateHumanVaultOutcome.ReviewChanged; }
            ownsStage = false;
            return CorporateHumanVaultOutcome.Applied;
        }
        catch (Exception ex) when (Unavailable(ex)) { return CorporateHumanVaultOutcome.Unavailable; }
        finally
        {
            if (ownsStage) RemoveOwnedStage(stage);
        }
    }

    private bool VaultFilesExist(string path) => ObserveFile(path) || SidecarsExist(path);
    private bool SidecarsExist(string path) => ObserveFile(path + "-journal")
        || ObserveFile(path + "-wal") || ObserveFile(path + "-shm");

    private void RemoveOwnedStage(string stage)
    {
        try
        {
            DemandPrivateDirectory(); // Do not clean through an observed redirect or replaced permission scope.
            foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" })
            {
                try
                {
                    string ownedPath = stage + suffix;
                    FileAttributes attributes = File.GetAttributes(ownedPath);
                    if ((attributes & (CorporatePackagePathObservation.UnavailableLocalPath | FileAttributes.Directory)) == 0)
                        File.Delete(ownedPath);
                }
                catch (Exception ex) when (Unavailable(ex)) { /* Never touch the live path on a failed cleanup. */ }
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { }
    }

    internal CorporateHumanAccountRegistry? ReadReviewedAccounts(HttpContext owner)
    {
        if (!Authorized(owner)) return null;
        try
        {
            using var db = OpenExisting();
            using var read = db.BeginTransaction(deferred: true);
            CorporateHumanAccountRegistry registry = ReadState(db, read).Registry;
            return Authorized(owner) ? registry : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static readonly CorporateHumanAccount DummyAccount = new(string.Empty, string.Empty, CorporateHumanRole.Viewer, false, 1);
    private static readonly Lazy<string> DummyVerifier = new(() =>
        new PasswordHasher<CorporateHumanAccount>().HashPassword(DummyAccount, Convert.ToHexString(RandomNumberGenerator.GetBytes(32))));

    /// <summary>Verify an enabled named account with the standard Identity hasher. Never write on authentication.</summary>
    internal CorporateHumanCredentialWitness? VerifyNamedHuman(HttpContext owner, string displayName, string password, CorporateHumanReviewStamp? shown = null)
    {
        if (!Authorized(owner) || !CorporateNamedAccountReview.IsDisplayNameSafe(displayName) || !AdmitPassword(password))
            return null;
        try
        {
            using var db = OpenExisting();
            using var read = db.BeginTransaction(deferred: true);
            State state = ReadState(db, read);
            if (shown is not null && (state.Registry.InstallationId != shown.InstallationId
                || state.Registry.Revision != shown.RegistryRevision)) return null;
            var account = state.Registry.Accounts.Values.SingleOrDefault(row => row.Enabled
                && string.Equals(row.DisplayName, displayName, StringComparison.Ordinal));
            if (!Authorized(owner)) return null;
            // Keep unknown/disabled names on the standard verification path without
            // consulting their stored verifier. This is not a timing guarantee.
            string verifier = account is null ? DummyVerifier.Value : state.Verifiers[account.Id];
            var outcome = _credentials.VerifyHashedPassword(account ?? DummyAccount, verifier, password);
            return account is not null && outcome is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded
                && Authorized(owner) ? new(_installationId, account.Id, account.Role, account.SessionGeneration) : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    /// <summary>Admission at one SQLite snapshot, not an authorization receipt for a later mutation.</summary>
    internal bool IsCurrentNamedHuman(HttpContext owner, CorporateHumanCredentialWitness identity, CorporateHumanReviewStamp? shown = null) =>
        ReadCurrentNamedHuman(owner, identity, shown) is not null;

    // The short immediate transaction protects the already-reviewed vault
    // revision against a concurrent durable write during in-memory issuance.
    // It neither changes the vault nor holds the writer slot while hashing a password.
    internal string? WithReviewedDesktopSessionIssue(HttpContext owner, CorporateHumanCredentialWitness identity,
        CorporateHumanReviewStamp shown, Func<string?> issue)
    {
        if (!Authorized(owner) || identity.Installation != _installationId || shown.InstallationId != _installationId)
            return null;
        string? published = null;
        try
        {
            using var db = OpenExisting(busyTimeoutSeconds: 1);
            using var admission = db.BeginTransaction(deferred: false);
            var registry = ReadState(db, admission).Registry;
            if (registry.Revision != shown.RegistryRevision || !registry.Accounts.TryGetValue(identity.AccountId, out var account)
                || !account.Enabled || account.Role != identity.Role || account.SessionGeneration != identity.Generation
                || !Authorized(owner))
                return null;
            // Deliberately no SQLite commit: only the caller's short,
            // process-local publication occurs under the exact snapshot.
            published = issue();
            return published;
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            // If read-only transaction teardown failed after exact in-memory
            // issuance, do not misreport a committed current handle as absent.
            return published;
        }
    }

    internal CorporateNamedHumanOwnAccess? ReadNamedOwnAccess(HttpContext owner, CorporateHumanCredentialWitness identity)
    {
        if (ReadCurrentNamedHuman(owner, identity) is not { } account
            || !CorporateNamedAccountReview.IsDisplayNameSafe(account.DisplayName)) return null;
        return new(CorporateNamedHumanOwnAccess.Confirmed, account.DisplayName,
            account.Role == CorporateHumanRole.Viewer ? CorporateNamedAccountReview.Viewer : CorporateNamedAccountReview.Operator);
    }

    private CorporateHumanAccount? ReadCurrentNamedHuman(HttpContext owner, CorporateHumanCredentialWitness identity,
        CorporateHumanReviewStamp? shown = null)
    {
        if (!Authorized(owner) || identity.Installation != _installationId) return null;
        var registry = ReadReviewedAccounts(owner);
        return registry is not null && (shown is null || registry.InstallationId == shown.InstallationId
                && registry.Revision == shown.RegistryRevision) && registry.Accounts.TryGetValue(identity.AccountId, out var account)
            && account.Enabled && account.Role == identity.Role && account.SessionGeneration == identity.Generation && Authorized(owner)
                ? account : null;
    }

    internal CorporateHumanOwnerAuditPage? ReadOwnerAudit(HttpContext owner, int limit)
    {
        if (!Authorized(owner) || limit is < 1 or > 100) return null;
        try
        {
            using var db = OpenExisting();
            using var read = db.BeginTransaction(deferred: true);
            State state = ReadState(db, read);
            var events = ReadVerifiedAuditWindow(db, read, state, limit);
            long first = state.FirstRetainedAuditRevision;
            return Authorized(owner) && events is not null
                ? new(state.Registry.Revision, first, first - 1, events.AsReadOnly()) : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal CorporateNamedOwnerHistory? ReadNamedOwnerHistory(HttpContext owner, CorporateHumanReviewStamp shown,
        CorporateNamedOwnerHistoryRequest request)
    {
        if (!Authorized(owner) || shown.InstallationId != _installationId || !request.IsValid()) return null;
        try
        {
            using var db = OpenExisting();
            using var read = db.BeginTransaction(deferred: true);
            State state = ReadState(db, read);
            if (!MatchesNamedHistoryRow(state.Registry, shown, request) || !Authorized(owner)) return null;
            var account = state.Registry.Accounts.Values.Single(row =>
                string.Equals(row.DisplayName, request.DisplayName, StringComparison.Ordinal));
            var recent = ReadVerifiedAuditWindow(db, read, state, limit: 100);
            if (recent is null || !Authorized(owner)) return null;
            var selected = recent.Where(entry => entry.AccountId == account.Id)
                .Take(CorporateNamedOwnerHistory.MaximumEvents)
                .Select(entry => new CorporateNamedOwnerEvent(new(HumanAuditLabel(entry.Action), entry.EventUtc),
                    entry.Role == CorporateHumanRole.Viewer ? CorporateNamedAccountReview.Viewer : CorporateNamedAccountReview.Operator,
                    entry.Enabled)).ToArray();
            return Authorized(owner) ? new(CorporateNamedOwnerHistory.Reviewed, request.RequestId, selected) : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal CorporateNamedOwnerActivity? ReadNamedOwnerActivity(HttpContext owner, CorporateHumanReviewStamp shown,
        CorporateNamedOwnerActivityRequest request)
    {
        if (!Authorized(owner) || shown.InstallationId != _installationId || !request.IsValid()) return null;
        try
        {
            using var db = OpenExisting();
            using var read = db.BeginTransaction(deferred: true);
            State state = ReadState(db, read);
            if (!MatchesNamedActivity(state.Registry, shown) || !Authorized(owner)) return null;
            var rows = ReadVerifiedAuditWindow(db, read, state, CorporateNamedOwnerActivity.MaximumEvents);
            if (rows is null || !Authorized(owner)) return null;
            var events = new List<CorporateNamedOwnerActivityRow>(rows.Count);
            bool limited = state.FirstRetainedAuditRevision > 1 || state.Registry.Revision > rows.Count;
            foreach (var row in rows)
            {
                if (!state.Registry.Accounts.TryGetValue(row.AccountId, out var current)
                    || !CorporateNamedAccountReview.IsDisplayNameSafe(current.DisplayName))
                {
                    limited = true;
                    continue;
                }

                events.Add(new(current.DisplayName, new(new(HumanAuditLabel(row.Action), row.EventUtc),
                    row.Role == CorporateHumanRole.Viewer ? CorporateNamedAccountReview.Viewer : CorporateNamedAccountReview.Operator,
                    row.Enabled)));
            }
            return Authorized(owner) ? new(CorporateNamedOwnerActivity.Reviewed, request.RequestId, limited, events) : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal static bool MatchesNamedActivity(CorporateHumanAccountRegistry? registry, CorporateHumanReviewStamp shown) =>
        registry is not null && registry.InstallationId == shown.InstallationId && registry.Revision == shown.RegistryRevision;

    internal static bool MatchesNamedHistoryRow(CorporateHumanAccountRegistry? registry, CorporateHumanReviewStamp shown,
        CorporateNamedOwnerHistoryRequest request) =>
        registry is not null && registry.InstallationId == shown.InstallationId && registry.Revision == shown.RegistryRevision
        && registry.Accounts.Values.Any(row => string.Equals(row.DisplayName, request.DisplayName, StringComparison.Ordinal)
            && row.Role == (request.SavedRole == CorporateNamedAccountReview.Viewer ? CorporateHumanRole.Viewer : CorporateHumanRole.Operator)
            && row.Enabled == request.SavedEnabled);

    private static string HumanAuditLabel(CorporateHumanAuditAction action) => action switch
    {
        CorporateHumanAuditAction.EnrollDisabled => CorporateNamedHumanSecurityEvent.Enrolled,
        CorporateHumanAuditAction.ChangeAccess => CorporateNamedHumanSecurityEvent.AccessChanged,
        CorporateHumanAuditAction.RevokeSessions => CorporateNamedHumanSecurityEvent.SessionsRevoked,
        CorporateHumanAuditAction.ResetCredential => CorporateNamedHumanSecurityEvent.CredentialReset,
        CorporateHumanAuditAction.RenameAccount => CorporateNamedHumanSecurityEvent.Renamed,
        _ => throw NewUnavailable()
    };

    internal CorporateNamedHumanSecurityHistory? ReadNamedOwnSecurityHistory(HttpContext owner, CorporateHumanCredentialWitness identity,
        bool includeOfflineChecks = false)
    {
        if (!Authorized(owner) || identity.Installation != _installationId || identity.Role != CorporateHumanRole.Operator)
            return null;
        try
        {
            using var db = OpenExisting();
            using var read = db.BeginTransaction(deferred: true);
            State state = ReadState(db, read);
            // Confirm the authenticated account and its current Operator generation
            // in the actual audit snapshot before opening any audit event payloads.
            if (!state.Registry.Accounts.TryGetValue(identity.AccountId, out var current)
                || !current.Enabled || current.Role != CorporateHumanRole.Operator
                || current.SessionGeneration != identity.Generation || !Authorized(owner))
                return null;

            // Inspect at most the newest 100 retained rows. Only the exact human's
            // records may leave the vault. No count, revision, or timestamp for others.
            var window = ReadVerifiedAuditWindow(db, read, state, limit: 100);
            if (window is null || !Authorized(owner)) return null;
            var observations = includeOfflineChecks ? ReadVerifiedNamedOperatorWindow(db, read) : [];
            if (observations is null || !Authorized(owner)) return null;
            var changes = window.Where(entry => entry.AccountId == identity.AccountId)
                .Select(entry => new CorporateNamedHumanSecurityEvent(HumanAuditLabel(entry.Action), entry.EventUtc)).ToArray();
            var checks = observations.Where(entry => entry.AccountId == identity.AccountId)
                .Select(entry => new CorporateNamedHumanSecurityEvent(
                    entry.Action == CorporateNamedOperatorAction.CheckMiniLm
                        ? CorporateNamedHumanSecurityEvent.OfflineMiniLmChecked
                        : CorporateNamedHumanSecurityEvent.OfflineChatStarterChecked,
                    entry.EventUtc)).ToArray();
            // The independent ledgers each keep their exact recorded order even
            // if the wall clock moved. UTC resolves only their interleaving.
            int change = 0, check = 0;
            var own = new List<CorporateNamedHumanSecurityEvent>();
            while (own.Count < CorporateNamedHumanSecurityHistory.MaximumEvents
                && (change < changes.Length || check < checks.Length))
                own.Add(check < checks.Length && (change == changes.Length || checks[check].EventUtc >= changes[change].EventUtc)
                    ? checks[check++] : changes[change++]);
            return Authorized(owner) ? new(CorporateNamedHumanSecurityHistory.Reviewed, own) : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private List<CorporateHumanOwnerAudit>? ReadVerifiedAuditWindow(SqliteConnection db, SqliteTransaction read,
        State state, int limit)
    {
        long revision = state.Registry.Revision, first = state.FirstRetainedAuditRevision;
        using var command = db.CreateCommand();
        command.Transaction = read;
        command.CommandText = """
            SELECT revision, CASE WHEN length(payload) <= $cap THEN payload END
            FROM owner_audit ORDER BY revision DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$cap", MaximumAuditText);
        using var rows = command.ExecuteReader();
        var events = new List<CorporateHumanOwnerAudit>();
        while (rows.Read())
        {
            if (rows.IsDBNull(1) || rows.GetInt64(0) != revision - events.Count) return null;
            string? plain = _protector.Unprotect(AuditPurpose(rows.GetInt64(0)), rows.GetString(1));
            if (plain is null || JsonSerializer.Deserialize<CorporateHumanOwnerAudit>(plain, Wire) is not { } entry
                || entry.Revision != rows.GetInt64(0) || entry.Actor != OwnerActor
                || !Enum.IsDefined(entry.Action) || !Enum.IsDefined(entry.Role)
                || entry.SessionGeneration < 1 || entry.EventUtc.Offset != TimeSpan.Zero) return null;
            events.Add(entry);
        }
        return events.Count == Math.Min(revision - first + 1, limit) ? events : null;
    }

    internal CorporateHumanVaultResult Enroll(HttpContext owner, CorporateHumanReviewStamp review,
        string displayName, CorporateHumanRole role, string initialPassword) =>
        Commit(owner, review, CorporateHumanAuditAction.EnrollDisabled, (state) =>
        {
            if (!AdmitPassword(initialPassword)) return Rejected(CorporateHumanVaultOutcome.InvalidCredential);
            string id = Guid.NewGuid().ToString("N");
            var next = state.Registry.EnrollDisabled(_installationId, review.RegistryRevision, id, displayName, role);
            if (next is null) return Rejected(CorporateHumanVaultOutcome.ReviewChanged);
            state.Verifiers.Add(id, _credentials.HashPassword(next.Accounts[id], initialPassword));
            return Accepted(state with { Registry = next }, id);
        });

    internal CorporateHumanVaultResult ChangeAccess(HttpContext owner, CorporateHumanReviewStamp review, string accountId,
        long generation, CorporateHumanRole role, bool enabled) =>
        Commit(owner, review, CorporateHumanAuditAction.ChangeAccess, state =>
        {
            var next = state.Registry.ChangeAccess(_installationId, review.RegistryRevision, accountId, generation, role, enabled);
            return next is null ? Rejected(CorporateHumanVaultOutcome.ReviewChanged)
                : Accepted(state with { Registry = next.Value.Registry }, accountId);
        });

    // The existing verifier remains indexed by the immutable account ID. The
    // new name does not replace a credential, role or saved enabled state.
    internal CorporateHumanVaultResult Rename(HttpContext owner, CorporateHumanReviewStamp review, string accountId,
        long generation, string newName) =>
        Commit(owner, review, CorporateHumanAuditAction.RenameAccount, state =>
        {
            var next = state.Registry.Rename(_installationId, review.RegistryRevision, accountId, generation, newName);
            return next is null ? Rejected(CorporateHumanVaultOutcome.ReviewChanged)
                : Accepted(state with { Registry = next.Value.Registry }, accountId);
        });

    internal CorporateHumanVaultResult Revoke(HttpContext owner, CorporateHumanReviewStamp review, string accountId, long generation) =>
        Commit(owner, review, CorporateHumanAuditAction.RevokeSessions,
            state => SupersedeCredentials(state, review.RegistryRevision, accountId, generation, replacement: null));

    /// <summary>Owner-mediated local recovery. Existing sessions become obsolete; it never enables a disabled account.</summary>
    internal CorporateHumanVaultResult ResetCredential(HttpContext owner, CorporateHumanReviewStamp review, string accountId,
        long generation, string replacement) =>
        Commit(owner, review, CorporateHumanAuditAction.ResetCredential, state =>
            AdmitPassword(replacement) ? SupersedeCredentials(state, review.RegistryRevision, accountId, generation, replacement)
                : Rejected(CorporateHumanVaultOutcome.InvalidCredential));

    private (State? Next, string? AccountId, CorporateHumanVaultOutcome Outcome) SupersedeCredentials(
        State state, long review, string accountId, long generation, string? replacement)
    {
        var next = state.Registry.RevokeSessions(_installationId, review, accountId, generation);
        if (next is null) return Rejected(CorporateHumanVaultOutcome.ReviewChanged);
        if (replacement is not null)
            state.Verifiers[accountId] = _credentials.HashPassword(next.Value.Registry.Accounts[accountId], replacement);
        return Accepted(state with { Registry = next.Value.Registry }, accountId);
    }

    private CorporateHumanVaultResult Commit(HttpContext owner, CorporateHumanReviewStamp review, CorporateHumanAuditAction action,
        Func<State, (State? Next, string? AccountId, CorporateHumanVaultOutcome Outcome)> change)
    {
        if (!Authorized(owner)) return new(CorporateHumanVaultOutcome.Denied);
        if (!string.Equals(review.InstallationId, _installationId, StringComparison.Ordinal))
            return new(CorporateHumanVaultOutcome.ReviewChanged);
        long reviewedRevision = review.RegistryRevision;
        try
        {
            using var db = OpenExisting();
            using var write = db.BeginTransaction(deferred: false);
            State previous = ReadState(db, write);
            if (previous.Registry.Revision != reviewedRevision) return new(CorporateHumanVaultOutcome.ReviewChanged);
            var (next, accountId, outcome) = change(previous);
            if (next is null || accountId is null) return new(outcome);
            long revision = next.Registry.Revision;
            long firstRetained = Math.Max(previous.FirstRetainedAuditRevision, revision - _retainAuditEvents + 1);
            next = next with { FirstRetainedAuditRevision = firstRetained };
            CorporateHumanAccount account = next.Registry.Accounts[accountId];
            var entry = new CorporateHumanOwnerAudit(revision, _clock.GetUtcNow().ToUniversalTime(), OwnerActor,
                action, accountId, account.Role, account.Enabled, account.SessionGeneration);
            using var command = db.CreateCommand();
            command.Transaction = write;
            command.CommandText = """
                UPDATE vault SET revision=$next, payload=$state WHERE singleton=1 AND revision=$expected;
                INSERT INTO owner_audit VALUES ($next, $audit);
                DELETE FROM owner_audit WHERE revision < $first;
                """;
            command.Parameters.AddWithValue("$expected", reviewedRevision);
            command.Parameters.AddWithValue("$next", revision);
            command.Parameters.AddWithValue("$first", firstRetained);
            command.Parameters.AddWithValue("$state", ProtectState(next));
            command.Parameters.AddWithValue("$audit", Protect(AuditPurpose(revision), JsonSerializer.Serialize(entry, Wire), MaximumAuditText));
            if (!Authorized(owner)) return new(CorporateHumanVaultOutcome.Denied);
            if (command.ExecuteNonQuery() != 2 + (firstRetained - previous.FirstRetainedAuditRevision))
                return new(CorporateHumanVaultOutcome.ReviewChanged);
            if (!Authorized(owner)) return new(CorporateHumanVaultOutcome.Denied);
            write.Commit();
            return new(CorporateHumanVaultOutcome.Applied, revision, account);
        }
        catch (Exception ex) when (Unavailable(ex)) { return new(CorporateHumanVaultOutcome.Unavailable); }
    }

    private State ReadState(SqliteConnection db, SqliteTransaction txn)
    {
        using var command = db.CreateCommand();
        command.Transaction = txn;
        command.CommandText = """
            SELECT revision, payload FROM vault
            WHERE singleton=1 AND revision >= 0 AND length(payload) BETWEEN 1 AND $cap;
            """;
        command.Parameters.AddWithValue("$cap", MaximumProtectedText);
        using var row = command.ExecuteReader();
        if (!row.Read()) throw NewUnavailable();
        string? plaintext = _protector.Unprotect(StatePurpose, row.GetString(1));
        if (plaintext is null || JsonSerializer.Deserialize<Payload>(plaintext, Wire) is not { Registry: not null, Verifiers: not null } payload
            || payload.Registry.Length > (CorporateHumanRegistryMetadataCodec.MaximumBytes + 2) / 3 * 4
            || CorporateHumanRegistryMetadataCodec.TryDecode(Convert.FromBase64String(payload.Registry), _installationId) is not { } registry
            || registry.Revision != row.GetInt64(0) || registry.Accounts.Count != payload.Verifiers.Count
            || payload.Verifiers.Any(pair => !registry.Accounts.ContainsKey(pair.Key) || pair.Value is not { Length: > 0 and <= 256 }))
            throw NewUnavailable();
        row.Close();
        // Check the retained sequence geometry only. ReadOwnerAudit opens and
        // validates each sealed event in the requested reviewed window.
        long first = payload.FirstRetainedAuditRevision;
        if (registry.Revision == 0 ? first != 1
            : first <= 0 || first > registry.Revision || registry.Revision - first >= MaximumRetainedAuditEvents)
            throw NewUnavailable();
        command.Parameters.Clear();
        command.CommandText = "SELECT COUNT(*), COALESCE(MIN(revision), 0), COALESCE(MAX(revision), 0) FROM owner_audit;";
        using var ledger = command.ExecuteReader();
        if (!ledger.Read() || ledger.GetInt64(0) != registry.Revision - first + 1
            || ledger.GetInt64(2) != registry.Revision || ledger.GetInt64(1) != (registry.Revision == 0 ? 0 : first))
            throw NewUnavailable();
        return new(registry, payload.Verifiers, first);
    }

    private string ProtectState(State state) => Protect(StatePurpose, JsonSerializer.Serialize(
        new Payload(Convert.ToBase64String(CorporateHumanRegistryMetadataCodec.Encode(state.Registry)),
            state.Verifiers, state.FirstRetainedAuditRevision), Wire),
        MaximumProtectedText);

    private string Protect(string purpose, string plaintext, int bound) =>
        _protector.Protect(purpose, plaintext) is { Length: > 0 } value && value.Length <= bound ? value : throw NewUnavailable();

    private string StatePurpose => "parux.corporate-human-accounts.v1:" + _installationId;
    private string AuditPurpose(long revision) => StatePurpose + ":audit:" + revision.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private void DemandPrivateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string? root = Path.GetPathRoot(_directory);
            if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\'
                || new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable)) throw NewUnavailable();
        }
        if (CorporatePackagePathObservation.InspectDirectoryChain(_directory) != DirectoryObservation.Ordinary
            || !IsPrivateLocalPath(_directory, directory: true)) throw NewUnavailable();
    }

    private bool ObserveFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (CorporatePackagePathObservation.UnavailableLocalPath | FileAttributes.Directory)) != 0
            || !IsPrivateLocalPath(path) || new FileInfo(path).Length > MaximumFileBytes) throw NewUnavailable();
        return true;
    }

    private SqliteConnection OpenExisting(string? stagedPath = null, int busyTimeoutSeconds = 2)
    {
        string path = stagedPath ?? _path;
        DemandPrivateDirectory();
        if (!ObserveFile(path)) throw NewUnavailable();
        foreach (string suffix in new[] { "-journal", "-wal", "-shm" }) _ = ObserveFile(path + suffix);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = busyTimeoutSeconds
        }.ToString());
        try
        {
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL;";
            setup.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    internal static bool IsPrivateLocalPath(string path, bool directory = false)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier? me = identity.User;
            if (me is null) return false;
            FileSystemSecurity acl = directory
                ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
            if (directory && !acl.AreAccessRulesProtected) return false;
            bool explicitOwnerAccess = false;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (rule.IdentityReference.Equals(me)
                    && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0
                    && (rule.FileSystemRights & FileSystemRights.ReadData) == FileSystemRights.ReadData)
                    explicitOwnerAccess = true;
                else if (rule.IdentityReference is not SecurityIdentifier sid
                    || (!sid.Equals(me) && !sid.IsWellKnown(WellKnownSidType.LocalSystemSid)))
                    return false;
            }
            // No empty/absent allow list can certify a private file.
            return explicitOwnerAccess;
        }
        const UnixFileMode shared = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(path) & shared) == 0;
    }

    private static bool AdmitPassword(string? password)
    {
        if (password is not { Length: >= 15 and <= 128 } || password.All(char.IsWhiteSpace)
            || password.Any(char.IsControl)) return false;
        try { return StrictUtf8.GetByteCount(password) <= 512; }
        catch (EncoderFallbackException) { return false; }
    }

    private static (State, string, CorporateHumanVaultOutcome) Accepted(State state, string id) =>
        (state, id, CorporateHumanVaultOutcome.Applied);
    private static (State?, string?, CorporateHumanVaultOutcome) Rejected(CorporateHumanVaultOutcome outcome) =>
        (null, null, outcome);
    private static InvalidDataException NewUnavailable() => new("The protected local account vault is unavailable.");
    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or JsonException or SqliteException or CryptographicException or NotSupportedException or FormatException;
}
