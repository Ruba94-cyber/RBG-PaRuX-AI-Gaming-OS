using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateExpiredGrantOwnerOutcomeTests
{
    [Fact]
    public async Task Owner_blocks_only_the_expired_pairs_stored_grant_and_its_existing_admissions()
    {
        const string expiredId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string otherId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string principal = "device:" + expiredId;
        const string otherPrincipal = "device:" + otherId;
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime created = now.AddDays(-100);
        string root = Directory.CreateTempSubdirectory("parux-expired-grant-block-").FullName;
        try
        {
            string registry = Path.Combine(root, "devices.json"), policy = Path.Combine(root, "roles.json");
            var remote = new RemoteAccessService(registry, () => now,
                _ => throw new InvalidOperationException("No network adapter read"),
                () => throw new InvalidOperationException("No certificate read"));
            remote.ImportDevicesForBackup([
                new RemoteAccessService.PairedDevice
                    { Id = expiredId, Name = "expired fixture", CreatedUtc = created, TokenHash = new string('1', 64) },
                new RemoteAccessService.PairedDevice
                    { Id = otherId, Name = "other fixture", CreatedUtc = now.AddDays(-1), TokenHash = new string('2', 64) }
            ]);
            byte[] originalRegistry = File.ReadAllBytes(registry);
            File.WriteAllText(policy, JsonSerializer.Serialize(new[]
            {
                new PrincipalRoleEntry { PrincipalId = principal, Role = PrincipalRoles.Viewer },
                new PrincipalRoleEntry { PrincipalId = otherPrincipal, Role = PrincipalRoles.Operator }
            }));

            var requests = new InFlightRequestRegistry();
            using var revokedLease = requests.Begin("principal-role:" + principal, default);
            using var unrelatedLease = requests.Begin("principal-role:" + otherPrincipal, default);
            var effects = new List<(string Event, string Actor, string Detail)>();
            var roles = new PrincipalRoleStore(policy, corporate: true, requests,
                (key, before, after) => effects.Add((key, before, after)));
            var target = new PairedDeviceInfo { Id = expiredId, CreatedUtc = created, Expired = true };
            PrincipalRoleEntry saved = Assert.Single(roles.List(), row => row.PrincipalId == principal);
            var plan = Assert.IsType<CorporateExpiredGrantRevocation>(
                CorporateExpiredGrantRevocation.TryCreate(target, roles.PolicyStatusForPairedDevices(remote), saved));

            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = "desktop";
            int writes = 0;
            Assert.True(await plan.BlockAsync(
                (review, _) => Task.FromResult(Assert.IsType<CorporateDeviceAccessExplanation>(
                    roles.ReviewCorporateDeviceAccess(remote, review))),
                (id, role, expected, _) =>
                {
                    writes++;
                    IResult result = ProductV2Endpoints.SetPrincipalRole(new SetPrincipalRoleRequest
                        { PrincipalId = id, Role = role, ExpectedCurrentRole = expected }, roles, context);
                    Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
                    return Task.FromResult(Assert.IsAssignableFrom<IReadOnlyList<PrincipalRoleEntry>>(
                        Assert.IsAssignableFrom<IValueHttpResult>(result).Value).ToList());
                }, () => true, default));

            Assert.Equal(1, writes);
            Assert.True(revokedLease.Token.IsCancellationRequested);
            Assert.False(unrelatedLease.Token.IsCancellationRequested);
            var audit = Assert.Single(effects);
            Assert.Equal(("role.set", "desktop"), (audit.Event, audit.Actor));
            Assert.Contains("from=viewer to=blocked", audit.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain(principal, audit.Detail, StringComparison.Ordinal);
            Assert.Equal(originalRegistry, File.ReadAllBytes(registry));
            Assert.False(remote.IsDevicePaired(expiredId));
            Assert.True(remote.IsDevicePaired(otherId));
            var reopened = new PrincipalRoleStore(policy, corporate: true, inFlight: new(), recordAudit: (_, _, _) => { });
            Assert.Equal(PrincipalRoles.Blocked, Assert.Single(reopened.List(), row => row.PrincipalId == principal).Role);
            Assert.Equal(PrincipalRoles.Operator, reopened.RoleOf(otherPrincipal));
            Assert.True(plan.ConfirmsRefreshedInventory(
                [target, new PairedDeviceInfo { Id = otherId, CreatedUtc = now.AddDays(-1), Expired = false }],
                reopened.PolicyStatusForPairedDevices(remote), reopened.List()));
        }
        finally { Directory.Delete(root, true); }
    }
}
