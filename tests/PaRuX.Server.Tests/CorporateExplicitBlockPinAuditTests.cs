using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateExplicitBlockPinAuditTests
{
    [Theory]
    [InlineData("device:fixture", "Paired device", "Dispositivo abbinato")]
    [InlineData("web:fixture", "Browser session", "Sessione browser")]
    public void Durable_pin_is_visible_in_both_languages_without_showing_identity(
        string principal, string englishKind, string italianKind)
    {
        WithPolicy(path =>
        {
            var log = new AuditLogService(Path.Combine(Path.GetDirectoryName(path)!, "audit.jsonl"));
            var store = new PrincipalRoleStore(path, corporate: true,
                recordAudit: (action, subject, detail) =>
                {
                    Assert.True(File.Exists(path));
                    Assert.Single(new PrincipalRoleStore(path, corporate: false).List());
                    log.Append(action, subject, detail);
                });
            Assert.Null(store.SetAsDesktopOwner(principal, PrincipalRoles.Blocked, PrincipalRoles.Blocked));
            Assert.Null(store.SetAsDesktopOwner(principal, PrincipalRoles.Blocked, PrincipalRoles.Blocked));

            var snapshot = log.ReviewRecent(ActivityLogReviewWindow.Limit);
            Assert.True(ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot));
            var entry = Assert.Single(snapshot.Recent);
            Assert.True(snapshot.Verification.Checkpointed);
            Assert.Equal("role.block.pin", entry.Action);
            Assert.Equal("desktop", entry.Subject);
            Assert.Equal("target=" + CorporateAuditMiddleware.Actor(principal), entry.Detail);
            Assert.DoesNotContain("fixture", entry.Detail);
            Assert.Equal(AuditHistoryCategory.Access, AuditHistoryCategoryClassifier.Classify(entry.Action));
            Assert.Equal(englishKind + ": explicit block saved (access unchanged)",
                RoleAuditReviewText.Format(entry, checkpointMatched: snapshot.Verification.Checkpointed, italian: false));
            Assert.Equal(italianKind + ": blocco esplicito salvato (accesso invariato)",
                RoleAuditReviewText.Format(entry, checkpointMatched: snapshot.Verification.Checkpointed, italian: true));
            Assert.Null(RoleAuditReviewText.Format(entry, checkpointMatched: false, italian: false));
        });
    }

    [Theory]
    [InlineData("device:other", "target=device:00112233445566778899aabb")]
    [InlineData("desktop", "target=device:raw-fixture")]
    [InlineData("desktop", "target=device:00112233445566778899aabb extra")]
    [InlineData("desktop", "target=device:00112233445566778899AABB")]
    public void Incorrect_owner_or_detail_cannot_display_a_pin(string subject, string detail) =>
        Assert.Null(RoleAuditReviewText.Format(
            new() { Action = "role.block.pin", Subject = subject, Detail = detail },
            checkpointMatched: true, italian: false));

    [Theory]
    [InlineData(false, "operator")]
    [InlineData(true, "viewer")]
    public void Genuine_restriction_still_records_only_an_effective_role_change(bool corporate, string former)
    {
        WithPolicy(path =>
        {
            var entries = new List<AuditEntry>();
            var store = new PrincipalRoleStore(path, corporate,
                recordAudit: (action, subject, detail) =>
                    entries.Add(new() { Action = action, Subject = subject, Detail = detail }));
            const string principal = "device:fixture";
            if (corporate) Assert.Null(store.SetAsDesktopOwner(principal, former, PrincipalRoles.Blocked));
            entries.Clear();

            Assert.Null(store.SetAsDesktopOwner(principal, PrincipalRoles.Blocked, former));
            var entry = Assert.Single(entries);
            Assert.Equal("role.set", entry.Action);
            Assert.Equal(AuditHistoryCategory.RoleChanged, AuditHistoryCategoryClassifier.Classify(entry.Action));
            Assert.EndsWith(" from=" + former + " to=blocked", entry.Detail);
        });
    }

    private static void WithPolicy(Action<string> test)
    {
        string directory = Directory.CreateTempSubdirectory("parux-role-pin-audit-").FullName;
        try { test(Path.Combine(directory, "principal-roles.json")); }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
