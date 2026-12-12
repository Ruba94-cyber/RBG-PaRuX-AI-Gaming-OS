using System.Text.Json;
using PaRuX.Models;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicDesktopProfileTests
{
    [Theory]
    [InlineData("AUTO", true)]
    [InlineData("STANDARD", true)]
    [InlineData("UNCENSORED", false)]
    [InlineData("uncensored", false)]
    [InlineData("unexpected", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_known_compatible_preferences_admit_standard_comic_text(string? preference, bool expected)
    {
        var settings = new AppSettings { DefaultProfile = preference! };
        Assert.Equal(expected, settings.ObserveDefaultProfile().PermitsStandardComicText);
        Assert.Equal(preference, settings.DefaultProfile);
    }

    [Fact]
    public void Profile_change_and_restore_never_reuses_previous_observation()
    {
        var settings = new AppSettings();
        var original = settings.ObserveDefaultProfile();
        settings.DefaultProfile = "AUTO";
        Assert.Same(original, settings.ObserveDefaultProfile());

        settings.DefaultProfile = "UNCENSORED";
        Assert.False(settings.ObserveDefaultProfile().PermitsStandardComicText);
        settings.DefaultProfile = "AUTO";

        Assert.True(settings.ObserveDefaultProfile().PermitsStandardComicText);
        Assert.NotSame(original, settings.ObserveDefaultProfile());
        Assert.NotSame(original, new AppSettings().ObserveDefaultProfile());
    }

    [Fact]
    public void Existing_wire_setting_remains_the_only_profile_observation_persisted()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{"DefaultProfile":"UNCENSORED"}""");
        Assert.NotNull(settings);
        Assert.False(settings.ObserveDefaultProfile().PermitsStandardComicText);

        using var persisted = JsonDocument.Parse(JsonSerializer.Serialize(settings));
        var profileMembers = persisted.RootElement.EnumerateObject()
            .Where(item => item.Name.Contains("DefaultProfile", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal("UNCENSORED", Assert.Single(profileMembers).Value.GetString());
        Assert.NotSame(settings.ObserveDefaultProfile(),
            JsonSerializer.Deserialize<AppSettings>(persisted.RootElement.GetRawText())!.ObserveDefaultProfile());
    }
}
