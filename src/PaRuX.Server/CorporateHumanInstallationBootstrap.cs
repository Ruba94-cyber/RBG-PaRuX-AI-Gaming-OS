using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;

namespace PaRuX.Server;

internal enum CorporateHumanInstallationState { Denied, Unconfigured, BootstrapReady, ReviewedAccounts, ProtectedLocationRequired, IdentityOrLocationUnconfirmed, Unavailable }
internal enum CorporateHumanSetupOutcome { Published, Denied, ReviewChanged, Unavailable }

internal sealed record CorporateHumanInstallationStatus(CorporateHumanInstallationState State,
    CorporateHumanAccountRegistry? Accounts = null);

/// <summary>Staged owner-only trust root for a local Windows Corporate installation. This
/// can prepare an empty vault, but never enables account authority or migrates a moved folder.</summary>
internal sealed class CorporateHumanInstallationBootstrap
{
    internal const string LocalFolder = "corporate-humans";
    internal const string AnchorFile = "corporate-human-installation.v1";
    internal const string SetupLockFile = "corporate-human-installation.lock";
    internal const string VaultFolder = "vault";
    private const int MaximumAnchorBytes = 8192;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(5);

    private readonly string _package;
    private readonly string _server;
    private readonly string _root;
    private readonly ISecretProtector _protector;
    private readonly Func<bool> _corporate;
    private readonly Func<string?> _readOwner;
    private readonly TimeProvider _clock;

    internal sealed class SetupReview
    {
        private int _consumed;
        internal SetupReview(CorporateHumanInstallationBootstrap issuer, string owner,
            DateTime packageCreatedUtc, DateTime serverCreatedUtc, long reviewedAt) =>
            (Issuer, Owner, PackageCreatedUtc, ServerCreatedUtc, ReviewedAt) =
                (issuer, owner, packageCreatedUtc, serverCreatedUtc, reviewedAt);
        internal CorporateHumanInstallationBootstrap Issuer { get; }
        internal string Owner { get; }
        internal DateTime PackageCreatedUtc { get; }
        internal DateTime ServerCreatedUtc { get; }
        internal long ReviewedAt { get; }
        internal bool TakeOnce() => Interlocked.Exchange(ref _consumed, 1) == 0;
    }

