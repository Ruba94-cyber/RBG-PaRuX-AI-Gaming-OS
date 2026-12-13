using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteReviewedPreferencesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-playnite-settings-fixture-" + Guid.NewGuid().ToString("N"));
    private string SettingsPath => Path.Combine(_root, "preferences.json");

    [Fact]
    public void Delayed_launcher_preferences_do_not_reset_the_newer_owner_console_and_yield_choices()
    {
        var store = new PlayniteSettingsStore(SettingsPath);
        var before = PlayniteReviewedPreferences.Capture(store.Get());
        var first = store.SaveReviewed(new(before, before with { ConsoleStartsPlaynite = false, AiYieldEnabled = false }));
        Assert.NotNull(first.Saved);

        var stale = store.SaveReviewed(new(before, before with { ReturnToPaRuXOnClose = false }));
        Assert.True(stale.Conflict);
        Assert.Null(stale.Saved);
        var persisted = new PlayniteSettingsStore(SettingsPath).Get();
        Assert.False(persisted.ConsoleStartsPlaynite);
        Assert.False(persisted.AiYieldEnabled);
        Assert.True(persisted.ReturnToPaRuXOnClose);

        var current = PlayniteReviewedPreferences.Capture(persisted);
        var desired = current with { ReturnToPaRuXOnClose = false };
        Assert.Equal(desired, store.SaveReviewed(new(current, desired)).Saved);
        Assert.Equal(desired, PlayniteReviewedPreferences.Capture(new PlayniteSettingsStore(SettingsPath).Get()));
    }

    [Fact]
    public async Task Competing_writes_from_one_review_cannot_both_receive_a_saved_receipt()
    {
        var store = new PlayniteSettingsStore(SettingsPath);
        var before = PlayniteReviewedPreferences.Capture(store.Get());
        using var release = new ManualResetEventSlim();
        var left = Task.Run(() => { release.Wait(); return store.SaveReviewed(new(before, before with { LaunchAtStartup = true })); });
        var right = Task.Run(() => { release.Wait(); return store.SaveReviewed(new(before, before with { ReturnToPaRuXOnClose = false })); });
        release.Set();
        var replies = await Task.WhenAll(left, right);
        var saved = Assert.Single(replies.Where(r => r.Saved is not null));
        Assert.Single(replies.Where(r => r.Conflict && r.Saved is null));
        Assert.Equal(saved.Saved, PlayniteReviewedPreferences.Capture(new PlayniteSettingsStore(SettingsPath).Get()));
    }

    [Fact]
    public void Reviewed_edit_preserves_separate_skip_and_location_choices()
    {
        var store = new PlayniteSettingsStore(SettingsPath);
        var before = PlayniteReviewedPreferences.Capture(store.Get());
        Assert.True(store.SetSkipped(true));
        Assert.True(store.SetLocatedFolder("owner-managed-fixture"));
        var desired = before with { LaunchAtStartup = true };
        Assert.Equal(desired, store.SaveReviewed(new(before, desired)).Saved);

        var reopened = new PlayniteSettingsStore(SettingsPath);
        Assert.True(reopened.Get().Skipped);
        Assert.Equal("owner-managed-fixture", reopened.LocatedFolder);
        Assert.True(reopened.Get().LaunchAtStartup);
    }

    [Fact]
    public void Review_cannot_move_a_display_or_overwrite_a_newer_display_choice()
    {
        var store = new PlayniteSettingsStore(SettingsPath);
        Assert.NotNull(store.Save(new() { TargetDisplayId = "screen-original" }).Saved);
        var before = PlayniteReviewedPreferences.Capture(store.Get());
        var invalid = store.SaveReviewed(new(before, before with { TargetDisplayId = "screen-unreviewed" }));
        Assert.Null(invalid.Saved);
        Assert.False(invalid.Conflict);

        Assert.NotNull(store.Save(new() { TargetDisplayId = "screen-new" }).Saved);
        var stale = store.SaveReviewed(new(before, before with { LaunchAtStartup = true }));
        Assert.True(stale.Conflict);
        var persisted = new PlayniteSettingsStore(SettingsPath).Get();
        Assert.Equal("screen-new", persisted.TargetDisplayId);
        Assert.False(persisted.LaunchAtStartup);
    }

    [Fact]
    public void Invalid_edit_and_no_op_do_not_write_a_settings_file()
    {
        var store = new PlayniteSettingsStore(SettingsPath);
        var before = PlayniteReviewedPreferences.Capture(store.Get());
        Assert.Null(store.SaveReviewed(null).Saved);
        Assert.Null(store.SaveReviewed(new(before, before with { StartMode = "unknown" })).Saved);
        Assert.Null(store.SaveReviewed(new(before, before with { FallbackWithoutDisplay = "unknown" })).Saved);
        Assert.Equal(before, store.SaveReviewed(new(before, before)).Saved);
        Assert.False(File.Exists(SettingsPath));
    }

    [Fact]
    public void A_partial_confirmation_cannot_deserialize_to_a_default_preferences_receipt()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PlayniteReviewedPreferences>("{}", options));
        var before = PlayniteReviewedPreferences.Capture(new PlayniteSettingsDto());
        string json = JsonSerializer.Serialize(before, options);
        Assert.Equal(before, JsonSerializer.Deserialize<PlayniteReviewedPreferences>(json, options));
        using var document = JsonDocument.Parse(json);
        var missing = document.RootElement.EnumerateObject().Where(p => p.Name != "targetDisplayId")
            .ToDictionary(p => p.Name, p => p.Value);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PlayniteReviewedPreferences>(
            JsonSerializer.Serialize(missing), options));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
