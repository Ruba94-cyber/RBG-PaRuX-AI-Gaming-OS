using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateUnpairedGrantBlockTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("parux-unpaired-grant-block-").FullName;
    private readonly List<(string Action, string Subject, string Detail)> _audit = new();
    private readonly InFlightRequestRegistry _inFlight = new();
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private string Rules => Path.Combine(_directory, "policy.json");
    private string Registry => Path.Combine(_directory, "pairing.json");
    private RemoteAccessService Remote() => new(Registry, () => Now,
        _ => throw new InvalidOperationException("No network lookup"), () => throw new InvalidOperationException("No certificate read"));
    private PrincipalRoleStore Store(bool corporate = true) => new(Rules, corporate, _inFlight,
        (action, subject, detail) => _audit.Add((action, subject, detail)));

    [Theory]
    [InlineData(PrincipalRoles.Operator)]
    [InlineData(PrincipalRoles.Viewer)]
    public void Exactly_reviewed_grant_becomes_explicit_block_and_other_rules_stay_unchanged(string grant)
    {
        var selected = Rule(grant);
        var other = Rule(PrincipalRoles.Operator);
        var alreadyBlocked = Rule(PrincipalRoles.Blocked);
        var paired = Rule(grant);
        var legacy = WithPrincipal(Rule(PrincipalRoles.Viewer), "device:legacy-label");
        WriteRules(selected, other, alreadyBlocked, paired, legacy);
        var remote = Remote();
        remote.ImportDevicesForBackup([Pair(paired.PrincipalId)]);
        var roles = Store();
        var offers = roles.CaptureUnpairedGrantOffers(remote)!;
        Assert.True(offers.IsValid());
        Assert.Equal(2, offers.Rows.Length);
        var offer = Assert.Single(offers.Rows, row => row.Fingerprint == CorporateAuditMiddleware.Actor(selected.PrincipalId)["device:".Length..]);
        Assert.DoesNotContain(selected.PrincipalId, JsonSerializer.Serialize(offers), StringComparison.Ordinal);
        byte[] registryBefore = File.ReadAllBytes(Registry);
        using var admitted = _inFlight.Begin("principal-role:" + selected.PrincipalId, CancellationToken.None);
        using var unaffected = _inFlight.Begin("principal-role:" + other.PrincipalId, CancellationToken.None);

        var review = new CorporateUnpairedGrantBlockRequest(offers.RegistryRevision, offer.RuleRevision, offer.SavedRole);
        Assert.Equal(PrincipalRoleStore.UnpairedGrantBlockOutcome.Blocked, roles.BlockReviewedUnpairedGrant(remote, review));
        Assert.False(unaffected.Token.IsCancellationRequested);
        Assert.True(admitted.Token.IsCancellationRequested);
        Assert.Equal(PrincipalRoles.Blocked, Store().List().Single(row => row.PrincipalId == selected.PrincipalId).Role);
        Assert.Equal(PrincipalRoles.Blocked, Store(corporate: false).RoleOf(selected.PrincipalId));
        Assert.Equal(PrincipalRoles.Operator, Store().RoleOf(other.PrincipalId));
        Assert.Equal(PrincipalRoles.Blocked, Store().RoleOf(alreadyBlocked.PrincipalId));
        Assert.Equal(PrincipalRoles.Viewer, Store().RoleOf(legacy.PrincipalId));
        Assert.Equal(registryBefore, File.ReadAllBytes(Registry));
        var audit = Assert.Single(_audit);
        Assert.Equal("role.set", audit.Action);
        Assert.Equal("desktop", audit.Subject);
        Assert.Equal($"target=device:{offer.Fingerprint} from={grant} to=blocked", audit.Detail);
        Assert.DoesNotContain(selected.PrincipalId, audit.Detail, StringComparison.Ordinal);
        Assert.Equal(PrincipalRoleStore.UnpairedGrantBlockOutcome.Stale, roles.BlockReviewedUnpairedGrant(remote, review));
        Assert.Single(_audit);

        static PrincipalRoleEntry WithPrincipal(PrincipalRoleEntry entry, string principal)
        {
            entry.PrincipalId = principal;
            return entry;
        }
    }

    [Fact]
    public void Replacement_pairing_retires_the_old_review_without_policy_write_or_audit()
    {
        var rule = Rule(PrincipalRoles.Operator);
        WriteRules(rule);
        var remote = Remote();
        var roles = Store();
        var review = OnlyOffer(remote, roles);
        byte[] original = File.ReadAllBytes(Rules);
        remote.ImportDevicesForBackup([Pair(rule.PrincipalId)]);
        Assert.Equal(PrincipalRoleStore.UnpairedGrantBlockOutcome.Stale, roles.BlockReviewedUnpairedGrant(remote, review));
        Assert.Equal(original, File.ReadAllBytes(Rules));
        Assert.Equal(PrincipalRoles.Operator, roles.RoleOf(rule.PrincipalId));
        Assert.Empty(_audit);
    }

    [Fact]
    public void Restored_same_role_is_a_different_rule_and_stale_offer_cannot_be_replayed()
    {
        var rule = Rule(PrincipalRoles.Viewer);
        WriteRules(rule);
        var remote = Remote();
        var roles = Store();
        var old = OnlyOffer(remote, roles);
        Assert.Null(roles.SetAsDesktopOwner(rule.PrincipalId, PrincipalRoles.Operator, PrincipalRoles.Viewer));
        Assert.Null(roles.SetAsDesktopOwner(rule.PrincipalId, PrincipalRoles.Viewer, PrincipalRoles.Operator));
        var exact = OnlyOffer(remote, roles);
        Assert.NotEqual(old.RuleRevision, exact.RuleRevision);
        byte[] current = File.ReadAllBytes(Rules);
        _audit.Clear();
        Assert.Equal(PrincipalRoleStore.UnpairedGrantBlockOutcome.Stale, roles.BlockReviewedUnpairedGrant(remote, old));
        Assert.Equal(PrincipalRoleStore.UnpairedGrantBlockOutcome.Stale, Store().BlockReviewedUnpairedGrant(remote, exact));
        Assert.Equal(current, File.ReadAllBytes(Rules));
        Assert.Empty(_audit);
    }

    [Fact]
    public void Reply_confirms_only_its_exact_durable_block_result()
    {
        var approved = new CorporateUnpairedGrantBlockRequest(Guid.NewGuid().ToString("N"), new string('a', 64), PrincipalRoles.Viewer);
        var receipt = new CorporateUnpairedGrantBlockReceipt(approved.RegistryRevision, approved.RuleRevision, PrincipalRoles.Blocked);
        Assert.True(receipt.Matches(approved));
        Assert.False((receipt with { RuleRevision = new string('b', 64) }).Matches(approved));
        Assert.False((receipt with { RegistryRevision = Guid.NewGuid().ToString("N") }).Matches(approved));
        Assert.False((receipt with { SavedRole = PrincipalRoles.Operator }).Matches(approved));
        Assert.False(receipt.Matches(approved with { ExpectedRole = PrincipalRoles.Blocked }));
    }

    private CorporateUnpairedGrantBlockRequest OnlyOffer(RemoteAccessService remote, PrincipalRoleStore roles)
    {
        var review = roles.CaptureUnpairedGrantOffers(remote)!;
        var row = Assert.Single(review.Rows);
        return new(review.RegistryRevision, row.RuleRevision, row.SavedRole);
    }

    private void WriteRules(params PrincipalRoleEntry[] rules) => File.WriteAllText(Rules, JsonSerializer.Serialize(rules));
    private static PrincipalRoleEntry Rule(string role) => new()
    {
        PrincipalId = "device:" + Guid.NewGuid().ToString("N"), Role = role, GrantedUtc = Now
    };
    private static RemoteAccessService.PairedDevice Pair(string principal) => new()
    {
        Id = principal["device:".Length..], CreatedUtc = Now.AddDays(-1),
        Name = "Synthetic fixture", TokenHash = new string('1', 64)
    };

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
