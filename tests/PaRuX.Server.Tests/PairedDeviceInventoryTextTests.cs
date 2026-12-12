using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PairedDeviceInventoryTextTests
{
    [Theory]
    [InlineData(false, "The paired device list is not confirmed.")]
    [InlineData(true, "L’elenco dei dispositivi abbinati non è confermato.")]
    public void Missing_corporate_inventory_is_not_an_empty_device_claim(bool italian, string warning)
    {
        Assert.StartsWith(warning, PairedDeviceInventoryText.DescribeEmptyList(0, true, null, italian));
    }

    [Theory]
    [InlineData(1, 0, 0, 0)]
    [InlineData(0, 1, 0, 0)]
    [InlineData(0, 0, 1, 0)]
    [InlineData(0, 0, 0, 1)]
    public void Contradictory_snapshots_do_not_claim_absence_including_expired(int op, int viewer, int blocked, int expired)
    {
        Assert.StartsWith("The paired device list is not confirmed.",
            PairedDeviceInventoryText.DescribeEmptyList(0, true, new(op, viewer, blocked, expired), false));
    }

    [Theory]
    [InlineData(false, "Saved device rules summary unavailable.")]
    [InlineData(true, "Riepilogo delle regole salvate non disponibile.")]
    public void An_older_response_does_not_imply_zero_saved_rules(bool italian, string expected)
    {
        var policy = System.Text.Json.JsonSerializer.Deserialize<PrincipalRolePolicyStatus>(
            """{"Corporate":true,"StoreHealthy":true,"DefaultRole":"blocked"}""");
        Assert.Equal(expected, PairedDeviceInventoryText.DescribeStoredRules(policy!.PairedDevicePolicy, italian));
    }

    [Theory]
    [InlineData(false, "explicitly blocked 1", "blocked by default 2", "without a pairing: 4", "do not indicate active connections")]
    [InlineData(true, "blocco esplicito 1", "blocco predefinito 2", "senza abbinamento: 4", "non indicano connessioni attive")]
    public void Saved_rule_summary_distinguishes_policy_from_activity(bool italian, string explicitlyBlocked,
        string defaultBlocked, string orphaned, string caveat)
    {
        string summary = PairedDeviceInventoryText.DescribeStoredRules(new(1, 2, 3, 4), italian);
        Assert.Contains(explicitlyBlocked, summary);
        Assert.Contains(defaultBlocked, summary);
        Assert.Contains(": 3.", summary);
        Assert.Contains(orphaned, summary);
        Assert.Contains(caveat, summary);
    }

    [Fact]
    public void Known_empty_corporate_and_existing_standard_views_can_still_say_none()
    {
        Assert.Equal("No paired devices.", PairedDeviceInventoryText.DescribeEmptyList(0, true, new(0, 0, 0, 0), false));
        Assert.Equal("Nessun dispositivo abbinato.", PairedDeviceInventoryText.DescribeEmptyList(0, false, null, true));
        Assert.Null(PairedDeviceInventoryText.DescribeEmptyList(1, true, new(1, 0, 0, 0), false));
    }

    [Fact]
    public void Corporate_compares_each_role_and_expiry_not_only_the_total()
    {
        PairedDeviceInfo[] devices = [Device(), Device(), Device(expired: true)];
        PrincipalRoleEntry[] roles = [
            Role(devices[0], PrincipalRoles.Operator),
            Role(devices[2], PrincipalRoles.Viewer),
            new() { PrincipalId = "web:fixture", Role = PrincipalRoles.Viewer }
        ];
        Assert.True(PairedDeviceInventoryText.MatchesCorporateRoleInventory(devices, Corporate(new(1, 0, 1, 1)), roles));
        Assert.False(PairedDeviceInventoryText.MatchesCorporateRoleInventory(devices, Corporate(new(0, 1, 1, 1)), roles));
        Assert.False(PairedDeviceInventoryText.MatchesCorporateRoleInventory(devices, Corporate(new(1, 0, 2, 0)), roles));
        Assert.False(PairedDeviceInventoryText.MatchesCorporateRoleInventory(devices, Corporate(new(1, 0, 2, 1)), roles));
    }

    [Fact]
    public void Missing_or_ambiguous_corporate_inventory_does_not_authorize_row_controls()
    {
        PairedDeviceInfo device = Device();
        Assert.False(PairedDeviceInventoryText.MatchesCorporateRoleInventory([device], Corporate(null), []));
        Assert.False(PairedDeviceInventoryText.MatchesCorporateRoleInventory([device, device], Corporate(new(0, 0, 2, 0)), []));
        Assert.False(PairedDeviceInventoryText.MatchesCorporateRoleInventory([new()], Corporate(new(0, 0, 1, 0)), []));
        Assert.False(PairedDeviceInventoryText.MatchesCorporateRoleInventory([device], Corporate(new(0, 0, 1, 0)),
            [Role(device, PrincipalRoles.Blocked), Role(device, PrincipalRoles.Blocked)]));
    }

    [Fact]
    public void Confirmed_empty_standard_compatibility_and_unreadable_corporate_are_distinct()
    {
        PairedDeviceInfo device = Device();
        Assert.True(PairedDeviceInventoryText.MatchesCorporateRoleInventory([], Corporate(new(0, 0, 0, 0)), []));
        Assert.True(PairedDeviceInventoryText.MatchesCorporateRoleInventory([device],
            new(false, true, PrincipalRoles.Operator), []));
        Assert.True(PairedDeviceInventoryText.MatchesCorporateRoleInventory([device],
            Corporate(new(0, 0, 1, 0), healthy: false), [Role(device, PrincipalRoles.Operator)]));
        Assert.False(PairedDeviceInventoryText.MatchesCorporateRoleInventory([device],
            Corporate(new(1, 0, 0, 0), healthy: false), [Role(device, PrincipalRoles.Operator)]));
    }

    [Fact]
    public void Owner_view_returns_before_constructing_edit_controls_if_corporate_reads_disagree()
    {
        string path = Path.Combine("src", "PaRuX.App", "Views", "SettingsView.OwnerRecords.cs");
        string source = ReadViewSource(path);
        string guard = "if (!PairedDeviceInventoryText.MatchesCorporateRoleInventory(remote.Devices, policy, roles))";
        int start = source.IndexOf(guard, StringComparison.Ordinal);
        Assert.True(start > source.IndexOf("ListRolesAsync", StringComparison.Ordinal));
        int choice = source.IndexOf("var choice = new ComboBox", start, StringComparison.Ordinal);
        Assert.True(choice > start);
        Assert.Contains("return;", source[start..choice], StringComparison.Ordinal);
    }

    private static string ReadViewSource(string path)
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            for (DirectoryInfo? directory = new(start); directory is not null; directory = directory.Parent)
            {
                string candidate = Path.Combine(directory.FullName, path);
                if (File.Exists(candidate)) return File.ReadAllText(candidate);
            }
        throw new FileNotFoundException("Cannot locate the owner settings source.", path);
    }

    private static PrincipalRolePolicyStatus Corporate(PairedDeviceRoleSummary? summary, bool healthy = true) =>
        new(true, healthy, PrincipalRoles.Blocked) { PairedDeviceRoles = summary };

    private static PairedDeviceInfo Device(bool expired = false) =>
        new() { Id = Guid.NewGuid().ToString("N"), Expired = expired };

    private static PrincipalRoleEntry Role(PairedDeviceInfo device, string role) =>
        new() { PrincipalId = "device:" + device.Id, Role = role };
}
