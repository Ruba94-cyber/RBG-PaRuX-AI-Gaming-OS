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
}
