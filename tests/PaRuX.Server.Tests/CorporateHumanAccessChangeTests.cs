using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateHumanAccessChangeTests
{
    private const string Installation = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string First = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Second = "cccccccccccccccccccccccccccccccc";

    private static CorporateHumanAccountRegistry Setup(long revision = 5, long generation = 9) =>
        CorporateHumanAccountRegistry.TryCreate(Installation, revision,
            [new(First, "Fixture Alpha", CorporateHumanRole.Operator, true, generation),
             new(Second, "Fixture Beta", CorporateHumanRole.Viewer, true, 3)])!;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Changes_access_and_revokes_prior_sessions_in_one_snapshot(bool changeRole, bool disable)
    {
        var before = Setup();
        var role = changeRole ? CorporateHumanRole.Viewer : CorporateHumanRole.Operator;
        var result = before.ChangeAccess(Installation, 5, First, 9, role, !disable);
        Assert.NotNull(result);
        var (next, receipt) = result.Value;
        Assert.Equal(6, next.Revision);
        Assert.Equal(before.Accounts[Second], next.Accounts[Second]);
        Assert.Equal("Fixture Alpha", next.Accounts[First].DisplayName);
        Assert.Equal(CorporateHumanRole.Operator, before.Accounts[First].Role);
        Assert.True(before.Accounts[First].Enabled);
        Assert.Equal(9, before.Accounts[First].SessionGeneration);
        Assert.Equal(role, next.Accounts[First].Role);
        Assert.Equal(!disable, next.Accounts[First].Enabled);
        Assert.Equal(new CorporateSessionRevocation(Installation, First, 6, 9, 10), receipt);
        Assert.Equal(receipt.SessionGeneration, next.Accounts[First].SessionGeneration);
        var restored = CorporateHumanRegistryMetadataCodec.TryDecode(
            CorporateHumanRegistryMetadataCodec.Encode(next), Installation)!;
        Assert.Equal(next.Accounts[First], restored.Accounts[First]);
        Assert.Null(restored.RevokeSessions(Installation, restored.Revision, First, 9));
    }

    [Fact]
    public void Reenabling_does_not_restore_either_previous_generation()
    {
        var before = Setup();
        var disabled = before.ChangeAccess(Installation, 5, First, 9, CorporateHumanRole.Operator, false)!.Value.Registry;
        var reenabled = disabled.ChangeAccess(Installation, 6, First, 10, CorporateHumanRole.Operator, true)!.Value.Registry;
        Assert.True(reenabled.Accounts[First].Enabled);
        Assert.Equal(11, reenabled.Accounts[First].SessionGeneration);
        Assert.Null(reenabled.RevokeSessions(Installation, 7, First, 9));
        Assert.Null(reenabled.RevokeSessions(Installation, 7, First, 10));
    }

    [Fact]
    public void Refuses_no_op_unreviewed_or_unrepresentable_transitions()
    {
        var before = Setup();
        Assert.Null(before.ChangeAccess(Installation, 5, First, 9, CorporateHumanRole.Operator, true));
        Assert.Null(before.ChangeAccess(Installation, 5, First, 9, (CorporateHumanRole)3, false));
        Assert.Null(before.ChangeAccess(Second, 5, First, 9, CorporateHumanRole.Viewer, false));
        Assert.Null(before.ChangeAccess(Installation, 4, First, 9, CorporateHumanRole.Viewer, false));
        Assert.Null(before.ChangeAccess(Installation, 5, First, 8, CorporateHumanRole.Viewer, false));
        Assert.Null(before.ChangeAccess(Installation, 5, Second, 9, CorporateHumanRole.Viewer, false));
        Assert.Null(Setup(revision: long.MaxValue).ChangeAccess(
            Installation, long.MaxValue, First, 9, CorporateHumanRole.Viewer, false));
        Assert.Null(Setup(generation: long.MaxValue).ChangeAccess(
            Installation, 5, First, long.MaxValue, CorporateHumanRole.Viewer, false));
    }
}
