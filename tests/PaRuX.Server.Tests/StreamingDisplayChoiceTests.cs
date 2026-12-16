using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Pure rules for the streaming screen and mode: which TV is used, the consent gate, the known fallbacks and their order and limit.
/// Synthetic TV entries only; nothing here touches a real display.
/// </summary>
public sealed class StreamingDisplayChoiceTests
{
    private static readonly StreamingDisplayMode Hz120 = StreamingDisplayMode.Options.First(m => m.Value == "120");
    private static readonly StreamingDisplayMode Uhd = StreamingDisplayMode.Options.First(m => m.Value == "3840x2160");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Runtime_display_permission_reflects_only_a_saved_opt_in(bool persisted)
    {
        var settings = new AppSettings
        {
            StreamingScreenStableId = "A",
            StreamingModeKind = Hz120.Kind,
            StreamingModeValue = Hz120.Value,
        };
        Assert.Equal(persisted, StreamingDisplaySettings.TryCommit(settings, "A", Hz120, true, () =>
        {
            Assert.True(settings.StreamingDisplayConsent);
            return persisted;
        }));
        Assert.Equal(persisted, settings.StreamingDisplayConsent);
        var choice = StreamingDisplayChoice.Build(new[] { Tv("A") }, settings.StreamingScreenStableId,
            Hz120, settings.StreamingDisplayConsent);
        Assert.Equal(persisted, choice.AllowDisplayChange);
    }

    [Fact]
    public void Failed_new_display_choice_preserves_the_prior_tuple_without_reusing_its_consent()
    {
        var settings = new AppSettings
        {
            StreamingScreenStableId = "A", StreamingModeKind = Hz120.Kind,
            StreamingModeValue = Hz120.Value, StreamingDisplayConsent = true
        };
        Assert.False(StreamingDisplaySettings.TryCommit(settings, "B", Uhd, false, () =>
        {
            Assert.Equal("B", settings.StreamingScreenStableId);
            Assert.Equal(Uhd.Value, settings.StreamingModeValue);
            Assert.False(settings.StreamingDisplayConsent);
            return false;
        }));
        Assert.Equal(("A", Hz120.Kind, Hz120.Value, true), (settings.StreamingScreenStableId,
            settings.StreamingModeKind, settings.StreamingModeValue, settings.StreamingDisplayConsent));
        Assert.False(StreamingDisplayChoice.Build(new[] { Tv("A"), Tv("B") }, "B", Uhd,
            displayChangeConsent: false).AllowDisplayChange);
    }

    [Fact]
    public void No_mode_or_no_display_cannot_create_consent()
    {
        var settings = new AppSettings();
        Assert.True(StreamingDisplaySettings.TryCommit(settings, null, Hz120, true, () => true));
        Assert.False(settings.StreamingDisplayConsent);
        Assert.True(StreamingDisplaySettings.TryCommit(settings, "A", null, true, () => true));
        Assert.False(settings.StreamingDisplayConsent);
    }

    [Fact]
    public void Failed_explicit_revocation_keeps_the_current_session_off()
    {
        var settings = new AppSettings
        {
            StreamingScreenStableId = "A", StreamingModeKind = Hz120.Kind,
            StreamingModeValue = Hz120.Value, StreamingDisplayConsent = true
        };
        Assert.False(StreamingDisplaySettings.TryCommit(settings, "A", Hz120, false,
            () => false, revokeForSessionOnFailure: true));
        Assert.False(settings.StreamingDisplayConsent);
        Assert.Equal("A", settings.StreamingScreenStableId);
    }

