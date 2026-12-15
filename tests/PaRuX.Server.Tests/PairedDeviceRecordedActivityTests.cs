using System.Globalization;
using System.Reflection;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PairedDeviceRecordedActivityTests
{
    private static readonly DateTime Created = new(2026, 12, 14, 14, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Last = Created.AddMinutes(10);
    private static readonly DateTime Observed = Last.AddMinutes(10);

    [Theory]
    [InlineData(false, "en-US", "Last recorded activity: ")]
    [InlineData(true, "it-IT", "Ultima attività registrata: ")]
    public void Reports_the_recorded_local_time_for_a_coherent_utc_value(bool italian, string language, string label)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        Assert.Equal(label + Last.ToLocalTime().ToString("g", culture),
            Describe(new() { CreatedUtc = Created, LastSeenUtc = Last, Expired = true }, Observed, culture, italian));
    }

    [Theory]
    [InlineData(false, "No recorded activity", "No recorded activity after pairing")]
    [InlineData(true, "Nessuna attività registrata", "Nessuna attività registrata dopo l’abbinamento")]
    public void Absence_and_the_initial_sliding_clock_are_not_device_use_evidence(bool italian, string missing, string initial)
    {
        Assert.Equal(missing, Describe(new() { CreatedUtc = Created }, Observed, CultureInfo.InvariantCulture, italian));
        Assert.Equal(initial, Describe(new() { CreatedUtc = Created, LastSeenUtc = Created }, Observed,
            CultureInfo.InvariantCulture, italian));
    }

    [Theory]
    [InlineData("nonutc")]
    [InlineData("default-last")]
    [InlineData("missing-created")]
    [InlineData("invalid-created")]
    [InlineData("future")]
    [InlineData("before-created")]
    [InlineData("invalid-observation")]
    public void Malformed_or_contradictory_record_never_shows_a_fabricated_date(string kind)
    {
        var device = new PairedDeviceInfo { CreatedUtc = Created, LastSeenUtc = Last };
        var now = Observed;
        switch (kind)
        {
            case "nonutc": device.LastSeenUtc = DateTime.SpecifyKind(Last, DateTimeKind.Unspecified); break;
            case "default-last": device.LastSeenUtc = DateTime.SpecifyKind(default, DateTimeKind.Utc); break;
            case "missing-created": device.CreatedUtc = default; break;
            case "invalid-created": device.CreatedUtc = DateTime.SpecifyKind(Created, DateTimeKind.Local); break;
            case "future": device.LastSeenUtc = Observed.AddSeconds(1); break;
            case "before-created": device.LastSeenUtc = Created.AddTicks(-1); break;
            case "invalid-observation": now = DateTime.SpecifyKind(Observed, DateTimeKind.Unspecified); break;
        }
        Assert.Equal("Recorded activity time unavailable", Describe(device, now, CultureInfo.InvariantCulture, false));
        Assert.Equal("Ora dell’attività registrata non disponibile", Describe(device, now, CultureInfo.InvariantCulture, true));
    }

    [Fact]
    public void Both_owner_lists_use_the_same_localized_historical_label_without_moving_permission_checks()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string path) => File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", path));
        var roles = Read("SettingsView.OwnerRecords.cs");
        int inventory = roles.IndexOf("MatchesCorporateRoleInventory(remote.Devices, policy, roles)", StringComparison.Ordinal);
        int activity = roles.IndexOf("DescribeRecordedActivity(device, deviceActivityObservedUtc", StringComparison.Ordinal);
        int edit = roles.IndexOf("BindActiveCorporateRoleControls(", activity > 0 ? activity : 0, StringComparison.Ordinal);
        Assert.True(inventory >= 0 && activity > inventory && edit > activity);
        string paired = Read("SettingsView.xaml.cs");
        int render = paired.IndexOf("private void RenderPairedDevices", StringComparison.Ordinal);
        string scope = paired[render..paired.IndexOf("private static string DescribeFirewallNeed", render, StringComparison.Ordinal)];
        Assert.Contains("DescribeRecordedActivity(device, deviceActivityObservedUtc", scope);
        Assert.DoesNotContain("Never connected", scope);
        Assert.Contains("PairedDeviceExpiryNotice(device.Expired)", scope);
    }

    private static string Describe(PairedDeviceInfo device, DateTime now, CultureInfo culture, bool italian)
    {
        var method = typeof(PairedDeviceInventoryText).GetMethod("DescribeRecordedActivity", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(null, [device, now, culture, italian]));
    }
}
