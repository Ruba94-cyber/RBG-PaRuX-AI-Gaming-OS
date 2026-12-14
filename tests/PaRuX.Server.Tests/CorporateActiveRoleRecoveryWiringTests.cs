using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateActiveRoleRecoveryWiringTests
{
    [Fact]
    public void Recorded_role_readback_after_an_unconfirmed_reply_is_not_attributed_to_the_write()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName,
            "src", "PaRuX.App", "Views", "SettingsView.ActiveCorporateRoles.cs"));
        string roles = File.ReadAllText(Path.Combine(root.FullName,
            "src", "PaRuX.App", "Views", "SettingsView.OwnerRecords.cs"));

        Assert.Contains("attemptedWrite = true;", view);
        Assert.Contains("attemptedWrite ? null : DescribeActiveCorporateRoleEdit(pin, false)", view);
        Assert.Contains("activeRoleReplyUnconfirmed: attemptedWrite && !confirmed", view);
        Assert.Contains("The save reply was not confirmed.", view);
        Assert.Contains("ConfirmsRefreshedInventory(remote.Devices, policy, roles), activeRoleReplyUnconfirmed", roles);
    }
}
