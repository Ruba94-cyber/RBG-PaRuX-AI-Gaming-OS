using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateHumanAccountVaultTests
{
    private const string Installation = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherInstallation = "dddddddddddddddddddddddddddddddd";
    private const string FixtureName = "Named Account Fixture";
    private const string InitialPassword = "synthetic initial passphrase";
    private const string RecoveredPassword = "synthetic replacement passphrase";

    [Fact]
    public void Owner_can_enroll_review_enable_recover_revoke_and_disable_across_reopens()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        Assert.Null(sandbox.Open().ReadReviewedAccounts(owner));
        Assert.False(File.Exists(sandbox.Database));
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
        Assert.Equal(CorporateHumanVaultOutcome.ReviewChanged, sandbox.Open().Initialize(owner));
        Assert.Empty(sandbox.Open().ReadReviewedAccounts(owner)!.Accounts);

        var enrolled = sandbox.Open().Enroll(owner, Review(0), FixtureName, CorporateHumanRole.Viewer, InitialPassword);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, enrolled.Outcome);
        CorporateHumanAccount account = Assert.IsType<CorporateHumanAccount>(enrolled.Account);
        Assert.False(account.Enabled); // Enrollment alone never activates a person.
        Assert.Equal(1, account.SessionGeneration);
        Assert.Equal(account, Assert.Single(sandbox.Open().ReadReviewedAccounts(owner)!.Accounts).Value);
        Assert.Equal(PasswordVerificationResult.Success,
            new PasswordHasher<CorporateHumanAccount>().VerifyHashedPassword(account, sandbox.ReadVerifier(account.Id), InitialPassword));

        var changed = sandbox.Open().ChangeAccess(owner, Review(1), account.Id, 1, CorporateHumanRole.Operator, true);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, changed.Outcome);
        Assert.True(changed.Account!.Enabled);
        Assert.Equal(CorporateHumanRole.Operator, changed.Account.Role);
        Assert.Equal(2, changed.Account.SessionGeneration);
        Assert.Equal(CorporateHumanVaultOutcome.ReviewChanged,
            sandbox.Open().Revoke(owner, Review(1), account.Id, 2).Outcome);
        Assert.Equal(CorporateHumanVaultOutcome.ReviewChanged,
            sandbox.Open().Revoke(owner, Review(2), account.Id, 1).Outcome);

        var recovery = sandbox.Open().ResetCredential(owner, Review(2), account.Id, 2, RecoveredPassword);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, recovery.Outcome);
        Assert.Equal(3, recovery.Account!.SessionGeneration);
        var hasher = new PasswordHasher<CorporateHumanAccount>();
        string verifier = sandbox.ReadVerifier(account.Id);
        Assert.Equal(PasswordVerificationResult.Failed, hasher.VerifyHashedPassword(recovery.Account, verifier, InitialPassword));
        Assert.Equal(PasswordVerificationResult.Success, hasher.VerifyHashedPassword(recovery.Account, verifier, RecoveredPassword));

        var revoked = sandbox.Open().Revoke(owner, Review(3), account.Id, 3);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, revoked.Outcome);
        Assert.Equal(4, revoked.Account!.SessionGeneration);
        var disabled = sandbox.Open().ChangeAccess(owner, Review(4), account.Id, 4, CorporateHumanRole.Operator, false);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, disabled.Outcome);
        Assert.False(disabled.Account!.Enabled);

        var audit = sandbox.Open().ReadOwnerAudit(owner, 10)!.Entries;
        Assert.Equal(new long[] { 5, 4, 3, 2, 1 }, audit.Select(entry => entry.Revision));
        Assert.Equal(new[] { CorporateHumanAuditAction.ChangeAccess, CorporateHumanAuditAction.RevokeSessions,
            CorporateHumanAuditAction.ResetCredential, CorporateHumanAuditAction.ChangeAccess, CorporateHumanAuditAction.EnrollDisabled },
            audit.Select(entry => entry.Action));
        Assert.All(audit, row =>
        {
            Assert.Equal("desktop-owner", row.Actor);
            Assert.Equal(account.Id, row.AccountId);
            Assert.Equal(TimeSpan.Zero, row.EventUtc.Offset);
        });
        Assert.Equal(disabled.Account, Assert.Single(sandbox.Open().ReadReviewedAccounts(owner)!.Accounts).Value);

        string persisted = Encoding.UTF8.GetString(File.ReadAllBytes(sandbox.Database));
        foreach (string value in new[] { FixtureName, InitialPassword, RecoveredPassword, verifier, account.Id })
            Assert.DoesNotContain(value, persisted);
        string visible = JsonSerializer.Serialize(audit);
        Assert.DoesNotContain(FixtureName, visible);
        Assert.DoesNotContain(RecoveredPassword, visible);
        Assert.DoesNotContain(verifier, visible);
    }

    [Fact]
    public void Named_operation_recording_needs_a_current_session_and_keeps_only_the_bounded_protected_window()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var vault = sandbox.Open();
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Initialize(owner));
        var enrolled = vault.Enroll(owner, Review(0), FixtureName, CorporateHumanRole.Viewer, InitialPassword).Account!;
        var enabled = vault.ChangeAccess(owner, Review(1), enrolled.Id, enrolled.SessionGeneration,
            CorporateHumanRole.Operator, true).Account!;
        var exact = new CorporateHumanCredentialWitness(Installation, enabled.Id, enabled.Role, enabled.SessionGeneration);
        var wrong = new CorporateHumanCredentialWitness(Installation, enabled.Id, enabled.Role, enabled.SessionGeneration - 1);
        bool Commit(Action commit) { commit(); return true; }
        bool Record(CorporateHumanCredentialWitness person, Func<Action, bool> current) =>
            vault.RecordNamedOperatorObservation(owner, person, CorporateNamedOperatorAction.CheckMiniLm, "present",
                current, default);

        Assert.False(Record(wrong, _ => throw new InvalidOperationException("Stale generation reached commit")));
        Assert.False(Record(exact, _ => false));
        Assert.DoesNotContain(vault.ReadNamedOwnSecurityHistory(owner, exact, includeOfflineChecks: true)!.Events,
            row => row.Action == "offline-minilm-checked");
        for (int i = 0; i < 258; ++i) Assert.True(Record(exact, Commit));

        var bounded = sandbox.Open().ReadNamedOwnSecurityHistory(owner, exact, includeOfflineChecks: true)!;
        Assert.Equal(25, bounded.Events.Count);
        Assert.All(bounded.Events, row => Assert.Equal("offline-minilm-checked", row.Action));
        var retained = sandbox.ReadNamedOperationEnvelope();
        Assert.Equal((256L, 3L, 258L), retained);
        using var entry = sandbox.ReadNamedOperationPayload(retained.Last);
        Assert.Equal(new[] { "Sequence", "EventUtc", "AccountId", "Generation", "Action" },
            entry.RootElement.EnumerateObject().Select(field => field.Name));
        Assert.Equal(enabled.Id, entry.RootElement.GetProperty("AccountId").GetString());
        Assert.DoesNotContain("present", entry.RootElement.GetRawText());
        string persisted = Encoding.UTF8.GetString(File.ReadAllBytes(sandbox.Database));
        Assert.DoesNotContain(FixtureName, persisted);
        Assert.DoesNotContain(enabled.Id, persisted);
        Assert.DoesNotContain("CheckMiniLm", persisted);
        Assert.Equal(2, vault.ReadReviewedAccounts(owner)!.Revision);
        Assert.Equal(2, vault.ReadOwnerAudit(owner, 10)!.Entries.Count);

        sandbox.Execute("""
            CREATE TRIGGER synthetic_ignore_operation BEFORE INSERT ON named_operator_audit
            BEGIN SELECT RAISE(IGNORE); END;
            """);
        Assert.False(Record(exact, _ => throw new InvalidOperationException("Ignored insertion reached commit")));
        Assert.Equal(retained, sandbox.ReadNamedOperationEnvelope());
        sandbox.Execute("DROP TRIGGER synthetic_ignore_operation;");
        sandbox.Execute("DELETE FROM named_operator_audit WHERE sequence=257;");
        Assert.False(Record(exact, _ => throw new InvalidOperationException("Damaged ledger reached commit")));
        Assert.Null(sandbox.Open().ReadNamedOwnSecurityHistory(owner, exact, includeOfflineChecks: true));
        Assert.True(sandbox.Open().IsCurrentNamedHuman(owner, exact));
        Assert.Equal(2, sandbox.Open().ReadOwnerAudit(owner, 10)!.Entries.Count);
    }

    [Fact]
    public void Owner_activity_lists_current_names_and_recorded_changes_in_commit_order()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var vault = sandbox.Open();
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Initialize(owner));
        var request = new PaRuX.Contracts.CorporateNamedOwnerActivityRequest(Guid.NewGuid(), new string('a', 32));
        Assert.False(vault.ReadNamedOwnerActivity(owner, Review(0), request)!.Limited);
        Assert.Empty(vault.ReadNamedOwnerActivity(owner, Review(0), request)!.Events);
        var first = vault.Enroll(owner, Review(0), FixtureName, CorporateHumanRole.Viewer, InitialPassword).Account!;
        var second = vault.Enroll(owner, Review(1), "Second Fixture", CorporateHumanRole.Operator, InitialPassword).Account!;
        var changed = vault.ChangeAccess(owner, Review(2), first.Id, first.SessionGeneration, CorporateHumanRole.Operator, true).Account!;
        vault.Rename(owner, Review(3), first.Id, changed.SessionGeneration, "Renamed Fixture");
        Assert.Null(sandbox.Open().ReadNamedOwnerActivity(owner, Review(3), request));
        var reviewed = sandbox.Open().ReadNamedOwnerActivity(owner, Review(4), request)!;

        Assert.True(reviewed.IsDisplayable(request.RequestId));
        Assert.False(reviewed.Limited);
        Assert.Equal(new[] { "Renamed Fixture", "Renamed Fixture", "Second Fixture", "Renamed Fixture" },
            reviewed.Events.Select(row => row.CurrentName));
        Assert.Equal(new[] { "account-renamed", "access-changed", "enrolled", "enrolled" },
            reviewed.Events.Select(row => row.Change.Event.Action));
        Assert.True(reviewed.Events[0].Change.SavedEnabled);
        Assert.False(reviewed.Events[3].Change.SavedEnabled);
        Assert.Equal("viewer", reviewed.Events[3].Change.SavedRole);
        string visible = JsonSerializer.Serialize(reviewed);
        foreach (string hidden in new[] { first.Id, second.Id, FixtureName, InitialPassword, "SessionGeneration", "Actor", "Revision" })
            Assert.DoesNotContain(hidden, visible);

        Assert.Null(vault.ReadNamedOwnerActivity(owner, new(OtherInstallation, 4), request));
        Assert.Null(vault.ReadNamedOwnerActivity(owner, Review(4), request with { Selection = "" }));
        Assert.False(reviewed.IsDisplayable(Guid.NewGuid()));
        Assert.False((reviewed with { Events = [reviewed.Events[0] with
            { Change = reviewed.Events[0].Change with { Event = reviewed.Events[0].Change.Event with { Action = "unsupported" } } }] })
            .IsDisplayable(request.RequestId));
        sandbox.Execute("DELETE FROM owner_audit WHERE revision = 3;");
        Assert.Null(sandbox.Open().ReadNamedOwnerActivity(owner, Review(4), request));
    }

    [Theory]
    [InlineData("browser", "127.0.0.1", true)]
    [InlineData("paired", "127.0.0.1", true)]
    [InlineData("api-key", "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", true)]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public void Aggregate_cannot_be_read_through_other_roles_or_deployments(string? principal, string remote, bool corporate)
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var vault = sandbox.Open();
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Initialize(owner));
        Assert.Equal(CorporateHumanVaultOutcome.Applied,
            vault.Enroll(owner, Review(0), FixtureName, CorporateHumanRole.Viewer, InitialPassword).Outcome);
        var request = new PaRuX.Contracts.CorporateNamedOwnerActivityRequest(Guid.NewGuid(), new string('a', 32));
        Assert.Null(sandbox.Open(corporate: () => corporate).ReadNamedOwnerActivity(Principal(principal, remote), Review(1), request));
    }

    [Theory]
    [InlineData(2, 4, 2)]
    [InlineData(100, 26, 25)]
    public void Aggregate_explicitly_marks_a_retained_or_display_capped_window(int retained, int revision, int count)
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        var vault = sandbox.Open(retainAuditEvents: retained);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, vault.Initialize(owner));
        var account = vault.Enroll(owner, Review(0), FixtureName, CorporateHumanRole.Viewer, InitialPassword).Account!;
        for (int previous = 1; previous < revision; previous++)
            account = vault.Revoke(owner, Review(previous), account.Id, account.SessionGeneration).Account!;

        var request = new PaRuX.Contracts.CorporateNamedOwnerActivityRequest(Guid.NewGuid(), new string('a', 32));
        var reviewed = vault.ReadNamedOwnerActivity(owner, Review(revision), request)!;
        Assert.True(reviewed.IsDisplayable(request.RequestId));
        Assert.True(reviewed.Limited);
        Assert.Equal(count, reviewed.Events.Count);
        Assert.All(reviewed.Events, row => Assert.Equal("sessions-revoked", row.Change.Event.Action));
    }

    [Theory]
    [InlineData("desktop", "192.0.2.1", true)]
    [InlineData("browser", "127.0.0.1", true)]
    [InlineData("paired", "127.0.0.1", true)]
    [InlineData("api-key", "127.0.0.1", true)]
    [InlineData(null, "127.0.0.1", true)]
    [InlineData("desktop", "127.0.0.1", false)]
    public void Nonowners_and_noncorporate_calls_cannot_create_or_read_human_state(string? principal, string remote, bool corporate)
    {
        using var sandbox = new Sandbox();
        var actor = Principal(principal, remote);
        var rejected = sandbox.Open(corporate: () => corporate);
        Assert.Equal(CorporateHumanVaultOutcome.Denied, rejected.Initialize(actor));
        Assert.False(File.Exists(sandbox.Database));
        var owner = Principal("desktop");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
        Assert.Equal(CorporateHumanVaultOutcome.Denied,
            rejected.Enroll(actor, Review(0), FixtureName, CorporateHumanRole.Operator, InitialPassword).Outcome);
        Assert.Null(rejected.ReadReviewedAccounts(actor));
        Assert.Null(rejected.ReadOwnerAudit(actor, 10));
        Assert.Empty(sandbox.Open().ReadReviewedAccounts(owner)!.Accounts);
    }

    [Fact]
    public void A_different_installation_or_stale_review_cannot_write_into_the_existing_vault()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
        Assert.Null(sandbox.Open(installation: OtherInstallation).ReadReviewedAccounts(owner));
        Assert.Equal(CorporateHumanVaultOutcome.ReviewChanged, sandbox.Open().Enroll(owner,
            new CorporateHumanReviewStamp(OtherInstallation, 0), FixtureName, CorporateHumanRole.Viewer, InitialPassword).Outcome);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Enroll(owner, Review(0),
            FixtureName, CorporateHumanRole.Viewer, InitialPassword).Outcome);
        Assert.Equal(CorporateHumanVaultOutcome.ReviewChanged, sandbox.Open().Enroll(owner, Review(0),
            "Another Fixture", CorporateHumanRole.Viewer, InitialPassword).Outcome);
        Assert.Equal(CorporateHumanVaultOutcome.ReviewChanged, sandbox.Open().Enroll(owner, Review(1),
            FixtureName.ToUpperInvariant(), CorporateHumanRole.Viewer, InitialPassword).Outcome);
        Assert.Single(sandbox.Open().ReadOwnerAudit(owner, 10)!.Entries);
    }

    [Fact]
    public async Task Simultaneous_exact_review_can_publish_only_one_enrollment_and_one_event()
    {
        using var sandbox = new Sandbox();
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(Principal("desktop")));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CorporateHumanVaultResult> Make(string name) => Task.Run(async () =>
        {
            await start.Task;
            return sandbox.Open().Enroll(Principal("desktop"), Review(0), name, CorporateHumanRole.Operator, InitialPassword);
        });
        var lhs = Make("Fixture Alpha");
        var rhs = Make("Fixture Beta");
        start.SetResult();
        var outcomes = await Task.WhenAll(lhs, rhs);
        Assert.Single(outcomes, result => result.Outcome == CorporateHumanVaultOutcome.Applied);
        Assert.Single(outcomes, result => result.Outcome == CorporateHumanVaultOutcome.ReviewChanged);
        Assert.Single(sandbox.Open().ReadReviewedAccounts(Principal("desktop"))!.Accounts);
        Assert.Single(sandbox.Open().ReadOwnerAudit(Principal("desktop"), 10)!.Entries);
    }

    [Fact]
    public void Audit_insert_failure_cannot_partially_commit_account_state()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
        sandbox.Execute("""
            CREATE TRIGGER fixture_abort_owner_event BEFORE INSERT ON owner_audit
            BEGIN SELECT RAISE(ABORT, 'fixture write unavailable'); END;
            """);
        Assert.Equal(CorporateHumanVaultOutcome.Unavailable, sandbox.Open().Enroll(owner, Review(0),
            FixtureName, CorporateHumanRole.Viewer, InitialPassword).Outcome);
        Assert.Equal(0, sandbox.Open().ReadReviewedAccounts(owner)!.Revision);
        Assert.Empty(sandbox.Open().ReadOwnerAudit(owner, 10)!.Entries);
        sandbox.Execute("DROP TRIGGER fixture_abort_owner_event;");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Enroll(owner, Review(0),
            FixtureName, CorporateHumanRole.Viewer, InitialPassword).Outcome);
    }

    [Fact]
    public void Losing_corporate_scope_before_commit_never_confirms_or_keeps_a_change()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
        bool corporate = true;
        var store = sandbox.Open(corporate: () => corporate, protector: new BeforeAudit(sandbox.Protector, () => corporate = false));
        Assert.Equal(CorporateHumanVaultOutcome.Denied, store.Enroll(owner, Review(0),
            FixtureName, CorporateHumanRole.Viewer, InitialPassword).Outcome);
        Assert.Empty(sandbox.Open().ReadReviewedAccounts(owner)!.Accounts);
        Assert.Empty(sandbox.Open().ReadOwnerAudit(owner, 10)!.Entries);
    }

    [Fact]
    public void An_unavailable_or_incomplete_vault_is_not_reset_over_by_initialization()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Enroll(owner, Review(0),
            FixtureName, CorporateHumanRole.Viewer, InitialPassword).Outcome);
        sandbox.Execute("DELETE FROM owner_audit;");
        Assert.Null(sandbox.Open().ReadReviewedAccounts(owner));
        Assert.Null(sandbox.Open().ReadOwnerAudit(owner, 10));
        Assert.Equal(CorporateHumanVaultOutcome.Unavailable, sandbox.Open().Enroll(owner, Review(1),
            "New Fixture", CorporateHumanRole.Viewer, InitialPassword).Outcome);
        byte[] before = File.ReadAllBytes(sandbox.Database);
        Assert.Equal(CorporateHumanVaultOutcome.ReviewChanged, sandbox.Open().Initialize(owner));
        Assert.Equal(before, File.ReadAllBytes(sandbox.Database));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Failed_staged_initialization_does_not_leave_or_recover_over_a_live_file(bool protectionFailure)
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        bool corporate = true;
        var protector = new AtProtection(sandbox.Protector, () =>
        {
            if (protectionFailure) throw new System.Security.Cryptography.CryptographicException("Synthetic failure");
            corporate = false;
        });
        var result = sandbox.Open(corporate: () => corporate, protector: protector).Initialize(owner);
        Assert.Equal(protectionFailure ? CorporateHumanVaultOutcome.Unavailable : CorporateHumanVaultOutcome.Denied, result);
        Assert.False(File.Exists(sandbox.Database));
        Assert.Empty(sandbox.InitializationResidue());
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
        Assert.Empty(sandbox.Open().ReadReviewedAccounts(owner)!.Accounts);
    }

    [Fact]
    public void Retired_scope_after_stage_commit_cannot_publish_the_final_file()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        int authorityChecks = 0;
        var vault = sandbox.Open(corporate: () => ++authorityChecks < 3);
        Assert.Equal(CorporateHumanVaultOutcome.Denied, vault.Initialize(owner));
        Assert.Equal(3, authorityChecks);
        Assert.False(File.Exists(sandbox.Database));
        Assert.Empty(sandbox.InitializationResidue());
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
    }

    [Fact]
    public void Concurrent_winner_is_not_replaced_by_a_prepared_stage()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        bool winnerPublished = false;
        var protector = new AtProtection(sandbox.Protector, () =>
        {
            Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
            Assert.Equal(CorporateHumanVaultOutcome.Applied,
                sandbox.Open().Enroll(owner, Review(0), FixtureName, CorporateHumanRole.Viewer, InitialPassword).Outcome);
            winnerPublished = true;
        });
        Assert.Equal(CorporateHumanVaultOutcome.ReviewChanged, sandbox.Open(protector: protector).Initialize(owner));
        Assert.True(winnerPublished);
        Assert.Empty(sandbox.InitializationResidue());
        var retained = sandbox.Open().ReadReviewedAccounts(owner)!;
        Assert.Equal(1, retained.Revision);
        Assert.Equal(FixtureName, Assert.Single(retained.Accounts).Value.DisplayName);
    }

    [Fact]
    public void Revocation_and_reset_continue_after_rotation_with_explicit_retained_audit_boundary()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        CorporateHumanAccountVault Open() => sandbox.Open(retainAuditEvents: 2);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, Open().Initialize(owner));
        var account = Open().Enroll(owner, Review(0), FixtureName, CorporateHumanRole.Viewer, InitialPassword).Account!;
        Assert.Equal(CorporateHumanVaultOutcome.Applied, Open().ChangeAccess(owner,
            Review(1), account.Id, 1, CorporateHumanRole.Operator, true).Outcome);

        var before = Open().ReadOwnerAudit(owner, 10)!;
        Assert.Equal(0, before.EarlierEventsNotRetained);
        Assert.Equal(new long[] { 2, 1 }, before.Entries.Select(row => row.Revision));
        var revoked = Open().Revoke(owner, Review(2), account.Id, 2);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, revoked.Outcome);
        Assert.Equal(3, revoked.Account!.SessionGeneration);
        var recovered = Open().ResetCredential(owner, Review(3), account.Id, 3, RecoveredPassword);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, recovered.Outcome);
        Assert.Equal(4, recovered.Account!.SessionGeneration);

        var retained = Open().ReadOwnerAudit(owner, 10)!;
        Assert.Equal(4, retained.ThroughRevision);
        Assert.Equal(3, retained.FirstRetainedRevision);
        Assert.Equal(2, retained.EarlierEventsNotRetained);
        Assert.Equal(new long[] { 4, 3 }, retained.Entries.Select(row => row.Revision));
        Assert.Equal(new[] { CorporateHumanAuditAction.ResetCredential, CorporateHumanAuditAction.RevokeSessions },
            retained.Entries.Select(row => row.Action));
        var shortPage = Open().ReadOwnerAudit(owner, 1)!;
        Assert.Equal(2, shortPage.EarlierEventsNotRetained);
        Assert.Equal(4, Assert.Single(shortPage.Entries).Revision);
        Assert.Equal(4, Open().ReadReviewedAccounts(owner)!.Revision);
    }

    [Fact]
    public void A_failed_retention_write_does_not_partially_revoke_or_advance_the_checkpoint()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        CorporateHumanAccountVault Open() => sandbox.Open(retainAuditEvents: 1);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, Open().Initialize(owner));
        var account = Open().Enroll(owner, Review(0), FixtureName, CorporateHumanRole.Viewer, InitialPassword).Account!;
        sandbox.Execute("""
            CREATE TRIGGER fixture_abort_rotation BEFORE DELETE ON owner_audit
            BEGIN SELECT RAISE(ABORT, 'fixture retention write unavailable'); END;
            """);
        Assert.Equal(CorporateHumanVaultOutcome.Unavailable, Open().Revoke(owner, Review(1), account.Id, 1).Outcome);
        var previous = Open().ReadOwnerAudit(owner, 10)!;
        Assert.Equal(0, previous.EarlierEventsNotRetained);
        Assert.Equal(1, Assert.Single(previous.Entries).Revision);
        Assert.Equal(1, Assert.Single(Open().ReadReviewedAccounts(owner)!.Accounts).Value.SessionGeneration);
        sandbox.Execute("DROP TRIGGER fixture_abort_rotation;");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, Open().Revoke(owner, Review(1), account.Id, 1).Outcome);
        Assert.Equal(1, Open().ReadOwnerAudit(owner, 10)!.EarlierEventsNotRetained);
    }

    [Fact]
    public void Recovery_cannot_enable_an_enrolled_but_disabled_account()
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
        var account = sandbox.Open().Enroll(owner, Review(0), FixtureName, CorporateHumanRole.Viewer, InitialPassword).Account!;
        var reset = sandbox.Open().ResetCredential(owner, Review(1), account.Id, account.SessionGeneration, RecoveredPassword);
        Assert.Equal(CorporateHumanVaultOutcome.Applied, reset.Outcome);
        Assert.False(reset.Account!.Enabled);
        Assert.Equal(2, reset.Account.SessionGeneration);
        Assert.False(Assert.Single(sandbox.Open().ReadReviewedAccounts(owner)!.Accounts).Value.Enabled);
    }

    [Fact]
    public void A_vault_under_a_redirected_directory_is_neither_opened_nor_initialized()
    {
        if (OperatingSystem.IsWindows()) return; // Windows reparse/ACL acceptance is a native lane.
        using var sandbox = new Sandbox();
        using var target = new Sandbox();
        var owner = Principal("desktop");
        string redirected = sandbox.Database + ".alias";
        Directory.CreateSymbolicLink(redirected, Path.GetDirectoryName(target.Database)!);
        var aliasedVault = new CorporateHumanAccountVault(redirected, Installation, target.Protector, () => true);
        Assert.Equal(CorporateHumanVaultOutcome.Unavailable, aliasedVault.Initialize(owner));
        Assert.False(File.Exists(target.Database));
        Assert.Null(aliasedVault.ReadReviewedAccounts(owner));
    }

    [Theory]
    [InlineData("")]
    [InlineData("too short")]
    [InlineData("                 ")]
    [InlineData("control\u0000synthetic fixture")]
    public void A_refused_credential_never_advances_the_review_or_audit(string rejected)
    {
        using var sandbox = new Sandbox();
        var owner = Principal("desktop");
        Assert.Equal(CorporateHumanVaultOutcome.Applied, sandbox.Open().Initialize(owner));
        Assert.Equal(CorporateHumanVaultOutcome.InvalidCredential, sandbox.Open().Enroll(owner, Review(0),
            FixtureName, CorporateHumanRole.Viewer, rejected).Outcome);
        Assert.Equal(0, sandbox.Open().ReadReviewedAccounts(owner)!.Revision);
        Assert.Empty(sandbox.Open().ReadOwnerAudit(owner, 10)!.Entries);
    }

    private static CorporateHumanReviewStamp Review(long revision) => new(Installation, revision);

    private static HttpContext Principal(string? principal, string ip = "127.0.0.1")
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (principal is not null) ctx.Items["PaRuXOwner"] = principal;
        return ctx;
    }

    private sealed class AtProtection(ISecretProtector existing, Action callback) : ISecretProtector
    {
        public string Description => existing.Description;
        public string Protect(string purpose, string plaintext)
        {
            callback();
            return existing.Protect(purpose, plaintext);
        }
        public string? Unprotect(string purpose, string blob) => existing.Unprotect(purpose, blob);
    }

    private sealed class BeforeAudit(ISecretProtector existing, Action beforeAudit) : ISecretProtector
    {
        public string Description => existing.Description;
        public string Protect(string purpose, string plaintext)
        {
            if (purpose.Contains(":audit:", StringComparison.Ordinal)) beforeAudit();
            return existing.Protect(purpose, plaintext);
        }
        public string? Unprotect(string purpose, string blob) => existing.Unprotect(purpose, blob);
    }

    private sealed class Sandbox : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-corporate-account-vault-");

        public Sandbox()
        {
            Assert.True(PaRuX.Server.Knowledge.LocalFileProtection.RestrictToCurrentUser(_root.FullName));
        }

        public string Database => Path.Combine(_root.FullName, CorporateHumanAccountVault.FileName);
        public ISecretProtector Protector => OperatingSystem.IsWindows()
            ? new DpapiSecretProtector() : new FileKeySecretProtector(_root.FullName);
        public CorporateHumanAccountVault Open(string installation = Installation,
            Func<bool>? corporate = null, ISecretProtector? protector = null, int retainAuditEvents = 4096) =>
            new(_root.FullName, installation, protector ?? Protector, corporate ?? (() => true),
                retainAuditEvents: retainAuditEvents);
        public string[] InitializationResidue() => _root.GetFiles("*.init*").Select(file => file.Name).ToArray();

        private SqliteConnection Connect()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Database, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            db.Open();
            return db;
        }

        public void Execute(string sql)
        {
            using var db = Connect();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public (long Count, long First, long Last) ReadNamedOperationEnvelope()
        {
            using var db = Connect();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*), MIN(sequence), MAX(sequence) FROM named_operator_audit;";
            using var rows = command.ExecuteReader();
            Assert.True(rows.Read());
            return (rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2));
        }

        public JsonDocument ReadNamedOperationPayload(long sequence)
        {
            using var db = Connect();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT payload FROM named_operator_audit WHERE sequence=$sequence;";
            command.Parameters.AddWithValue("$sequence", sequence);
            string encoded = Assert.IsType<string>(command.ExecuteScalar());
            string purpose = "parux.corporate-human-accounts.v1:" + Installation + ":named-operator:"
                + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return JsonDocument.Parse(Protector.Unprotect(purpose, encoded)!);
        }

        public string ReadVerifier(string id)
        {
            using var db = Connect();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT payload FROM vault WHERE singleton=1;";
            string encoded = Assert.IsType<string>(command.ExecuteScalar());
            using var document = JsonDocument.Parse(Protector.Unprotect("parux.corporate-human-accounts.v1:" + Installation, encoded)!);
            return document.RootElement.GetProperty("Verifiers").GetProperty(id).GetString()!;
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
