using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateActiveDeviceRoleEditTests
{
    private const string Id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly string PairingRevision = new('c', 32);
    private const string Principal = "device:" + Id;
    private static readonly DateTime Created = new(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    private static PairedDeviceInfo Device(string id = Id, bool expired = false, DateTime? creation = null) =>
        new() { Id = id, CreatedUtc = creation ?? Created, Expired = expired };

    private static PrincipalRoleEntry Rule(string role = PrincipalRoles.Viewer, string principal = Principal) =>
        new() { PrincipalId = principal, Role = role };

    private static PrincipalRolePolicyStatus Policy(bool corporate = true, bool healthy = true) =>
        new(corporate, healthy, PrincipalRoles.Blocked)
        {
            PairedDeviceRoles = new(0, 1, 0, 0),
            PairedDevicePolicy = new(0, 0, 0, 0)
        };

    private static CorporateActiveDeviceRoleEdit Viewer() =>
        Assert.IsType<CorporateActiveDeviceRoleEdit>(CorporateActiveDeviceRoleEdit.TryCreate(Device(), Policy(),
            null, PrincipalRoles.Viewer));

    [Theory]
    [InlineData(null, PrincipalRoles.Viewer, false, CorporateDevicePolicyDecision.DefaultBlock, CorporateDevicePolicyDecision.ExplicitViewer)]
    [InlineData(null, PrincipalRoles.Blocked, true, CorporateDevicePolicyDecision.DefaultBlock, CorporateDevicePolicyDecision.ExplicitBlock)]
    [InlineData(PrincipalRoles.Viewer, PrincipalRoles.Operator, false, CorporateDevicePolicyDecision.ExplicitViewer, CorporateDevicePolicyDecision.ExplicitOperator)]
    [InlineData(PrincipalRoles.Operator, PrincipalRoles.Blocked, false, CorporateDevicePolicyDecision.ExplicitOperator, CorporateDevicePolicyDecision.ExplicitBlock)]
    [InlineData(PrincipalRoles.Blocked, PrincipalRoles.Viewer, false, CorporateDevicePolicyDecision.ExplicitBlock, CorporateDevicePolicyDecision.ExplicitViewer)]
    public async Task Existing_owner_role_edit_checks_exact_pairing_before_and_after_the_single_conditional_write(
        string? previous, string target, bool pin, CorporateDevicePolicyDecision before, CorporateDevicePolicyDecision after)
    {
        var edit = Assert.IsType<CorporateActiveDeviceRoleEdit>(CorporateActiveDeviceRoleEdit.TryCreate(
            Device(), Policy(), previous is null ? null : Rule(previous), target, pin));
        Assert.Equal(pin, edit.IsExplicitBlockPin);
        var reads = new List<CorporateDeviceAccessReview>();
        int writes = 0;
        Assert.True(await edit.ApplyAsync(
            (review, _) =>
            {
                reads.Add(review);
                Assert.Equal(Id, review.PairingId);
                Assert.Equal(Created, review.CreatedUtc);
                Assert.True(review.IsValid());
                return Task.FromResult(new CorporateDeviceAccessExplanation(review.ReviewId, false, reads.Count == 1 ? before : after)
                { PairingRevision = PairingRevision, RoleRevision = reads.Count == 1 && previous is not null ? new string('a', 64) : null });
            },
            (request, _) =>
            {
                Assert.Single(reads);
                Assert.Equal(0, writes++);
                Assert.Equal(reads[0], request.Pairing);
                Assert.Equal(PairingRevision, request.PairingRevision);
                Assert.Equal(target, request.Role);
                Assert.Equal(before, request.ExpectedDecision);
                Assert.Equal(previous is not null ? new string('a', 64) : null, request.ExpectedRevision);
                return Task.FromResult<List<PrincipalRoleEntry>>([Rule(target), Rule(target, "device:" + Other)]);
            }, () => true, default));
        Assert.Equal(1, writes);
        Assert.Equal(2, reads.Count);
        Assert.NotEqual(reads[0].ReviewId, reads[1].ReviewId);
    }

    [Theory]
    [InlineData(false, false, CorporateDevicePolicyDecision.ExplicitBlock)]
    [InlineData(false, false, CorporateDevicePolicyDecision.ExplicitOperator)]
    [InlineData(false, false, CorporateDevicePolicyDecision.UnreadablePolicy)]
    [InlineData(false, false, CorporateDevicePolicyDecision.Unknown)]
    [InlineData(true, false, CorporateDevicePolicyDecision.DefaultBlock)]
    [InlineData(false, true, CorporateDevicePolicyDecision.DefaultBlock)]
    public async Task Changed_rule_provenance_expiry_or_foreign_review_never_writes(bool expired, bool foreign,
        CorporateDevicePolicyDecision observed) =>
        Assert.False(await Viewer().ApplyAsync(
            (review, _) => Task.FromResult(new CorporateDeviceAccessExplanation(
                foreign ? Other : review.ReviewId, expired, observed)),
            (_, _) => throw new InvalidOperationException("Stale review must not write."), () => true, default));

    [Theory]
    [InlineData(null)]
    [InlineData("unrecognized-review")]
    public async Task Legacy_or_malformed_pairing_observations_never_use_an_unconditional_write(string? revision) =>
        Assert.False(await Viewer().ApplyAsync(
            (review, _) => Task.FromResult(new CorporateDeviceAccessExplanation(
                review.ReviewId, false, CorporateDevicePolicyDecision.DefaultBlock) { PairingRevision = revision }),
            (_, _) => throw new InvalidOperationException("No fallback write."), () => true, default));

    [Theory]
    [InlineData("foreign-put")]
    [InlineData("duplicate-put")]
    [InlineData("wrong-role-put")]
    [InlineData("expired-post")]
    [InlineData("foreign-post")]
    [InlineData("changed-role-post")]
    [InlineData("post-returned-before-nonce")]
    public async Task Incomplete_mutation_and_live_readback_cannot_credit_success(string damage)
    {
        int reads = 0, writes = 0;
        string? oldNonce = null;
        Assert.False(await Viewer().ApplyAsync(
            (review, _) =>
            {
                if (++reads == 1)
                {
                    oldNonce = review.ReviewId;
                    return Task.FromResult(new CorporateDeviceAccessExplanation(review.ReviewId, false, CorporateDevicePolicyDecision.DefaultBlock) { PairingRevision = PairingRevision });
                }
                return Task.FromResult(new CorporateDeviceAccessExplanation(damage switch { "foreign-post" => Other, "post-returned-before-nonce" => oldNonce!, _ => review.ReviewId },
                    damage == "expired-post", damage == "changed-role-post"
                        ? CorporateDevicePolicyDecision.ExplicitBlock : CorporateDevicePolicyDecision.ExplicitViewer));
            },
            (_, _) =>
            {
                writes++;
                List<PrincipalRoleEntry> result = damage switch
                {
                    "foreign-put" => [Rule(principal: "device:" + Other)],
                    "duplicate-put" => [Rule(), Rule()],
                    "wrong-role-put" => [Rule(PrincipalRoles.Operator)],
                    _ => [Rule()]
                };
                return Task.FromResult(result);
            }, () => true, default));
        Assert.Equal(1, writes);
        Assert.Equal(damage.EndsWith("-put", StringComparison.Ordinal) ? 1 : 2, reads);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(2, 1, 1)]
    [InlineData(3, 2, 1)]
    public async Task Retiring_the_widget_at_every_boundary_cannot_continue_or_confirm(
        int retireAt, int expectedReads, int expectedWrites)
    {
        bool current = retireAt != 0;
        int reads = 0, writes = 0;
        Assert.False(await Viewer().ApplyAsync(
            (review, _) =>
            {
                if (++reads == 1 && retireAt == 1 || reads == 2 && retireAt == 3) current = false;
                return Task.FromResult(new CorporateDeviceAccessExplanation(review.ReviewId, false, reads == 1
                    ? CorporateDevicePolicyDecision.DefaultBlock : CorporateDevicePolicyDecision.ExplicitViewer) { PairingRevision = PairingRevision });
            },
            (_, _) =>
            {
                writes++;
                if (retireAt == 2) current = false;
                return Task.FromResult<List<PrincipalRoleEntry>>([Rule()]);
            }, () => current, default));
        Assert.Equal(expectedReads, reads);
        Assert.Equal(expectedWrites, writes);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("missing-row", false)]
    [InlineData("different-pairing", false)]
    [InlineData("replacement-generation", false)]
    [InlineData("expired", false)]
    [InlineData("duplicate-pairing", false)]
    [InlineData("duplicate-rule", false)]
    [InlineData("role-aggregate-conflict", false)]
    [InlineData("stored-aggregate-conflict", false)]
    [InlineData("missing-stored-aggregate", false)]
    [InlineData("policy-unreadable", false)]
    [InlineData("standard", false)]
    public void Fresh_inventory_has_to_confirm_the_same_active_pairing_and_both_coherent_totals(string damage, bool expected)
    {
        List<PairedDeviceInfo> devices = damage switch
        {
            "missing-row" => [],
            "different-pairing" => [Device(Other)],
            "replacement-generation" => [Device(creation: Created.AddSeconds(1))],
            "expired" => [Device(expired: true)],
            "duplicate-pairing" => [Device(), Device()],
            _ => [Device()]
        };
        List<PrincipalRoleEntry> roles = damage == "duplicate-rule" ? [Rule(), Rule()] : [Rule()];
        PrincipalRolePolicyStatus policy = damage switch
        {
            "role-aggregate-conflict" => Policy() with { PairedDeviceRoles = new(0, 0, 1, 0) },
            "stored-aggregate-conflict" => Policy() with { PairedDevicePolicy = new(1, 0, 0, 0) },
            "missing-stored-aggregate" => Policy() with { PairedDevicePolicy = null },
            "policy-unreadable" => Policy(healthy: false),
            "standard" => Policy(corporate: false),
            _ => Policy()
        };
        Assert.Equal(expected, Viewer().ConfirmsRefreshedInventory(devices, policy, roles));
    }

    [Fact]
    public void Pin_validation_distinguishes_explicit_block_from_the_same_effective_corporate_default()
    {
        var pin = Assert.IsType<CorporateActiveDeviceRoleEdit>(
            CorporateActiveDeviceRoleEdit.TryCreate(Device(), Policy(), null, PrincipalRoles.Blocked, pin: true));
        var stored = Policy() with { PairedDeviceRoles = new(0, 0, 1, 0), PairedDevicePolicy = new(1, 0, 0, 0) };
        Assert.True(pin.ConfirmsRefreshedInventory([Device()], stored, [Rule(PrincipalRoles.Blocked)]));
        Assert.False(pin.ConfirmsRefreshedInventory([Device()], stored with { PairedDevicePolicy = new(0, 1, 0, 0) },
            [Rule(PrincipalRoles.Blocked)]));
        Assert.False(pin.ConfirmsRefreshedInventory([Device()], stored with { PairedDevicePolicy = new(0, 1, 0, 0) }, []));
        Assert.Null(CorporateActiveDeviceRoleEdit.TryCreate(Device(), Policy(), Rule(PrincipalRoles.Blocked), PrincipalRoles.Blocked, pin: true));
        Assert.Null(CorporateActiveDeviceRoleEdit.TryCreate(Device(), Policy(), null, PrincipalRoles.Blocked));
        Assert.Null(CorporateActiveDeviceRoleEdit.TryCreate(Device(expired: true), Policy(), null, PrincipalRoles.Operator));
        Assert.Null(CorporateActiveDeviceRoleEdit.TryCreate(Device(creation: DateTime.SpecifyKind(Created, DateTimeKind.Local)), Policy(), null, PrincipalRoles.Operator));
        Assert.Null(CorporateActiveDeviceRoleEdit.TryCreate(Device(), Policy(), Rule(principal: "device:" + Other), PrincipalRoles.Operator));
        Assert.Null(CorporateActiveDeviceRoleEdit.TryCreate(Device(), Policy(healthy: false), null, PrincipalRoles.Operator));
        Assert.Null(CorporateActiveDeviceRoleEdit.TryCreate(Device(), Policy(corporate: false), null, PrincipalRoles.Operator));
        Assert.Null(CorporateActiveDeviceRoleEdit.TryCreate(Device(), Policy(), null, "desktop-owner"));
    }
}
