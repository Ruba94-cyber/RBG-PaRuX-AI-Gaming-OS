using System.Net;
using Microsoft.AspNetCore.Http;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateHumanSessionAuthorityTests
{
    private const string Initial = "synthetic initial human credential";
    private const string Replacement = "synthetic replacement human credential";

    [Fact]
    public void Protected_exact_enabled_identity_mints_one_handle_and_keeps_device_transport_separate()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var viewer = sandbox.Enroll("Viewer Fixture", CorporateHumanRole.Viewer, enabled: true);
        _ = sandbox.Enroll("Disabled Fixture", CorporateHumanRole.Operator, enabled: false);
        _ = sandbox.Enroll("Operator Fixture", CorporateHumanRole.Operator, enabled: true);
        var authority = sandbox.NewAuthority();
        Assert.Null(authority.Begin(owner, "Disabled Fixture", Initial));
        Assert.Null(authority.Begin(owner, "viewer fixture", Initial));
        Assert.Null(authority.Begin(owner, "Viewer Fixture", Replacement));
        Assert.False(authority.MayUse(owner, null, CorporateHumanRole.Viewer));
        Assert.False(authority.MayUse(owner, new CorporateHumanSessionAuthority.SessionHandle(), CorporateHumanRole.Viewer));

        var session = Assert.IsType<CorporateHumanSessionAuthority.SessionHandle>(authority.Begin(owner, "Viewer Fixture", Initial));
        Assert.Equal("SessionHandle", session.ToString());
        Assert.True(authority.MayUse(owner, session, CorporateHumanRole.Viewer));
        Assert.False(authority.MayUse(owner, session, CorporateHumanRole.Operator));
        foreach (var untrusted in new[] { Principal("web:fixture"), Principal("device:fixture"), Principal("apikey:fixture"),
                     Principal(null), Principal("desktop", "192.0.2.1") })
        {
            Assert.Null(authority.Begin(untrusted, "Viewer Fixture", Initial));
            Assert.False(authority.MayUse(untrusted, session, CorporateHumanRole.Viewer));
            authority.End(untrusted, session);
        }
        Assert.True(authority.MayUse(owner, session, CorporateHumanRole.Viewer));
        var replaced = Assert.IsType<CorporateHumanSessionAuthority.SessionHandle>(authority.Begin(owner, "Viewer Fixture", Initial));
        Assert.False(authority.MayUse(owner, session, CorporateHumanRole.Viewer));
        Assert.True(authority.MayUse(owner, replaced, CorporateHumanRole.Viewer));
        Assert.False(sandbox.NewAuthority().MayUse(owner, replaced, CorporateHumanRole.Viewer));
        var operatorSession = authority.Begin(owner, "Operator Fixture", Initial);
        Assert.True(authority.MayUse(owner, operatorSession, CorporateHumanRole.Viewer));
        Assert.True(authority.MayUse(owner, operatorSession, CorporateHumanRole.Operator));
        authority.End(owner, replaced);
        Assert.False(authority.MayUse(owner, replaced, CorporateHumanRole.Viewer));
        Assert.True(authority.MayUse(owner, operatorSession, CorporateHumanRole.Operator));
        Assert.Equal(viewer, sandbox.Vault().ReadReviewedAccounts(owner)!.Accounts[viewer.Id]);
        Assert.Equal(5, sandbox.Vault().ReadOwnerAudit(owner, 10)!.Entries.Count);
    }

    [Fact]
    public void Role_change_disable_reenable_revoke_and_reset_never_revive_a_prior_generation()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var account = sandbox.Enroll("Fixture", CorporateHumanRole.Operator, enabled: true);
        var authority = sandbox.NewAuthority();
        CorporateHumanAccount Change(CorporateHumanRole role, bool enabled)
        {
            var result = sandbox.Vault().ChangeAccess(owner, sandbox.Review(), account.Id, account.SessionGeneration, role, enabled);
            Assert.Equal(CorporateHumanVaultOutcome.Applied, result.Outcome);
            return result.Account!;
        }

        var admin = authority.Begin(owner, "Fixture", Initial);
        Assert.True(authority.MayUse(owner, admin, CorporateHumanRole.Operator));
        account = Change(CorporateHumanRole.Viewer, true);
        Assert.False(authority.MayUse(owner, admin, CorporateHumanRole.Viewer));
        var viewer = authority.Begin(owner, "Fixture", Initial);
        Assert.True(authority.MayUse(owner, viewer, CorporateHumanRole.Viewer));
        account = Change(CorporateHumanRole.Viewer, false);
        Assert.False(authority.MayUse(owner, viewer, CorporateHumanRole.Viewer));
        Assert.Null(authority.Begin(owner, "Fixture", Initial));
        account = Change(CorporateHumanRole.Viewer, true);
        Assert.False(authority.MayUse(owner, viewer, CorporateHumanRole.Viewer));
        var beforeRevoke = authority.Begin(owner, "Fixture", Initial);
        var revoked = sandbox.Vault().Revoke(owner, sandbox.Review(), account.Id, account.SessionGeneration);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, revoked.Outcome);
        account = revoked.Account!;
        Assert.False(authority.MayUse(owner, beforeRevoke, CorporateHumanRole.Viewer));
        var beforeReset = authority.Begin(owner, "Fixture", Initial);
        var reset = sandbox.Vault().ResetCredential(owner, sandbox.Review(), account.Id, account.SessionGeneration, Replacement);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, reset.Outcome);
        Assert.False(authority.MayUse(owner, beforeReset, CorporateHumanRole.Viewer));
        Assert.Null(authority.Begin(owner, "Fixture", Initial));
        var afterReset = authority.Begin(owner, "Fixture", Replacement);
        Assert.True(authority.MayUse(owner, afterReset, CorporateHumanRole.Viewer));
        var restarted = sandbox.NewAuthority();
        Assert.False(restarted.MayUse(owner, afterReset, CorporateHumanRole.Viewer));
        Assert.Null(restarted.Begin(owner, "Fixture", Initial));
        Assert.True(restarted.MayUse(owner, restarted.Begin(owner, "Fixture", Replacement), CorporateHumanRole.Viewer));
        Assert.Equal(CorporateHumanAuditAction.ResetCredential, sandbox.Vault().ReadOwnerAudit(owner, 1)!.Entries[0].Action);
    }

    [Fact]
    public void Observed_profile_retirement_foreign_installation_and_missing_owner_do_not_authorize()
    {
        using var one = new Sandbox();
        using var two = new Sandbox();
        var owner = Principal("desktop");
        _ = one.Enroll("Fixture", CorporateHumanRole.Viewer, enabled: true);
        _ = two.Enroll("Fixture", CorporateHumanRole.Viewer, enabled: true);
        Sandbox configured = one;
        var authority = new CorporateHumanSessionAuthority(() => configured.Corporate, () => configured.Open());
        var first = authority.Begin(owner, "Fixture", Initial);
        Assert.True(authority.MayUse(owner, first, CorporateHumanRole.Viewer));
        configured = two;
        Assert.False(authority.MayUse(owner, first, CorporateHumanRole.Viewer));
        configured = one;
        Assert.False(authority.MayUse(owner, first, CorporateHumanRole.Viewer));
        var next = authority.Begin(owner, "Fixture", Initial);
        one.Corporate = false;
        Assert.False(authority.MayUse(owner, next, CorporateHumanRole.Viewer));
        Assert.Null(authority.Begin(owner, "Fixture", Initial));
        one.Corporate = true;
        Assert.False(authority.MayUse(owner, next, CorporateHumanRole.Viewer));
        var forOwner = authority.Begin(owner, "Fixture", Initial);
        one.Owner = "other-fixture-owner";
        Assert.False(authority.MayUse(owner, forOwner, CorporateHumanRole.Viewer));
        Assert.Null(authority.Begin(owner, "Fixture", Initial));
    }

    [Fact]
    public void Absolute_expiry_rate_window_and_clock_regression_fail_closed()
    {
        using var sandbox = new Sandbox();
        _ = sandbox.Enroll("Fixture", CorporateHumanRole.Viewer, enabled: true);
        var owner = Principal("desktop");
        var clock = new SessionClock();
        int reads = 0;
        var authority = new CorporateHumanSessionAuthority(() => true, () => { reads++; return sandbox.Open(); }, clock);
        var handle = authority.Begin(owner, "Fixture", Initial);
        Assert.True(authority.MayUse(owner, handle, CorporateHumanRole.Viewer));
        for (int attempt = 1; attempt < CorporateHumanSessionAuthority.MaximumAttemptsPerWindow; attempt++)
            Assert.Null(authority.Begin(owner, "Absent Fixture", Initial));
        int before = reads;
        Assert.Null(authority.Begin(owner, "Fixture", Initial));
        Assert.Equal(before, reads); // No protected storage or verification on refused admission.
        clock.Advance(TimeSpan.FromMinutes(1));
        handle = authority.Begin(owner, "Fixture", Initial);
        Assert.True(authority.MayUse(owner, handle, CorporateHumanRole.Viewer));
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.True(authority.MayUse(owner, handle, CorporateHumanRole.Viewer));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(authority.MayUse(owner, handle, CorporateHumanRole.Viewer));
        var current = authority.Begin(owner, "Fixture", Initial);
        clock.Advance(TimeSpan.FromSeconds(-1));
        Assert.False(authority.MayUse(owner, current, CorporateHumanRole.Viewer));
        Assert.Null(authority.Begin(owner, "Fixture", Initial));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(authority.MayUse(owner, current, CorporateHumanRole.Viewer));
    }

    [Fact]
    public async Task Only_one_standard_verification_can_be_in_flight_and_aborted_admission_cannot_publish()
    {
        using var sandbox = new Sandbox();
        _ = sandbox.Enroll("Fixture", CorporateHumanRole.Viewer, enabled: true);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var retiring = Principal("desktop");
        retiring.RequestAborted = cancellation.Token;
        int reads = 0;
        var protection = new PauseVaultRead(sandbox.Protector, () =>
        {
            Interlocked.Increment(ref reads);
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });
        var authority = new CorporateHumanSessionAuthority(() => true, () => sandbox.Open(protection));
        var pending = Task.Run(() => authority.Begin(retiring, "Fixture", Initial));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Null(authority.Begin(Principal("desktop"), "Fixture", Initial));
            Assert.Equal(1, Volatile.Read(ref reads));
            cancellation.Cancel();
        }
        finally { release.Set(); }
        Assert.Null(await pending);
        Assert.NotNull(authority.Begin(Principal("desktop"), "Fixture", Initial));
    }

    [Fact]
    public async Task Logout_during_bound_vault_read_retires_that_handle_without_touching_other_accounts()
    {
        using var sandbox = new Sandbox();
        _ = sandbox.Enroll("First Fixture", CorporateHumanRole.Viewer, enabled: true);
        _ = sandbox.Enroll("Second Fixture", CorporateHumanRole.Viewer, enabled: true);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool arm = false;
        var protection = new PauseVaultRead(sandbox.Protector, () =>
        {
            if (!arm) return;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        });
        var authority = new CorporateHumanSessionAuthority(() => true, () => sandbox.Open(protection));
        var owner = Principal("desktop");
        var first = authority.Begin(owner, "First Fixture", Initial);
        var second = authority.Begin(owner, "Second Fixture", Initial);
        Assert.NotNull(first);
        Assert.NotNull(second);
        arm = true;
        var inFlight = Task.Run(() => authority.MayUse(Principal("desktop"), first, CorporateHumanRole.Viewer));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            authority.End(owner, first);
        }
        finally { release.Set(); }
        Assert.False(await inFlight);
        Assert.False(authority.MayUse(owner, first, CorporateHumanRole.Viewer));
        Assert.True(authority.MayUse(owner, second, CorporateHumanRole.Viewer));
    }

    [Fact]
    public void Session_capacity_never_evicts_other_accounts_and_can_be_reclaimed_explicitly()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var clock = new SessionClock();
        const int cap = CorporateHumanSessionAuthority.MaximumSessions;
        var authority = new CorporateHumanSessionAuthority(() => true, () => sandbox.Open(), clock);
        var handles = new List<CorporateHumanSessionAuthority.SessionHandle>();
        for (int i = 0; i <= cap; i++)
        {
            string name = $"Fixture {i}";
            _ = sandbox.Enroll(name, CorporateHumanRole.Viewer, enabled: true);
            if (i % CorporateHumanSessionAuthority.MaximumAttemptsPerWindow == 0) clock.Advance(TimeSpan.FromMinutes(1));
            var handle = authority.Begin(owner, name, Initial);
            if (i < cap) handles.Add(Assert.IsType<CorporateHumanSessionAuthority.SessionHandle>(handle));
            else Assert.Null(handle);
        }
        Assert.All(handles, handle => Assert.True(authority.MayUse(owner, handle, CorporateHumanRole.Viewer)));
        var replacement = authority.Begin(owner, "Fixture 0", Initial);
        Assert.True(authority.MayUse(owner, replacement, CorporateHumanRole.Viewer));
        Assert.False(authority.MayUse(owner, handles[0], CorporateHumanRole.Viewer));
        authority.End(owner, replacement);
        Assert.NotNull(authority.Begin(owner, $"Fixture {cap}", Initial));
        Assert.All(handles.Skip(1), handle => Assert.True(authority.MayUse(owner, handle, CorporateHumanRole.Viewer)));
    }

    [Theory]
    [InlineData("retired")]
    [InlineData("cancelled")]
    [InlineData("signed-out")]
    [InlineData("role-change")]
    [InlineData("disabled")]
    [InlineData("credential-reset")]
    [InlineData("vault-busy")]
    [InlineData("parallel")]
    [InlineData("success")]
    public void Desktop_reauthentication_replaces_only_at_exact_issue_and_does_not_revive_an_intervening_end(string mode)
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var account = sandbox.Enroll("First Fixture", CorporateHumanRole.Operator, enabled: true);
        _ = sandbox.Enroll("Other Fixture", CorporateHumanRole.Viewer, enabled: true);
        var clock = new SessionClock();
        var authority = new CorporateHumanSessionAuthority(() => true, () => sandbox.Open(), clock);
        var shown = sandbox.Review();
        string original = Assert.IsType<string>(authority.BeginDesktopTransport(owner, "First Fixture", Initial, shown, () => true));
        string sibling = Assert.IsType<string>(authority.BeginDesktopTransport(owner, "Other Fixture", Initial, shown, () => true));
        Assert.True(authority.IsDesktopTransportActive(owner, original));
        Assert.True(authority.IsDesktopTransportActive(owner, sibling));

        // An independent handle counts the unchanged credential-verification
        // callbacks so the race has the same exact boundary in both replays.
        int untilVerified = 0;
        var probe = sandbox.NewAuthority();
        Assert.NotNull(probe.Begin(owner, "First Fixture", Initial, shown, () => { untilVerified++; return true; }));
        Assert.True(untilVerified > 0);

        clock.Advance(TimeSpan.FromMinutes(4));
        int observations = 0, boundaries = 0;
        string? competing = null;
        Microsoft.Data.Sqlite.SqliteConnection? otherWriter = null;
        Microsoft.Data.Sqlite.SqliteTransaction? heldWrite = null;
        using var cancelled = new CancellationTokenSource();
        var reauth = Principal("desktop");
        reauth.RequestAborted = cancelled.Token;
        bool Review()
        {
            if (++observations != untilVerified + 1) return mode != "retired" || boundaries == 0;
            boundaries++;
            switch (mode)
            {
                case "retired": return false;
                case "cancelled": cancelled.Cancel(); break;
                case "signed-out": authority.EndDesktopTransport(owner, original); break;
                case "role-change":
                    Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Vault().ChangeAccess(owner,
                        sandbox.Review(), account.Id, account.SessionGeneration, CorporateHumanRole.Viewer, true).Outcome);
                    break;
                case "disabled":
                    Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Vault().ChangeAccess(owner,
                        sandbox.Review(), account.Id, account.SessionGeneration, account.Role, false).Outcome);
                    break;
                case "credential-reset":
                    Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Vault().ResetCredential(owner,
                        sandbox.Review(), account.Id, account.SessionGeneration, Replacement).Outcome);
                    break;
                case "vault-busy":
                    otherWriter = new(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                    {
                        DataSource = Path.Combine(sandbox.VaultPath, CorporateHumanAccountVault.FileName),
                        Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite, Pooling = false
                    }.ToString());
                    otherWriter.Open();
                    heldWrite = otherWriter.BeginTransaction(deferred: false);
                    break;
                case "parallel":
                    competing = authority.BeginDesktopTransport(owner, "First Fixture", Initial, shown, () => true);
                    break;
            }
            return true;
        }

        string? issued;
        try { issued = authority.BeginDesktopTransport(reauth, "First Fixture", Initial, shown, Review); }
        finally { heldWrite?.Dispose(); otherWriter?.Dispose(); }
        Assert.Equal(1, boundaries);
        Assert.True(authority.IsDesktopTransportActive(owner, sibling));
        if (mode is "parallel" or "success")
        {
            Assert.Null(competing);
            string current = Assert.IsType<string>(issued);
            Assert.NotEqual(original, current);
            Assert.False(authority.IsDesktopTransportActive(owner, original));
            authority.EndDesktopTransport(owner, original);
            Assert.True(authority.IsDesktopTransportActive(owner, current));
            Assert.True(authority.IsDesktopTransportActive(owner, sibling));
            clock.Advance(TimeSpan.FromMinutes(6));
            Assert.True(authority.IsDesktopTransportActive(owner, current));
            Assert.False(authority.IsDesktopTransportActive(owner, sibling));
            return;
        }
        Assert.Null(issued);
        bool originalPermitted = mode is "retired" or "cancelled" or "vault-busy";
        Assert.Equal(originalPermitted, authority.IsDesktopTransportActive(owner, original));
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.False(authority.IsDesktopTransportActive(owner, original));
    }

    [Fact]
    public async Task Busy_exact_review_slot_refuses_issuance_without_waiting_or_invoking_the_callback()
    {
        using var sandbox = new Sandbox();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owner = Principal("desktop");
        var expected = sandbox.Review();
        var actual = new CorporateNamedAccountAccessActions(() => true, () =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            return sandbox.Open();
        }, TimeProvider.System);
        var method = typeof(CorporateNamedAccountAccessActions).GetMethod("WhileNamedSignInReviewed",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        var read = Task.Run(() => actual.Read(owner));
        int calls = 0;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Func<string?> issue = () => { calls++; return "fixture-should-not-issue"; };
            var result = await Task.Run(() => method.Invoke(actual, [owner, "retired-review", expected, issue]))
                .WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Null(result);
            Assert.Equal(0, calls);
        }
        finally { release.Set(); }
        await read;
    }

    [Fact]
    public void Named_human_authority_is_not_registered_as_a_general_permission_or_portable_setting()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Source(params string[] parts) => File.ReadAllText(Path.Combine([root.FullName, "src", .. parts]));
        string[] ordinary = [Source("PaRuX.Server", "Program.cs"), Source("PaRuX.Server", "ProductV2Endpoints.cs"),
            Source("PaRuX.Server", "CorporateNamedAccountReviewEndpoints.cs"), Source("PaRuX.Server", "BackupService.cs"),
            Source("PaRuX.App", "Views", "SettingsView.CorporateNamedAccounts.cs")];
        Assert.All(ordinary, code => Assert.DoesNotContain("CorporateHumanSessionAuthority", code));
        string authority = Source("PaRuX.Server", "CorporateHumanSessionAuthority.cs");
        Assert.DoesNotContain("MapPost", authority);
        Assert.DoesNotContain("WriteAll", authority);
        Assert.DoesNotContain("ILogger", authority);
    }

    private sealed class PauseVaultRead(ISecretProtector inner, Action pause) : ISecretProtector
    {
        public string Description => inner.Description;
        public string Protect(string purpose, string plaintext) => inner.Protect(purpose, plaintext);
        public string? Unprotect(string purpose, string blob)
        {
            if (purpose.StartsWith("parux.corporate-human-accounts.v1:", StringComparison.Ordinal)) pause();
            return inner.Unprotect(purpose, blob);
        }
    }

    private static HttpContext Principal(string? actor, string address = "127.0.0.1")
    {
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = IPAddress.Parse(address);
        if (actor is not null) request.Items["PaRuXOwner"] = actor;
        return request;
    }

    private sealed class SessionClock : TimeProvider
    {
        private long _time;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _time;
        internal void Advance(TimeSpan by) => _time += by.Ticks;
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-corporate-human-session-fixture-");
        public string Package => Path.Combine(_root.FullName, "package");
        public string Server => Path.Combine(Package, "state", "server");
        public string VaultPath => Path.Combine(Server, CorporateHumanInstallationBootstrap.LocalFolder, CorporateHumanInstallationBootstrap.VaultFolder);
        public string Owner { get; set; } = "fixture-owner";
        public bool Corporate { get; set; } = true;
        public ISecretProtector Protector { get; }
        private readonly string _identity;

        public Sandbox()
        {
            Directory.CreateDirectory(Server);
            Assert.True(LocalFileProtection.RestrictToCurrentUser(Server));
            Protector = OperatingSystem.IsWindows() ? new DpapiSecretProtector() : new FileKeySecretProtector(Server);
            var request = Principal("desktop");
            var bootstrap = Open();
            Assert.Equal(CorporateHumanSetupOutcome.Published, bootstrap.PublishReviewedSetup(request, bootstrap.ReviewSetup(request)!));
            static string Bound(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
            string purpose = "parux.corporate-human-installation.v1\0fixture-owner\0" + Bound(Package) + "\0" + Bound(Server);
            _identity = Assert.IsType<string>(Protector.Unprotect(purpose,
                File.ReadAllText(Path.Combine(Server, CorporateHumanInstallationBootstrap.LocalFolder, CorporateHumanInstallationBootstrap.AnchorFile))));
            Assert.Equal(CorporateHumanVaultOutcome.Applied, Vault().Initialize(request));
        }

        internal CorporateHumanInstallationBootstrap Open(ISecretProtector? protection = null) =>
            new(Package, Server, protection ?? Protector, () => Corporate, () => Owner);

        internal CorporateHumanSessionAuthority NewAuthority() => new(() => Corporate, () => Open());
        internal CorporateHumanAccountVault Vault() => new(VaultPath, _identity, Protector, () => Corporate);
        internal CorporateHumanReviewStamp Review() => new(_identity, Vault().ReadReviewedAccounts(Principal("desktop"))!.Revision);

        internal CorporateHumanAccount Enroll(string name, CorporateHumanRole role, bool enabled)
        {
            var owner = Principal("desktop");
            var created = Vault().Enroll(owner, Review(), name, role, Initial);
            Assert.Equal(CorporateHumanVaultOutcome.Applied, created.Outcome);
            if (!enabled) return created.Account!;
            var active = Vault().ChangeAccess(owner, Review(), created.Account!.Id, created.Account.SessionGeneration, role, true);
            Assert.Equal(CorporateHumanVaultOutcome.Applied, active.Outcome);
            return active.Account!;
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
