using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateReviewedActiveRoleCommitTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-active-role-").FullName;
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("none")]
    [InlineData("revoked")]
    [InlineData("same-id-repaired")]
    [InlineData("same-timestamp-replaced")]
    [InlineData("expiry")]
    [InlineData("same-role-aba")]
    [InlineData("now-explicit-block")]
    public void The_committed_role_belongs_to_the_exact_reviewed_active_pair_and_prior_rule(string change)
    {
        DateTime clock = Now;
        var remote = new RemoteAccessService(Path.Combine(_root, "devices.json"), () => clock,
            _ => throw new InvalidOperationException("No adapter enumeration"),
            () => throw new InvalidOperationException("No certificate read"));
        string policy = Path.Combine(_root, "roles.json");
        var audit = new List<string>();
        var store = new PrincipalRoleStore(policy, true, recordAudit: (action, _, _) => audit.Add(action));
        string id = Guid.NewGuid().ToString("N");
        string principal = "device:" + id;
        DateTime created = Now.AddDays(-1);
        RemoteAccessService.PairedDevice Device(DateTime at, char token = '1') =>
            new() { Id = id, Name = "synthetic pairing", CreatedUtc = at, TokenHash = new string(token, 64) };
        remote.ImportDevicesForBackup([Device(created)]);
        if (change == "same-role-aba") Assert.Null(store.SetAsDesktopOwner(principal, PrincipalRoles.Viewer));
        var review = new CorporateDeviceAccessReview(Guid.NewGuid().ToString("N"), id, created);
        var observed = Assert.IsType<CorporateDeviceAccessExplanation>(store.ReviewCorporateDeviceAccess(remote, review));
        var request = new SetReviewedCorporateDeviceRoleRequest(review, observed.PairingRevision, observed.Decision,
            observed.RoleRevision, PrincipalRoles.Operator);
        switch (change)
        {
            case "revoked": Assert.True(remote.Revoke(id)); break;
            case "same-id-repaired": remote.ImportDevicesForBackup([Device(created.AddSeconds(1))]); break;
            case "same-timestamp-replaced": remote.ImportDevicesForBackup([Device(created, '2')]); break;
            case "expiry": clock = Now.AddDays(100); break;
            case "same-role-aba":
                Assert.Null(store.SetAsDesktopOwner(principal, PrincipalRoles.Blocked));
                Assert.Null(store.SetAsDesktopOwner(principal, PrincipalRoles.Viewer));
                break;
            case "now-explicit-block": Assert.Null(store.SetAsDesktopOwner(principal, PrincipalRoles.Blocked)); break;
        }
        byte[] before = File.Exists(policy) ? File.ReadAllBytes(policy) : [];
        int auditsBefore = audit.Count;
        string? error = store.SetReviewedCorporateDeviceRole(remote, request);

        if (change == "none")
        {
            Assert.Null(error);
            Assert.Equal(PrincipalRoles.Operator, new PrincipalRoleStore(policy, true).RoleOf(principal));
            Assert.Equal(auditsBefore + 1, audit.Count);
        }
        else
        {
            Assert.Equal(PrincipalRoleStore.StaleRole, error);
            Assert.Equal(before, File.Exists(policy) ? File.ReadAllBytes(policy) : []);
            Assert.Equal(auditsBefore, audit.Count);
        }
        Assert.Single(Directory.GetFiles(_root, "devices.json"));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
