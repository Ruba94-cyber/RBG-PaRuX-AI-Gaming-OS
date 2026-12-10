using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalDeviceBlockPolicyTests
{
    [Theory]
    [InlineData(true, true, PrincipalRoles.Blocked, null, false, true)]
    [InlineData(true, true, PrincipalRoles.Blocked, PrincipalRoles.Blocked, false, false)]
    [InlineData(true, true, PrincipalRoles.Blocked, PrincipalRoles.Viewer, false, false)]
    [InlineData(true, false, PrincipalRoles.Blocked, null, false, false)]
    [InlineData(true, true, PrincipalRoles.Blocked, null, true, false)]
    [InlineData(false, true, PrincipalRoles.Operator, null, false, false)]
    [InlineData(true, true, PrincipalRoles.Operator, null, false, false)]
    public void Pin_is_offered_only_for_an_active_implicitly_blocked_corporate_device(
        bool corporate, bool healthy, string defaultRole, string? saved, bool expired, bool expected) =>
        Assert.Equal(expected, LocalDeviceBlockPolicy.CanPin(new(corporate, healthy, defaultRole),
            saved is null ? null : new() { Role = saved }, expired));

    [Fact]
    public void Pin_success_requires_one_exact_saved_block_and_never_just_an_http_success()
    {
        const string principal = "device:synthetic";
        var exact = new PrincipalRoleEntry { PrincipalId = principal, Role = PrincipalRoles.Blocked };
        var other = new PrincipalRoleEntry { PrincipalId = "device:different", Role = PrincipalRoles.Blocked };
        var granted = new PrincipalRoleEntry { PrincipalId = principal, Role = PrincipalRoles.Viewer };
        Assert.False(LocalDeviceBlockPolicy.ConfirmsPin([], principal));
        Assert.False(LocalDeviceBlockPolicy.ConfirmsPin([other], principal));
        Assert.False(LocalDeviceBlockPolicy.ConfirmsPin([granted], principal));
        Assert.False(LocalDeviceBlockPolicy.ConfirmsPin([exact, granted], principal));
        Assert.True(LocalDeviceBlockPolicy.ConfirmsPin([exact, other], principal));
    }
    [Theory]
    [InlineData(PrincipalRoles.Operator, null, false)]
    [InlineData(PrincipalRoles.Operator, PrincipalRoles.Viewer, false)]
    [InlineData(PrincipalRoles.Operator, PrincipalRoles.Operator, true)]
    [InlineData(PrincipalRoles.Blocked, null, false)]
    [InlineData(PrincipalRoles.Blocked, PrincipalRoles.Blocked, true)]
    [InlineData(PrincipalRoles.Viewer, null, false)]
    public void Role_edit_requires_exact_returned_state_without_inferring_a_default(
        string requested, string? returned, bool confirmed)
    {
        const string principal = "device:fixture";
        PrincipalRoleEntry[] rows = returned is null ? [] : [new() { PrincipalId = principal, Role = returned }];
        Assert.Equal(confirmed, LocalDeviceBlockPolicy.ConfirmsRoleChange(rows, principal, requested));
    }

    [Fact]
    public void Stale_standard_policy_is_not_operator_proof_for_a_replacement_core()
    {
        var before = new PrincipalRolePolicyStatus(false, true, PrincipalRoles.Operator);
        var replacement = new PrincipalRolePolicyStatus(true, true, PrincipalRoles.Blocked);
        Assert.NotEqual(before.DefaultRole, replacement.DefaultRole);
        Assert.False(LocalDeviceBlockPolicy.ConfirmsRoleChange([], "device:fixture", before.DefaultRole));
    }

    [Fact]
    public void Corporate_role_edit_confirmation_does_not_use_wrong_or_duplicate_identity_rows()
    {
        const string principal = "device:fixture";
        var other = new PrincipalRoleEntry { PrincipalId = "device:other-fixture", Role = PrincipalRoles.Viewer };
        var exact = new PrincipalRoleEntry { PrincipalId = principal, Role = PrincipalRoles.Viewer };
        Assert.False(LocalDeviceBlockPolicy.ConfirmsRoleChange([other], principal, PrincipalRoles.Viewer));
        Assert.False(LocalDeviceBlockPolicy.ConfirmsRoleChange([exact, exact], principal, PrincipalRoles.Viewer));
        Assert.True(LocalDeviceBlockPolicy.ConfirmsRoleChange([other, exact], principal, PrincipalRoles.Viewer));
    }
}
