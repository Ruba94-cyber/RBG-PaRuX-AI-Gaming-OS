using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteImportedHistoryTests : IDisposable
{
    private static readonly DateTime LastPlayed = new(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-playnite-history-");
    private string StorePath => Path.Combine(_root.FullName, "titles.json");

    [Fact]
    public void Accumulated_history_above_the_session_cap_round_trips()
    {
        var store = new GameTitleStore(StorePath);
        Assert.True(store.MergePlayniteMetadata("test-title", true, true, 3600 * 200, LastPlayed));
        GameTitleState saved = new GameTitleStore(StorePath).Snapshot()["test-title"];
        Assert.Equal(3600 * 200L, saved.PlaySeconds);
        Assert.Equal(LastPlayed, saved.LastPlayedUtc);
        Assert.True(saved.Favorite);
        Assert.True(saved.Hidden);
    }

    [Fact]
    public void A_missing_import_date_cannot_become_a_new_live_session()
    {
        var store = new GameTitleStore(StorePath);
        Assert.True(store.MergePlayniteMetadata("test-title", false, false, 3600, null));
        Assert.Null(store.Snapshot()["test-title"].LastPlayedUtc);
    }

    [Fact]
    public void Known_date_without_play_duration_remains_useful()
    {
        var store = new GameTitleStore(StorePath);
        Assert.True(store.MergePlayniteMetadata("test-title", false, false, 0, LastPlayed));
        GameTitleState saved = store.Snapshot()["test-title"];
        Assert.Equal(0L, saved.PlaySeconds);
        Assert.Equal(LastPlayed, saved.LastPlayedUtc);
    }

    [Fact]
    public void Older_or_repeated_history_never_replaces_newer_state_or_adds_the_total_again()
    {
        var store = new GameTitleStore(StorePath);
        Assert.True(store.SetFavorite("test-title", true));
        Assert.True(store.SetHidden("test-title", true));
        Assert.True(store.AddSession("test-title", LastPlayed, TimeSpan.FromHours(5)));
        Assert.True(store.MergePlayniteMetadata("test-title", false, false, 18_001, LastPlayed.AddDays(-1)));
        Assert.True(new GameTitleStore(StorePath).MergePlayniteMetadata("test-title", false, false, 18_001, LastPlayed.AddDays(-1)));
        GameTitleState saved = store.Snapshot()["test-title"];
        Assert.Equal(18_001L, saved.PlaySeconds);
        Assert.Equal(LastPlayed.AddHours(5), saved.LastPlayedUtc);
        Assert.True(saved.Favorite);
        Assert.True(saved.Hidden);
    }

    [Fact]
    public void The_import_uses_the_library_restore_ceiling_without_changing_live_session_limits()
    {
        var store = new GameTitleStore(StorePath);
        Assert.True(store.MergePlayniteMetadata("test-title", false, false, long.MaxValue, LastPlayed));
        Assert.Equal(GameLibraryRestoreParser.MaxPlaySeconds, store.Snapshot()["test-title"].PlaySeconds);
        Assert.True(store.AddSession("test-title", LastPlayed, TimeSpan.FromDays(10)));
        Assert.Equal(GameLibraryRestoreParser.MaxPlaySeconds + (long)GameTitleStore.MaxSession.TotalSeconds,
            store.Snapshot()["test-title"].PlaySeconds);
    }

    [Fact]
    public void Unreadable_history_is_not_replaced()
    {
        File.WriteAllText(StorePath, "unreadable synthetic state");
        var store = new GameTitleStore(StorePath);
        Assert.False(store.MergePlayniteMetadata("test-title", false, false, 60, LastPlayed));
        Assert.Equal("unreadable synthetic state", File.ReadAllText(StorePath));
    }

    [Fact]
    public void Reviewed_import_feeds_the_source_total_and_timestamp_to_the_metadata_merge()
    {
        const string relative = "src/PaRuX.Server/Orchestration/Gaming/PlayniteImportEndpoints.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int method = source.IndexOf("private static IResult ImportGames(", StringComparison.Ordinal);
        Assert.True(method >= 0);
        string import = source[method..];
        Assert.Contains("titles.MergePlayniteMetadata(key, game.Favorite, game.Hidden, game.PlaySeconds, game.LastPlayedUtc)", import);
        Assert.DoesNotContain("titles.AddSession(", import);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