    private static ConsoleTvEntry Tv(string stable, bool selected = true, string? lastDisplay = null, string? name = null) => new()
    {
        StableId = stable,
        Name = name ?? "TV " + stable,
        LastDisplayId = lastDisplay ?? (@"\\.\DISPLAY" + stable),
        Selected = selected,
        LastSeenUtc = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc),
    };

    [Fact]
    public void NoTvSelected_NoDisplayChange()
    {
        StreamingStartChoice choice = StreamingDisplayChoice.Build(Array.Empty<ConsoleTvEntry>(), null, Hz120, displayChangeConsent: true);

        Assert.False(choice.AllowDisplayChange);
        Assert.Null(choice.Display);
        Assert.Empty(choice.KnownDisplays);
    }

    [Fact]
    public void UnselectedEntries_AreIgnored()
    {
        var tvs = new List<ConsoleTvEntry?> { Tv("A", selected: false), null, Tv("", selected: true) };

        StreamingStartChoice choice = StreamingDisplayChoice.Build(tvs, "A", Hz120, displayChangeConsent: true);

        Assert.False(choice.AllowDisplayChange);
        Assert.Null(choice.Display);
        Assert.Empty(choice.KnownDisplays);
    }

    [Fact]
    public void ChosenTvWithModeAndConsent_SendsDisplayWithStableId_AndKnownExcludesChosen()
    {
        var tvs = new List<ConsoleTvEntry?> { Tv("A"), Tv("B"), Tv("C") };

        StreamingStartChoice choice = StreamingDisplayChoice.Build(tvs, "B", Hz120, displayChangeConsent: true);

        Assert.True(choice.AllowDisplayChange);
        Assert.NotNull(choice.Display);
        Assert.Equal("RefreshRate", choice.Display!.Kind);
        Assert.Equal("120", choice.Display.Value);
        Assert.Equal("B", choice.Display.StableId);
        Assert.Equal(@"\\.\DISPLAYB", choice.Display.DisplayId);
        Assert.DoesNotContain(choice.KnownDisplays, k => k.StableId == "B");
        Assert.Equal(new[] { "A", "C" }, choice.KnownDisplays.Select(k => k.StableId).ToArray());
    }

    [Fact]
    public void ResolutionMode_UsesWxHValue()
    {
        var tvs = new List<ConsoleTvEntry?> { Tv("A") };

        StreamingStartChoice choice = StreamingDisplayChoice.Build(tvs, "A", Uhd, displayChangeConsent: true);

        Assert.True(choice.AllowDisplayChange);
        Assert.Equal("Resolution", choice.Display!.Kind);
        Assert.Equal("3840x2160", choice.Display.Value);
    }

    [Theory]
    [InlineData("on")]
    [InlineData("off")]
    public void Hdr_choice_requires_consent_and_excludes_all_fallback_tvs(string value)
    {
        var mode = StreamingDisplayMode.Options.Single(m => m.Kind == "Hdr" && m.Value == value);
        var tvs = new[] { Tv("A"), Tv("B") };
        var allowed = StreamingDisplayChoice.Build(tvs, "A", mode, true);
        Assert.True(allowed.AllowDisplayChange);
        Assert.Equal("A", allowed.Display!.StableId);
        Assert.Equal(value, allowed.Display.Value);
        Assert.Empty(allowed.KnownDisplays);
        Assert.Null(StreamingDisplayChoice.Build(tvs, "A", mode, false).Display);
    }

    [Fact]
    public void ModeNull_NoDisplayChange_EvenWithConsentAndTv()
    {
        var tvs = new List<ConsoleTvEntry?> { Tv("A"), Tv("B") };

        StreamingStartChoice choice = StreamingDisplayChoice.Build(tvs, "A", mode: null, displayChangeConsent: true);

        Assert.False(choice.AllowDisplayChange);
        Assert.Null(choice.Display);
        Assert.Equal(new[] { "B" }, choice.KnownDisplays.Select(k => k.StableId).ToArray());
    }

    [Fact]
    public void NoConsent_NoDisplayChange_EvenWithTvAndMode()
    {
        var tvs = new List<ConsoleTvEntry?> { Tv("A") };

        StreamingStartChoice choice = StreamingDisplayChoice.Build(tvs, "A", Hz120, displayChangeConsent: false);

        Assert.False(choice.AllowDisplayChange);
        Assert.Null(choice.Display);
    }

    [Fact]
    public void NoChosenScreen_LeavesDisplayUnchanged_AllTvsAreFallbacksInOrder()
    {
        var tvs = new List<ConsoleTvEntry?> { Tv("C"), Tv("A"), Tv("B") };

        StreamingStartChoice choice = StreamingDisplayChoice.Build(tvs, chosenStableId: null, Hz120, displayChangeConsent: true);

        Assert.False(choice.AllowDisplayChange);
        Assert.Null(choice.Display);
        Assert.Equal(new[] { "C", "A", "B" }, choice.KnownDisplays.Select(k => k.StableId).ToArray());
    }

    [Fact]
    public void KnownDisplays_KeepOwnerOrder_AndAreCappedAtEight()
    {
        var tvs = new List<ConsoleTvEntry?>();
        for (int i = 0; i < 12; i++) tvs.Add(Tv("T" + i));

        StreamingStartChoice choice = StreamingDisplayChoice.Build(tvs, "T3", Hz120, displayChangeConsent: true);

        Assert.True(choice.AllowDisplayChange);
        Assert.Equal(8, choice.KnownDisplays.Count);
        Assert.Equal(new[] { "T0", "T1", "T2", "T4", "T5", "T6", "T7", "T8" }, choice.KnownDisplays.Select(k => k.StableId).ToArray());
    }

    [Fact]
    public void DuplicateStableIds_AreCountedOnce()
    {
        var tvs = new List<ConsoleTvEntry?> { Tv("A"), Tv("a"), Tv("B") };

        StreamingStartChoice choice = StreamingDisplayChoice.Build(tvs, "A", Hz120, displayChangeConsent: true);

        Assert.Equal(new[] { "B" }, choice.KnownDisplays.Select(k => k.StableId).ToArray());
    }

    [Fact]
    public void MissingLastDisplayId_FallsBackToStableIdAsHint()
    {
        var tvs = new List<ConsoleTvEntry?> { Tv("A", lastDisplay: "") };

        StreamingStartChoice choice = StreamingDisplayChoice.Build(tvs, "A", Hz120, displayChangeConsent: true);

        Assert.Equal("A", choice.Display!.DisplayId);
        Assert.Equal("A", choice.Display.StableId);
    }
}