    /// <summary>Only the current Windows process can choose its configured local roots.
    /// No request or settings field can supply alternate paths or a user identity.</summary>
    internal static CorporateHumanInstallationBootstrap? ForCurrentWindowsInstallation()
    {
        if (!OperatingSystem.IsWindows() || !CorporateMode.IsActive) return null;
        try
        {
            if (PaRuXDataRoot.ReadResolvedPath() is not string configuredData) return null;
            string server = Path.Combine(configuredData, "server");
            if (FindStablePackageParent(AppContext.BaseDirectory, server) is not string package) return null;
            return new(package, server, new DpapiSecretProtector(), () => CorporateMode.IsActive, ReadCurrentWindowsOwner);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal static string? FindStablePackageParent(string runningBinaryDirectory, string configuredServerDirectory)
    {
        // The product's read-only Corporate marker resolver identifies its
        // actual persistent PaRuXData. Bind its owning directory, never
        // the binary folder (which may change on a package update).
        string? data = PaRuXDataRoot.FindCorporatePortableDataRoot(runningBinaryDirectory);
        string? package = data is null ? null : Path.GetDirectoryName(data);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return package is not null && string.Equals(Normalize(Path.Combine(data!, "server")),
            Normalize(configuredServerDirectory), comparison) ? package : null;
    }

    internal static bool IsMachineLocalBackupMember(string name) =>
        string.Equals(name, AnchorFile, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, SetupLockFile, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, CorporateHumanAccountVault.FileName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, CorporateHumanAccountVault.FileName + "-wal", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, CorporateHumanAccountVault.FileName + "-shm", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, CorporateHumanAccountVault.FileName + "-journal", StringComparison.OrdinalIgnoreCase);

    internal static void RequirePortableBackupMember(string name)
    {
        if (IsMachineLocalBackupMember(name))
            throw new InvalidDataException("Corporate local account identity and credentials are not portable backup entries.");
    }

    internal CorporateHumanInstallationBootstrap(string packageDirectory, string serverDirectory,
        ISecretProtector protector, Func<bool> corporate, Func<string?> readOwner, TimeProvider? clock = null)
    {
        _package = Normalize(packageDirectory);
        _server = Normalize(serverDirectory);
        _root = Path.Combine(_server, LocalFolder);
        _protector = protector;
        _corporate = corporate;
        _readOwner = readOwner;
        _clock = clock ?? TimeProvider.System;
    }

    internal SetupReview? ReviewSetup(HttpContext owner)
    {
        try
        {
            string? identity = AuthorizedOwner(owner);
            if (identity is null || !TryObserveRoots(out DateTime package, out DateTime server)
                || ObserveDirectory(_root, requiredPrivate: true) != DirectoryObservation.Missing) return null;
            return new(this, identity, package, server, _clock.GetTimestamp());
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal CorporateHumanSetupOutcome PublishReviewedSetup(HttpContext owner, SetupReview review,
        Func<bool>? stillConfigured = null)
    {
        FileStream? latch = null;
        string? ownedStage = null;
        try
        {
            if (AuthorizedOwner(owner) is null) return CorporateHumanSetupOutcome.Denied;
            if (!ReferenceEquals(review.Issuer, this) || !review.TakeOnce() || !(stillConfigured?.Invoke() ?? true) || !MatchesReview(owner, review))
                return CorporateHumanSetupOutcome.ReviewChanged;

            // The lock is created only on an explicit confirmed publication. The
            // file can remain after a crash; the handle, not the file, owns admission.
            string lockPath = Path.Combine(_server, SetupLockFile);
            latch = OpenSetupLatch(lockPath);
            if (!ObserveFile(lockPath) || !(stillConfigured?.Invoke() ?? true) || !MatchesReview(owner, review)
                || ObserveDirectory(_root, requiredPrivate: true) != DirectoryObservation.Missing)
                return CorporateHumanSetupOutcome.ReviewChanged;

            string stage = Path.Combine(_server, LocalFolder + ".init-" + Guid.NewGuid().ToString("N"));
            if (ObserveDirectory(stage, requiredPrivate: false) != DirectoryObservation.Missing)
                return CorporateHumanSetupOutcome.Unavailable;
            Directory.CreateDirectory(stage);
            ownedStage = stage;
            RestrictNewDirectory(stage);
            string vault = Path.Combine(stage, VaultFolder);
            Directory.CreateDirectory(vault);
            RestrictNewDirectory(vault);
            string id = Guid.NewGuid().ToString("N");
            // DPAPI purpose includes the final binding, not the temporary name.
            string blob = _protector.Protect(Purpose(review.Owner), id);
            byte[] bytes = StrictUtf8.GetBytes(blob);
            if (bytes.Length is 0 or > MaximumAnchorBytes) return CorporateHumanSetupOutcome.Unavailable;
            string stagedAnchor = Path.Combine(stage, AnchorFile);
            var anchorOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) anchorOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(stagedAnchor, anchorOptions))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            if (!LocalFileProtection.RestrictToCurrentUser(stagedAnchor) || !ObserveFile(stagedAnchor)
                || ReadAnchor(stage, review.Owner) != id || ObserveDirectory(vault, requiredPrivate: true) != DirectoryObservation.Ordinary)
                return CorporateHumanSetupOutcome.Unavailable;

            if (!(stillConfigured?.Invoke() ?? true) || !MatchesReview(owner, review)
                || ObserveDirectory(_root, requiredPrivate: true) != DirectoryObservation.Missing)
                return CorporateHumanSetupOutcome.ReviewChanged;
            Directory.Move(stage, _root);
            ownedStage = null;
            return CorporateHumanSetupOutcome.Published;
        }
        catch (Exception ex) when (Unavailable(ex)) { return CorporateHumanSetupOutcome.Unavailable; }
        finally
        {
            if (ownedStage is not null) RemoveOwnedStage(ownedStage);
            latch?.Dispose();
        }
    }

    internal bool SameConfiguredRoots(CorporateHumanInstallationBootstrap? other)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return other is not null && string.Equals(_package, other._package, comparison)
            && string.Equals(_server, other._server, comparison);
    }

    internal sealed record VaultSetupReview(CorporateHumanInstallationBootstrap Issuer, string Owner, string Installation,
        DateTime PackageCreated, DateTime ServerCreated, DateTime RootCreated, DateTime VaultCreated, long ReviewedAt)
    {
        private int _consumed;
        internal bool TakeOnce() => Interlocked.Exchange(ref _consumed, 1) == 0;
    }

    internal VaultSetupReview? ReviewEmptyVaultSetup(HttpContext owner)
    {
        try
        {
            string? identity = AuthorizedOwner(owner);
            if (identity is null || !TryObserveRoots(out var package, out var server)
                || ObserveDirectory(_root, requiredPrivate: true) != DirectoryObservation.Ordinary
                || ReadAnchor(_root, identity) is not string installation) return null;
            string vault = Path.Combine(_root, VaultFolder);
            if (ObserveDirectory(vault, requiredPrivate: true) != DirectoryObservation.Ordinary) return null;
            string path = Path.Combine(vault, CorporateHumanAccountVault.FileName);
            if (ObserveFile(path) || ObserveFile(path + "-journal") || ObserveFile(path + "-wal") || ObserveFile(path + "-shm"))
                return null;
            return new(this, identity, installation, package, server,
                WindowsCreation(_root), WindowsCreation(vault), _clock.GetTimestamp());
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal CorporateHumanSetupOutcome InitializeReviewedEmptyVault(HttpContext owner, VaultSetupReview review,
        Func<bool>? stillConfigured = null)
    {
        try
        {
            if (AuthorizedOwner(owner) is null) return CorporateHumanSetupOutcome.Denied;
            if (!ReferenceEquals(review.Issuer, this) || !review.TakeOnce()) return CorporateHumanSetupOutcome.ReviewChanged;
            string vault = Path.Combine(_root, VaultFolder);
            bool Matches()
            {
                long now = _clock.GetTimestamp();
                return now >= review.ReviewedAt && _clock.GetElapsedTime(review.ReviewedAt, now) <= ReviewLifetime
                    && (stillConfigured?.Invoke() ?? true) && AuthorizedOwner(owner) == review.Owner
                    && TryObserveRoots(out var package, out var server)
                    && package == review.PackageCreated && server == review.ServerCreated
                    && ObserveDirectory(_root, requiredPrivate: true) == DirectoryObservation.Ordinary
                    && WindowsCreation(_root) == review.RootCreated && ReadAnchor(_root, review.Owner) == review.Installation
                    && ObserveDirectory(vault, requiredPrivate: true) == DirectoryObservation.Ordinary
                    && WindowsCreation(vault) == review.VaultCreated;
            }
            if (!Matches()) return CorporateHumanSetupOutcome.ReviewChanged;
            var scoped = new CorporateHumanAccountVault(vault, review.Installation, _protector, Matches, _clock);
            return scoped.Initialize(owner) switch
            {
                CorporateHumanVaultOutcome.Applied => CorporateHumanSetupOutcome.Published,
                CorporateHumanVaultOutcome.ReviewChanged or CorporateHumanVaultOutcome.Denied => CorporateHumanSetupOutcome.ReviewChanged,
                _ => CorporateHumanSetupOutcome.Unavailable
            };
        }
        catch (Exception ex) when (Unavailable(ex)) { return CorporateHumanSetupOutcome.Unavailable; }
    }

    internal sealed class EnrollmentReview(CorporateHumanInstallationBootstrap issuer, CorporateHumanReviewStamp stamp,
        string displayName, CorporateHumanRole role, Func<HttpContext, bool> matches)
    {
        private int _consumed;
        internal CorporateHumanInstallationBootstrap Issuer { get; } = issuer;
        internal CorporateHumanReviewStamp Stamp { get; } = stamp;
        internal string DisplayName { get; } = displayName;
        internal CorporateHumanRole Role { get; } = role;
        internal Func<HttpContext, bool> Binding => matches;
        internal bool Matches(HttpContext owner) => matches(owner);
        internal bool TakeOnce() => Interlocked.Exchange(ref _consumed, 1) == 0;
    }

    private sealed record RegistryObservation(CorporateHumanAccountRegistry Registry, Func<HttpContext, bool> Matches);

    private sealed record BoundNamedVault(CorporateHumanAccountVault Vault, Func<HttpContext, bool> Matches);

    private BoundNamedVault? BindNamedVault(HttpContext owner, Func<bool>? stillConfigured = null)
    {
        string? identity = AuthorizedOwner(owner);
        if (identity is null || !TryObserveRoots(out var package, out var server)
            || ObserveDirectory(_root, requiredPrivate: true) != DirectoryObservation.Ordinary
            || ReadAnchor(_root, identity) is not string installation) return null;
        string vault = Path.Combine(_root, VaultFolder);
        string database = Path.Combine(vault, CorporateHumanAccountVault.FileName);
        if (ObserveDirectory(vault, requiredPrivate: true) != DirectoryObservation.Ordinary || !ObserveFile(database))
            return null;
        DateTime rootCreation = WindowsCreation(_root), vaultCreation = WindowsCreation(vault),
            databaseCreation = OperatingSystem.IsWindows() ? File.GetCreationTimeUtc(database) : default;
        long reviewedAt = _clock.GetTimestamp();
        bool Matches(HttpContext current)
        {
            long now = _clock.GetTimestamp();
            return now >= reviewedAt && _clock.GetElapsedTime(reviewedAt, now) <= ReviewLifetime
                && (stillConfigured?.Invoke() ?? true) && AuthorizedOwner(current) == identity
                && TryObserveRoots(out var currentPackage, out var currentServer)
                && package == currentPackage && server == currentServer
                && ObserveDirectory(_root, requiredPrivate: true) == DirectoryObservation.Ordinary
                && WindowsCreation(_root) == rootCreation && ReadAnchor(_root, identity) == installation
                && ObserveDirectory(vault, requiredPrivate: true) == DirectoryObservation.Ordinary
                && WindowsCreation(vault) == vaultCreation && ObserveFile(database)
                && (!OperatingSystem.IsWindows() || File.GetCreationTimeUtc(database) == databaseCreation);
        }
        // Keep the reusable installation witness independent of the originating HTTP
        // request; only the immediate vault gate captures the request context.
        static Func<bool> DuringRequest(Func<HttpContext, bool> matches, HttpContext request) => () => matches(request);
        return new(new CorporateHumanAccountVault(vault, installation, _protector, DuringRequest(Matches, owner), _clock), Matches);
    }

    private RegistryObservation? ObserveNamedRegistry(HttpContext owner)
    {
        if (BindNamedVault(owner) is not { } bound) return null;
        var registry = bound.Vault.ReadReviewedAccounts(owner);
        return registry is not null && bound.Matches(owner) ? new(registry, bound.Matches) : null;
    }

    internal CorporateHumanCredentialWitness? VerifyNamedHuman(HttpContext owner, string displayName,
        string password, Func<bool> stillConfigured, CorporateHumanReviewStamp? shown = null)
    {
        try { return BindNamedVault(owner, stillConfigured)?.Vault.VerifyNamedHuman(owner, displayName, password, shown); }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal bool IsCurrentNamedHuman(HttpContext owner, CorporateHumanCredentialWitness identity, Func<bool> stillConfigured,
        CorporateHumanReviewStamp? shown = null)
    {
        try { return BindNamedVault(owner, stillConfigured)?.Vault.IsCurrentNamedHuman(owner, identity, shown) == true; }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    internal string? WithReviewedDesktopSessionIssue(HttpContext owner, CorporateHumanCredentialWitness identity,
        CorporateHumanReviewStamp shown, Func<bool> stillConfigured, Func<string?> issue)
    {
        try { return BindNamedVault(owner, stillConfigured)?.Vault.WithReviewedDesktopSessionIssue(owner, identity, shown, issue); }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal CorporateNamedHumanOwnAccess? ReadNamedOwnAccess(HttpContext owner, CorporateHumanCredentialWitness identity,
        Func<bool> stillConfigured)
    {
        try { return BindNamedVault(owner, stillConfigured)?.Vault.ReadNamedOwnAccess(owner, identity); }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal CorporateNamedOwnerHistory? ReadNamedOwnerHistory(HttpContext owner, CorporateHumanReviewStamp shown,
        CorporateNamedOwnerHistoryRequest request, Func<bool> stillConfigured)
    {
        try
        {
            var bound = BindNamedVault(owner, stillConfigured);
            if (bound?.Vault.ReadNamedOwnerHistory(owner, shown, request) is not { } result) return null;
            // Do not publish a retired snapshot if a newer registry was observed during readback.
            return CorporateHumanAccountVault.MatchesNamedHistoryRow(bound.Vault.ReadReviewedAccounts(owner), shown, request)
                && bound.Matches(owner) ? result : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal CorporateNamedOwnerActivity? ReadNamedOwnerActivity(HttpContext owner, CorporateHumanReviewStamp shown,
        CorporateNamedOwnerActivityRequest request, Func<bool> stillConfigured)
    {
        try
        {
            var bound = BindNamedVault(owner, stillConfigured);
            if (bound?.Vault.ReadNamedOwnerActivity(owner, shown, request) is not { } result) return null;
            return CorporateHumanAccountVault.MatchesNamedActivity(bound.Vault.ReadReviewedAccounts(owner), shown)
                && bound.Matches(owner) ? result : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal CorporateNamedHumanSecurityHistory? ReadNamedOwnSecurityHistory(HttpContext owner,
        CorporateHumanCredentialWitness identity, Func<bool> stillConfigured, bool includeOfflineChecks)
    {
        try
        {
            var bound = BindNamedVault(owner, stillConfigured);
            if (bound?.Vault.ReadNamedOwnSecurityHistory(owner, identity, includeOfflineChecks) is not { } own) return null;
            return bound.Vault.IsCurrentNamedHuman(owner, identity) ? own : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal CorporateNamedEmbeddingAssetCheck? CheckNamedEmbeddingAsset(HttpContext owner, CorporateHumanCredentialWitness identity,
        Func<bool> stillConfigured, Func<Action, bool> commitWhileCurrent, CorporateNamedOperatorAction action,
        Func<string, CancellationToken, string> observe, CancellationToken ct)
    {
        try
        {
            if (identity.Role != CorporateHumanRole.Operator || ct.IsCancellationRequested
                || Path.GetDirectoryName(_server) is not { } exactDataRoot
                || BindNamedVault(owner, stillConfigured) is not { } bound
                || !bound.Vault.IsCurrentNamedHuman(owner, identity) || !stillConfigured() || ct.IsCancellationRequested)
                return null;

            // _server is a child of the independently resolved installation's
            // data root; no caller or view can substitute a probe destination.
            string observation = observe(exactDataRoot, ct);
            return CorporateNamedEmbeddingAssetCheck.IsObservation(observation) && !ct.IsCancellationRequested
                && stillConfigured() && bound.Vault.RecordNamedOperatorObservation(owner, identity, action, observation,
                    commitWhileCurrent, ct) ? new(observation, null) : null;
        }
        catch (Exception ex) when (Unavailable(ex) || ex is OperationCanceledException) { return null; }
    }

    internal (EnrollmentReview? Review, bool Duplicate) ReviewEnrollment(HttpContext owner, string displayName, CorporateHumanRole role)
    {
        try
        {
            if (ObserveNamedRegistry(owner) is not { Registry: var registry, Matches: var matches }) return default;
            if (registry.Accounts.Values.Any(row => string.Equals(displayName, row.DisplayName, StringComparison.OrdinalIgnoreCase)))
                return (null, true);
            if (registry.Accounts.Count >= CorporateHumanAccountRegistry.MaximumAccounts) return default;
            return (new(this, new(registry.InstallationId, registry.Revision), displayName, role, matches), false);
        }
        catch (Exception ex) when (Unavailable(ex)) { return default; }
    }

    internal sealed class AccessReview(CorporateHumanInstallationBootstrap issuer, CorporateHumanReviewStamp stamp,
        CorporateHumanAccount account, string action, CorporateHumanRole? newRole, bool? newEnabled, string? newName,
        Func<HttpContext, bool> matches)
    {
        private int _consumed;
        internal CorporateHumanInstallationBootstrap Issuer { get; } = issuer;
        internal CorporateHumanReviewStamp Stamp { get; } = stamp;
        internal CorporateHumanAccount Account { get; } = account;
        internal string Action { get; } = action;
        internal CorporateHumanRole? NewRole { get; } = newRole;
        internal bool? NewEnabled { get; } = newEnabled;
        internal string? NewName { get; } = newName;
        internal Func<HttpContext, bool> Binding => matches;
        internal bool Matches(HttpContext owner) => matches(owner);
        internal bool TakeOnce() => Interlocked.Exchange(ref _consumed, 1) == 0;
    }

    internal AccessReview? ReviewNamedAccess(HttpContext owner, CorporateNamedAccessProposal proposal, CorporateHumanReviewStamp shown)
    {
        if (!proposal.IsValid()) return null;
        try
        {
            if (ObserveNamedRegistry(owner) is not { Registry: var registry, Matches: var matches }) return null;
            if (registry.InstallationId != shown.InstallationId || registry.Revision != shown.RegistryRevision) return null;
            var account = registry.Accounts.Values.SingleOrDefault(row => string.Equals(row.DisplayName, proposal.Name, StringComparison.Ordinal));
            static CorporateHumanRole Role(string value) =>
                value == CorporateNamedAccountReview.Viewer ? CorporateHumanRole.Viewer : CorporateHumanRole.Operator;
            if (account is null || account.Role != Role(proposal.CurrentRole) || account.Enabled != proposal.CurrentEnabled
                || proposal.NewName is { } name && !registry.CanRename(account, name)) return null;
            return new(this, new(registry.InstallationId, registry.Revision), account, proposal.Action,
                proposal.NewRole is { } role ? Role(role) : null, proposal.NewEnabled, proposal.NewName, matches);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal bool IsCurrentAccessReceiptBinding(HttpContext owner, Func<HttpContext, bool> binding)
    {
        try { return binding(owner); }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    internal CorporateHumanVaultOutcome ConfirmNamedAccess(HttpContext owner, AccessReview review, Func<bool> stillConfigured, string? replacement = null)
    {
        try
        {
            if (AuthorizedOwner(owner) is null) return CorporateHumanVaultOutcome.Denied;
            if (!ReferenceEquals(review.Issuer, this) || !review.TakeOnce()) return CorporateHumanVaultOutcome.ReviewChanged;
            bool Matches() => stillConfigured() && review.Matches(owner);
            if (!Matches()) return CorporateHumanVaultOutcome.ReviewChanged;
            var scoped = new CorporateHumanAccountVault(Path.Combine(_root, VaultFolder), review.Stamp.InstallationId,
                _protector, Matches, _clock);
            return review.Action switch
            {
                CorporateNamedAccountAccess.Change when replacement is null && review.NewRole is { } role && review.NewEnabled is { } enabled
                    => scoped.ChangeAccess(owner, review.Stamp, review.Account.Id, review.Account.SessionGeneration, role, enabled).Outcome,
                CorporateNamedAccountAccess.Rename when replacement is null && review.NewName is { } name
                    => scoped.Rename(owner, review.Stamp, review.Account.Id, review.Account.SessionGeneration, name).Outcome,
                CorporateNamedAccountAccess.Revoke when replacement is null
                    => scoped.Revoke(owner, review.Stamp, review.Account.Id, review.Account.SessionGeneration).Outcome,
                CorporateNamedAccountAccess.Recover when replacement is not null
                    => scoped.ResetCredential(owner, review.Stamp, review.Account.Id, review.Account.SessionGeneration, replacement).Outcome,
                _ => CorporateHumanVaultOutcome.ReviewChanged
            };
        }
        catch (Exception ex) when (Unavailable(ex)) { return CorporateHumanVaultOutcome.Unavailable; }
    }

    internal CorporateHumanVaultOutcome ConfirmEnrollment(HttpContext owner, EnrollmentReview review, string password,
        Func<bool> stillConfigured)
    {
        try
        {
            if (AuthorizedOwner(owner) is null) return CorporateHumanVaultOutcome.Denied;
            if (!ReferenceEquals(review.Issuer, this) || !review.TakeOnce()) return CorporateHumanVaultOutcome.ReviewChanged;
            bool Matches() => stillConfigured() && review.Matches(owner);
            if (!Matches()) return CorporateHumanVaultOutcome.ReviewChanged;
            var scoped = new CorporateHumanAccountVault(Path.Combine(_root, VaultFolder), review.Stamp.InstallationId,
                _protector, Matches, _clock);
            return scoped.Enroll(owner, review.Stamp, review.DisplayName, review.Role, password).Outcome;
        }
        catch (Exception ex) when (Unavailable(ex)) { return CorporateHumanVaultOutcome.Unavailable; }
    }

    private static DateTime WindowsCreation(string path) =>
        OperatingSystem.IsWindows() ? Directory.GetCreationTimeUtc(path) : default;

    internal CorporateHumanInstallationStatus ReviewAccounts(HttpContext owner)
    {
        try
        {
            string? identity = AuthorizedOwner(owner);
            if (identity is null) return new(CorporateHumanInstallationState.Denied);
            if (!TryObserveRoots(out _, out _))
                return new(CorporateHumanInstallationState.ProtectedLocationRequired);
            DirectoryObservation status = ObserveDirectory(_root, requiredPrivate: true);
            if (status == DirectoryObservation.Missing) return new(CorporateHumanInstallationState.Unconfigured);
            if (status != DirectoryObservation.Ordinary || ReadAnchor(_root, identity) is not string installationId)
                return new(CorporateHumanInstallationState.IdentityOrLocationUnconfirmed);
            string vault = Path.Combine(_root, VaultFolder);
            if (ObserveDirectory(vault, requiredPrivate: true) != DirectoryObservation.Ordinary)
                return new(CorporateHumanInstallationState.IdentityOrLocationUnconfirmed);
            bool StillMatches() => AuthorizedOwner(owner) == identity && TryObserveRoots(out _, out _)
                && ObserveDirectory(_root, requiredPrivate: true) == DirectoryObservation.Ordinary
                && ReadAnchor(_root, identity) == installationId
                && ObserveDirectory(vault, requiredPrivate: true) == DirectoryObservation.Ordinary;
            string database = Path.Combine(vault, CorporateHumanAccountVault.FileName);
            if (!ObserveFile(database))
            {
                if (ObserveFile(database + "-journal") || ObserveFile(database + "-wal") || ObserveFile(database + "-shm"))
                    return new(CorporateHumanInstallationState.IdentityOrLocationUnconfirmed);
                return new(StillMatches() ? CorporateHumanInstallationState.BootstrapReady : CorporateHumanInstallationState.Unavailable);
            }
            // Do not export the bound vault or any privileged method. The
            // staged read's scope is checked again by the existing vault gate.
            var scoped = new CorporateHumanAccountVault(vault, installationId, _protector, StillMatches, _clock);
            var registry = scoped.ReadReviewedAccounts(owner);
            return registry is null ? new(CorporateHumanInstallationState.Unavailable)
                : new(CorporateHumanInstallationState.ReviewedAccounts, registry);
        }
        catch (Exception ex) when (Unavailable(ex)) { return new(CorporateHumanInstallationState.Unavailable); }
    }

    private bool MatchesReview(HttpContext owner, SetupReview review)
    {
        long now = _clock.GetTimestamp();
        if (now < review.ReviewedAt || _clock.GetElapsedTime(review.ReviewedAt, now) > ReviewLifetime
            || AuthorizedOwner(owner) != review.Owner || !TryObserveRoots(out DateTime package, out DateTime server))
            return false;
        return package == review.PackageCreatedUtc && server == review.ServerCreatedUtc;
    }

    private bool TryObserveRoots(out DateTime package, out DateTime server)
    {
        package = server = default;
        if (!IsLocalDrive(_package) || !IsLocalDrive(_server)
            || ObserveDirectory(_package, requiredPrivate: false) != DirectoryObservation.Ordinary
            || ObserveDirectory(_server, requiredPrivate: true) != DirectoryObservation.Ordinary)
            return false;
        // Creation time is an extra Windows replacement check, not a held directory handle.
        if (OperatingSystem.IsWindows())
        {
            package = Directory.GetCreationTimeUtc(_package);
            server = Directory.GetCreationTimeUtc(_server);
            if (package <= DateTime.UnixEpoch || server <= DateTime.UnixEpoch) return false;
        }
        return true;
    }

    private string? AuthorizedOwner(HttpContext context)
    {
        if (context.RequestAborted.IsCancellationRequested || !_corporate() || !DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return null;
        string? owner = _readOwner();
        return owner is { Length: > 0 and <= 256 } && !owner.Any(char.IsControl) ? owner : null;
    }

    private string? ReadAnchor(string root, string owner)
    {
        string anchor = Path.Combine(root, AnchorFile);
        try
        {
            if (!ObserveFile(anchor)) return null;
            using var stream = new FileStream(anchor, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaximumAnchorBytes) return null;
            byte[] bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) return null;
            string? id = _protector.Unprotect(Purpose(owner), StrictUtf8.GetString(bytes));
            return CorporateHumanAccountRegistry.TryCreate(id, 0, []) is null ? null : id;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private string Purpose(string owner) => "parux.corporate-human-installation.v1\0" + owner + "\0"
        + (OperatingSystem.IsWindows() ? _package.ToUpperInvariant() : _package) + "\0"
        + (OperatingSystem.IsWindows() ? _server.ToUpperInvariant() : _server);

    private static DirectoryObservation ObserveDirectory(string path, bool requiredPrivate)
    {
        DirectoryObservation result = CorporatePackagePathObservation.InspectDirectoryChain(path);
        return result == DirectoryObservation.Ordinary && requiredPrivate
            && !CorporateHumanAccountVault.IsPrivateLocalPath(path, directory: true) ? DirectoryObservation.Unconfirmed : result;
    }

    private static bool ObserveFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (CorporatePackagePathObservation.UnavailableLocalPath | FileAttributes.Directory)) != 0
            || !CorporateHumanAccountVault.IsPrivateLocalPath(path))
            throw new InvalidDataException("Corporate local installation storage is unconfirmed.");
        return true;
    }

    private static bool IsLocalDrive(string path) => !OperatingSystem.IsWindows()
        || PaRuXDataRoot.IsLocalWindowsPath(path, root => new DriveInfo(root).DriveType);

    private static FileStream OpenSetupLatch(string path)
    {
        if (ObserveFile(path))
            return new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (!OperatingSystem.IsWindows())
            return new(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });

        // A protected directory is not proof its owner rules inherit onto
        // new files. Install the private ACEs in the atomic CreateNew itself.
        using var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier me = identity.User ?? throw new UnauthorizedAccessException("Corporate local owner unavailable.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (SecurityIdentifier sid in new[] { me, system })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            4096, FileOptions.None, acl);
    }

    private static void RestrictNewDirectory(string path)
    {
        if (ObserveDirectory(path, requiredPrivate: false) != DirectoryObservation.Ordinary
            || !LocalFileProtection.RestrictToCurrentUser(path)
            || ObserveDirectory(path, requiredPrivate: true) != DirectoryObservation.Ordinary)
            throw new InvalidDataException("Corporate local installation storage could not be protected.");
    }

    private static string Normalize(string path) => Path.IsPathFullyQualified(path)
        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
        : throw new ArgumentException("Corporate local installation path must be absolute.");

    private void RemoveOwnedStage(string stage)
    {
        try
        {
            if (ObserveDirectory(_server, requiredPrivate: true) != DirectoryObservation.Ordinary
                || ObserveDirectory(stage, requiredPrivate: true) != DirectoryObservation.Ordinary) return;
            string anchor = Path.Combine(stage, AnchorFile);
            if (ObserveFile(anchor)) File.Delete(anchor);
            string vault = Path.Combine(stage, VaultFolder);
            if (ObserveDirectory(vault, requiredPrivate: true) == DirectoryObservation.Ordinary) Directory.Delete(vault);
            Directory.Delete(stage); // Never recursively delete an unexpected item.
        }
        catch (Exception ex) when (Unavailable(ex)) { }
    }

    private static string? ReadCurrentWindowsOwner()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value;
    }

    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or CryptographicException or NotSupportedException or ArgumentException
        or System.Security.SecurityException;
}
