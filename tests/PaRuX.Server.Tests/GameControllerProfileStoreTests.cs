using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameControllerProfileStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-gamepad-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_dir, "game-controller-profiles.json");
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static GamingControllerProfile Inverted()
    {
        return GamingControllerProfile.Default with
        {
            InvertLeftY = true,
            ButtonRemap = new Dictionary<ushort, ushort> { [0x1000] = 0x2000, [0x2000] = 0x1000 },   // swap A and B
        };
    }

    [Fact]
    public void A_games_own_profile_is_saved_and_survives_a_reopen()
    {
        var store = new GameControllerProfileStore(FilePath);
        Assert.Null(store.Get("steam:1"));
        Assert.Null(store.Save("steam:1", Inverted()));

        var reopened = new GameControllerProfileStore(FilePath);
        GamingControllerProfile? loaded = reopened.Get("steam:1");
        Assert.NotNull(loaded);
        Assert.True(loaded!.InvertLeftY);
        Assert.Equal(0x2000, loaded.ButtonRemap[0x1000]);
        Assert.Null(reopened.Get("steam:2"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_external_remap_edit_never_changes_the_active_profile_or_piggybacks_on_another_save(bool editInput)
    {
        const string key = "steam:1";
        var store = new GameControllerProfileStore(FilePath);
        var input = Inverted();
        Assert.Null(store.Save(key, input));
        byte[] admitted = File.ReadAllBytes(FilePath);

        var external = editInput ? input : store.Get(key)!;
        external.ButtonRemap.Clear();
        external.ButtonRemap[0x1000] = 0x4000;

        Assert.Equal(admitted, File.ReadAllBytes(FilePath));
        Assert.Equal(0x2000, store.Get(key)!.ButtonRemap[0x1000]);
        Assert.Null(store.Save("steam:2", Inverted()));
        Assert.Equal(0x2000, new GameControllerProfileStore(FilePath).Get(key)!.ButtonRemap[0x1000]);

        // The detached value is still a valid edit draft the owner can explicitly save.
        Assert.Null(store.Save(key, external));
        Assert.Equal(0x4000, store.Get(key)!.ButtonRemap[0x1000]);
        Assert.Equal(0x4000, new GameControllerProfileStore(FilePath).Get(key)!.ButtonRemap[0x1000]);
    }

    [Fact]
    public void An_invalid_profile_or_key_is_refused_and_nothing_is_stored()
    {
        var store = new GameControllerProfileStore(FilePath);
        GamingControllerProfile bad = GamingControllerProfile.Default with { LeftDeadzone = GamingControllerProfile.MaxDeadzone + 1 };
        Assert.NotNull(store.Save("steam:1", bad));
        Assert.NotNull(store.Save("", Inverted()));
        Assert.NotNull(store.Save(new string('k', GameControllerProfileStore.MaximumKeyLength + 1), Inverted()));
        Assert.NotNull(store.Save("bad\u0007key", Inverted()));
        Assert.Equal(0, store.Count);
        Assert.False(File.Exists(FilePath));
    }

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void A_key_that_cannot_round_trip_never_replaces_a_distinct_unicode_profile(int loneSurrogate)
    {
        // Build the malformed key inside the test; attribute strings cannot
        // reliably transport lone UTF-16 surrogates.
        const string existingKey = "gog:local-\uFFFD";
        string invalidKey = "gog:local-" + (char)loneSurrogate;
        var store = new GameControllerProfileStore(FilePath);
        Assert.Null(store.Save(existingKey, Inverted()));
        byte[] admitted = File.ReadAllBytes(FilePath);

        Assert.NotNull(store.Save(invalidKey, GamingControllerProfile.Default));
        Assert.Equal(admitted, File.ReadAllBytes(FilePath));
        Assert.Null(store.Get(invalidKey));
        Assert.True(new GameControllerProfileStore(FilePath).Get(existingKey)!.InvertLeftY);
    }

    [Fact]
    public void A_valid_supplementary_character_round_trips_as_the_exact_game_key()
    {
        const string key = "gog:local-\U0001F3AE";
        var store = new GameControllerProfileStore(FilePath);
        Assert.Null(store.Save(key, Inverted()));
        var reopened = new GameControllerProfileStore(FilePath);
        Assert.True(reopened.Get(key)!.InvertLeftY);
        Assert.Null(reopened.Get("gog:local-\uFFFD"));
    }

    [Fact]
    public void Remove_returns_a_game_to_the_global_profile()
    {
        var store = new GameControllerProfileStore(FilePath);
        store.Save("gog:7", Inverted());
        Assert.Equal(GameControllerProfileRemoval.Removed, store.Remove("gog:7"));
        Assert.Equal(GameControllerProfileRemoval.NotFound, store.Remove("gog:7"));
        Assert.Null(new GameControllerProfileStore(FilePath).Get("gog:7"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_blocked_profile_replacement_preserves_active_overrides_and_cleans_the_stage(bool remove)
    {
        var store = new GameControllerProfileStore(FilePath);
        Assert.Null(store.Save("gog:7", Inverted()));
        Assert.Null(store.Save("gog:8", Inverted()));
        byte[] previous = File.ReadAllBytes(FilePath);
        string previousPath = FilePath + ".fixture";
        File.Move(FilePath, previousPath);
        Directory.CreateDirectory(FilePath);
        string unrelatedTemp = FilePath + ".unrelated.tmp";
        File.WriteAllText(unrelatedTemp, "unrelated");

        if (remove)
            Assert.Equal(GameControllerProfileRemoval.StorageRefused, store.Remove("gog:7"));
        else
            Assert.NotNull(store.Save("gog:7", GamingControllerProfile.Default));

        Assert.True(store.Get("gog:7")!.InvertLeftY);
        Assert.True(store.Get("gog:8")!.InvertLeftY);
        Assert.True(Directory.Exists(FilePath));
        Assert.Equal(previous, File.ReadAllBytes(previousPath));
        Assert.Equal(unrelatedTemp, Assert.Single(Directory.GetFiles(_dir, "*.tmp")));
        Assert.Equal("unrelated", File.ReadAllText(unrelatedTemp));

        Directory.Delete(FilePath);
        File.Move(previousPath, FilePath);
        Assert.Equal(GameControllerProfileRemoval.Removed, store.Remove("gog:7"));
        Assert.Equal(GameControllerProfileRemoval.NotFound, store.Remove("gog:7"));
        var reopened = new GameControllerProfileStore(FilePath);
        Assert.Null(reopened.Get("gog:7"));
        Assert.True(reopened.Get("gog:8")!.InvertLeftY);
    }

    [Fact]
    public void The_number_of_per_game_profiles_is_bounded_but_existing_ones_can_still_change()
    {
        var store = new GameControllerProfileStore(FilePath);
        for (int i = 0; i < GameControllerProfileStore.MaximumProfiles; i++)
            Assert.Null(store.Save("g" + i, Inverted()));
        Assert.NotNull(store.Save("one-too-many", Inverted()));
        Assert.Null(store.Save("g0", GamingControllerProfile.Default));
    }

    [Fact]
    public void A_damaged_file_means_no_per_game_profiles_and_is_not_overwritten_by_reading()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ not json");
        var store = new GameControllerProfileStore(FilePath);
        Assert.Equal(0, store.Count);
        Assert.Equal("{ not json", File.ReadAllText(FilePath));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("""{"gog:7":{},"gog:7":{"InvertLeftY":true}}""")]
    [InlineData("""{"gog:7":{"InvertLeftY":false,"invertLeftY":true}}""")]
    [InlineData("""{"gog:7":{"ButtonRemap":{"4096":4096,"04096":8192}}}""")]
    [InlineData("""{"gog:7":{"FutureSetting":42}}""")]
    [InlineData("""{"gog:7":{},"gog:8":{"LeftDeadzone":99999}}""")]
    public void An_unverified_snapshot_can_never_be_replaced_by_save_or_reset(string contents)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, contents);
        var store = new GameControllerProfileStore(FilePath);
        Assert.NotNull(store.Save("gog:9", Inverted()));
        Assert.Equal(GameControllerProfileRemoval.StorageRefused, store.Remove("gog:7"));
        Assert.Equal(contents, File.ReadAllText(FilePath));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void A_mixed_snapshot_keeps_readable_overrides_active_without_dropping_the_invalid_entry()
    {
        const string contents = """{"gog:7":{"InvertLeftY":true},"gog:8":{"LeftDeadzone":99999}}""";
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, contents);
        var store = new GameControllerProfileStore(FilePath);
        Assert.True(store.Get("gog:7")!.InvertLeftY);
        Assert.Null(store.Get("gog:8"));
        Assert.NotNull(store.Save("gog:7", GamingControllerProfile.Default));
        Assert.Equal(contents, File.ReadAllText(FilePath));
    }

    [Fact]
    public void An_oversize_snapshot_is_not_read_as_empty_or_replaced()
    {
        Directory.CreateDirectory(_dir);
        using (var file = File.Create(FilePath)) file.SetLength(1024 * 1024 + 1);
        var store = new GameControllerProfileStore(FilePath);
        Assert.NotNull(store.Save("gog:7", Inverted()));
        Assert.Equal(GameControllerProfileRemoval.StorageRefused, store.Remove("gog:7"));
        Assert.Equal(1024L * 1024 + 1, new FileInfo(FilePath).Length);
    }

    [Fact]
    public void A_file_appearing_after_startup_is_preserved_instead_of_overwritten()
    {
        var stale = new GameControllerProfileStore(FilePath);
        var fresh = new GameControllerProfileStore(FilePath);
        Assert.Null(fresh.Save("gog:7", Inverted()));
        Assert.NotNull(stale.Save("gog:8", Inverted()));
        Assert.Equal(GameControllerProfileRemoval.StorageRefused, stale.Remove("gog:7"));
        Assert.True(new GameControllerProfileStore(FilePath).Get("gog:7")!.InvertLeftY);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void A_stale_instance_cannot_replace_a_changed_snapshot_but_a_reopen_can()
    {
        var store = new GameControllerProfileStore(FilePath);
        Assert.Null(store.Save("gog:7", Inverted()));
        var stale = new GameControllerProfileStore(FilePath);
        Assert.Null(store.Save("gog:8", Inverted()));
        byte[] exact = File.ReadAllBytes(FilePath);

        Assert.NotNull(stale.Save("gog:7", GamingControllerProfile.Default));
        Assert.Equal(GameControllerProfileRemoval.StorageRefused, stale.Remove("gog:7"));
        Assert.Equal(exact, File.ReadAllBytes(FilePath));
        Assert.True(stale.Get("gog:7")!.InvertLeftY);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

        var reopened = new GameControllerProfileStore(FilePath);
        Assert.Equal(GameControllerProfileRemoval.Removed, reopened.Remove("gog:7"));
        Assert.True(reopened.Get("gog:8")!.InvertLeftY);
    }

    [Fact]
    public void A_same_size_edit_with_restored_timestamp_is_not_a_matching_snapshot()
    {
        var store = new GameControllerProfileStore(FilePath);
        Assert.Null(store.Save("gog:7", Inverted()));
        string original = File.ReadAllText(FilePath);
        var timestamp = File.GetLastWriteTimeUtc(FilePath);
        string replacement = original.Replace("gog:7", "gog:8", StringComparison.Ordinal);
        Assert.NotEqual(original, replacement);
        File.WriteAllText(FilePath, replacement);
        File.SetLastWriteTimeUtc(FilePath, timestamp);

        Assert.Equal(original.Length, replacement.Length);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(FilePath));
        Assert.NotNull(store.Save("gog:7", GamingControllerProfile.Default));
        Assert.Equal(GameControllerProfileRemoval.StorageRefused, store.Remove("gog:7"));
        Assert.Equal(replacement, File.ReadAllText(FilePath));
    }

}
