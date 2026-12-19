using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateHumanAccountRegistryTests
{
    private const string Installation = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string First = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Second = "cccccccccccccccccccccccccccccccc";
    private static CorporateHumanAccount Row(string id = First, string label = "Fixture Alpha",
        CorporateHumanRole role = CorporateHumanRole.Viewer, long generation = 1) =>
        new(id, label, role, true, generation);

    [Fact]
    public void Default_record_formatting_does_not_expose_display_name_or_account_id()
    {
        CorporateHumanAccount account = Row(label: "Private Fixture Label");
        Assert.Equal("CorporateHumanAccount", account.ToString());
        Assert.DoesNotContain(account.DisplayName, account.ToString());
        Assert.DoesNotContain(account.Id, account.ToString());
    }

    [Fact]
    public void Takes_an_independent_read_only_snapshot_without_assigning_owner_authority()
    {
        CorporateHumanAccount?[] rows = [Row()];
        var registry = Assert.IsType<CorporateHumanAccountRegistry>(
            CorporateHumanAccountRegistry.TryCreate(Installation, 0, rows));
        rows[0] = Row(Second);
        Assert.Equal(0, registry.Revision);
        Assert.Equal(Installation, registry.InstallationId);
        Assert.Equal(First, Assert.Single(registry.Accounts).Value.Id);
        Assert.Equal(CorporateHumanRole.Viewer, registry.Accounts[First].Role);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, CorporateHumanAccount>)registry.Accounts).Clear());
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" Leading")]
    [InlineData("Trailing ")]
    [InlineData("Embedded\u0085break")]
    [InlineData("Zero\u200bwidth")]
    [InlineData("Bidi\u202edirection")]
    [InlineData("Cafe\u0301")]
    public void Refuses_noncanonical_labels(string name) =>
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(label: name)]));

    [Fact]
    public void Accepts_canonical_unicode_but_refuses_case_aliased_duplicate_display_names()
    {
        Assert.NotNull(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(label: "Café"), Row(Second, "其他")]));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(label: "Café"), Row(Second, "CAFÉ")]));
    }

    [Fact]
    public void Refuses_unbounded_mixed_or_ambiguous_snapshot()
    {
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, -1, []));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(label: "Broken\ud800")]));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, null));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [null]));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(), Row(label: "Different")]));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(generation: 0)]));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(role: (CorporateHumanRole)0)]));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(role: (CorporateHumanRole)3)]));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0,
            [Row(label: new string('x', CorporateHumanAccountRegistry.MaximumDisplayNameCharacters + 1))]));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0,
            Enumerable.Range(1, CorporateHumanAccountRegistry.MaximumAccounts + 1).Select(i => Row()).ToArray()));
    }

    [Theory]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaa-aaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("device:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Rejects_noncanonical_identity_in_either_lane(string identity)
    {
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(identity, 0, []));
        Assert.Null(CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(identity)]));
    }

    [Fact]
    public void Revocation_changes_only_the_exact_account_and_prevents_replaying_stale_revision()
    {
        var before = CorporateHumanAccountRegistry.TryCreate(Installation, 7,
            [Row(generation: 3), Row(Second, "Fixture Beta", CorporateHumanRole.Operator, 4)])!;
        Assert.Null(before.RevokeSessions(Second, 7, First, 3));
        Assert.Null(before.RevokeSessions(Installation, 6, First, 3));
        Assert.Null(before.RevokeSessions(Installation, 7, First, 2));
        Assert.Null(before.RevokeSessions(Installation, 7, Second.ToUpperInvariant(), 4));

        var (next, receipt) = before.RevokeSessions(Installation, 7, First, 3)!.Value;
        Assert.Equal(new CorporateSessionRevocation(Installation, First, 8, 3, 4), receipt);
        Assert.Equal(8, next.Revision);
        Assert.Equal(before.Accounts[First] with { SessionGeneration = 4 }, next.Accounts[First]);
        Assert.Same(before.Accounts[Second], next.Accounts[Second]);
        Assert.Equal(3, before.Accounts[First].SessionGeneration);
        Assert.Null(next.RevokeSessions(Installation, 7, First, 3));
    }

    [Fact]
    public void A_full_counter_never_wraps_during_revocation()
    {
        var fullRegistry = CorporateHumanAccountRegistry.TryCreate(Installation, long.MaxValue, [Row()])!;
        Assert.Null(fullRegistry.RevokeSessions(Installation, long.MaxValue, First, 1));
        var fullGeneration = CorporateHumanAccountRegistry.TryCreate(Installation, 0, [Row(generation: long.MaxValue)])!;
        Assert.Null(fullGeneration.RevokeSessions(Installation, 0, First, long.MaxValue));
    }
}
