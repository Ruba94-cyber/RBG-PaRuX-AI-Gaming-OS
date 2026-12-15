using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateActiveRoleRecoveryWiringTests
{
    [Fact]
    public void Corporate_selection_stages_the_role_and_only_explicit_apply_invokes_the_existing_write()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName,
            "src", "PaRuX.App", "Views", "SettingsView.ActiveCorporateRoles.cs"));
        string roles = File.ReadAllText(Path.Combine(root.FullName,
            "src", "PaRuX.App", "Views", "SettingsView.OwnerRecords.cs"));

        int selection = view.IndexOf("choice.SelectionChanged +=", StringComparison.Ordinal);
        int apply = view.IndexOf("apply.Click +=", StringComparison.Ordinal);
        Assert.True(selection >= 0 && apply > selection);
        Assert.Contains("apply.IsEnabled", view[selection..apply]);
        Assert.DoesNotContain("EditAsync", view[selection..apply]);
        Assert.Contains("CanApply(role)", view[apply..]);
        Assert.Contains("EditAsync(role, pin: false, origin: apply)", view[apply..]);
        Assert.Contains("active is null && choice.IsEnabled && choice.IsLoaded", view);
        Assert.Contains("isCurrentRow() && CorporateActiveDeviceRoleEdit.TryCreate", view);
        Assert.Contains("choice.IsEnabled = false;\n            apply.IsEnabled = false;", view);
        Assert.Contains("BindActiveCorporateRoleControls(choice, apply, pinBlock", roles);
        Assert.Contains("Use Apply selected role to confirm.", roles);
        Assert.Contains("SetRoleAsync(\n                                    principal, role, current, CancellationToken.None)", roles);
    }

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
