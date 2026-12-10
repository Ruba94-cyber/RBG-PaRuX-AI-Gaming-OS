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
}
