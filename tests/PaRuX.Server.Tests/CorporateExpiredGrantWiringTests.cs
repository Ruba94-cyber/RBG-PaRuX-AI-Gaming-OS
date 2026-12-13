using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateExpiredGrantWiringTests
{
    [Fact]
    public void Corporate_expired_rows_skip_the_general_allow_grant_selector()
    {
        string rows = Read("SettingsView.OwnerRecords.cs");
        int expired = rows.IndexOf("if (policy.Corporate && device.Expired)", StringComparison.Ordinal);
        int ordinary = rows.IndexOf("var choice = new ComboBox", StringComparison.Ordinal);
        Assert.True(expired >= 0 && ordinary > expired);
        string scope = rows[expired..ordinary];
        Assert.Contains("CorporateExpiredGrantRevocation.TryCreate(device, policy, savedRole)", scope);
        Assert.Contains("BuildExpiredGrantBlockButton", scope);
        Assert.Contains("continue;", scope);
        Assert.DoesNotContain("SetRoleAsync", scope);
    }

    [Fact]
    public void Blocking_uses_the_exact_owner_flow_and_retired_control_cannot_submit_again()
    {
        string source = Read("SettingsView.ExpiredPairings.cs");
        int start = source.IndexOf("private Button BuildExpiredGrantBlockButton", StringComparison.Ordinal);
        int stop = source.IndexOf("private Button BuildExpiredPairingReviewButton", StringComparison.Ordinal);
        Assert.True(start >= 0 && stop > start);
        string flow = source[start..stop];
        Assert.Contains("block.IsEnabled = false;", flow);
        Assert.DoesNotContain("block.IsEnabled = true;", flow);
        Assert.Contains("ReferenceEquals(block.XamlRoot, root)", flow);
        Assert.Contains("_retireDeviceExplanations.Add(Retire);", flow);
        Assert.Contains("reviewed.BlockAsync(OwnerRecordsClient.Current.ReviewCorporateDeviceAsync,", flow);
        Assert.Contains("OwnerRecordsClient.Current.SetRoleAsync, IsCurrent, lifetime.Token", flow);
        Assert.Contains("if (!IsCurrent()) return;", flow);
        Assert.Contains("RefreshRolesAsync(confirmed ? null : DescribeExpiredGrantBlock(false), reviewed)", flow);
    }

    private static string Read(string file)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", file));
    }
}
