using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteImportReviewTests
{
    internal static PlayniteImportGame Game(string id = "synthetic-1") => new(
        id, "Test title", "Test platform", "program", "inert-executable", "inert-arguments",
        "inert-working-dir", "", "", false, false, 1, DateTime.UnixEpoch, "inert-cover", "");

    [Fact]
    public void Reviewed_route_verifies_before_shared_mutation_and_desktop_does_not_downgrade()
    {
        const string endpointPath = "src/PaRuX.Server/Orchestration/Gaming/PlayniteImportEndpoints.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, endpointPath))) root = root.Parent;
        Assert.NotNull(root);
        string endpoint = File.ReadAllText(Path.Combine(root.FullName, endpointPath));
        int from = endpoint.IndexOf("app.MapPost(\"/api/v1/gaming/library/playnite/import-reviewed\"", StringComparison.Ordinal);
        int to = endpoint.IndexOf("app.MapPost(\"/api/v1/gaming/library/playnite/import\"", StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from);
        string route = endpoint[from..to];
        int binding = route.IndexOf("PlayniteImportReview.Matches(games, request.Receipt)", StringComparison.Ordinal);
        Assert.True(binding >= 0 && binding < route.IndexOf("ImportGames(games, null,", StringComparison.Ordinal));
        Assert.Contains("RequireDesktopOwner()", route);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/PlayniteImportPanel.cs"));
        Assert.Contains("ImportReviewedPlayniteLibraryAsync(receipt)", view);
        Assert.DoesNotContain("ImportPlayniteLibraryAsync(", view);
        string client = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/GamingLibraryClient.cs"));
        Assert.Contains("/api/v1/gaming/library/playnite/preview-reviewed", client);
        Assert.Contains("/api/v1/gaming/library/playnite/import-reviewed", client);

    }

    [Fact]
    public void Desktop_keeps_entire_bounded_preview_reachable_without_a_truncated_review()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteImportPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("games.Count > PlayniteReviewedLibraryPreview.MaximumGames", view);
        Assert.Contains("PageSize = 60", view);
        Assert.Contains("Showing games {start + 1}–{end} of {_previewRows.Length}", view);
        Assert.Contains("MovePage(-1)", view);
        Assert.Contains("MovePage(1)", view);
        Assert.Contains("Import all {importable} importable games", view);
        Assert.DoesNotContain(".Take(60)", view);
    }

    [Fact]
    public void Same_order_and_eligible_rows_match_without_binding_unimportable_changes()
    {
        var one = Game();
        var two = Game("synthetic-2");
        string? receipt = PlayniteImportReview.Create([one, two]);
        Assert.True(PlayniteReviewedImportRequest.IsCanonicalReceipt(receipt));
        Assert.True(PlayniteImportReview.Matches([one with { }, two with { }], receipt));
        Assert.True(PlayniteImportReview.Matches([one, Game("unimportable") with { SkipReason = "unsupported" }, two], receipt));
        Assert.False(PlayniteImportReview.Matches([two, one], receipt));
    }

    [Theory]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("became-eligible")]
    [InlineData("became-ineligible")]
    [InlineData("id")]
    [InlineData("name")]
    [InlineData("platform")]
    [InlineData("kind")]
    [InlineData("executable")]
    [InlineData("arguments")]
    [InlineData("working-directory")]
    [InlineData("emulator")]
    [InlineData("game-file")]
    [InlineData("cover")]
    [InlineData("favorite")]
    [InlineData("hidden")]
    [InlineData("playtime")]
    [InlineData("last-played")]
    public void Changed_import_batch_cannot_reuse_the_review(string change)
    {
        var before = Game();
        string? receipt = PlayniteImportReview.Create([before]);
        PlayniteImportGame[] fresh = change switch
        {
            "added" or "became-eligible" => [before, Game("synthetic-2")],
            "removed" => [],
            "became-ineligible" => [before with { SkipReason = "unsupported" }],
            "id" => [before with { Id = "synthetic-2" }],
            "name" => [before with { Name = "new title" }],
            "platform" => [before with { Platform = "new platform" }],
            "kind" => [before with { Kind = "emulator" }],
            "executable" => [before with { ExecutablePath = "different inert executable" }],
            "arguments" => [before with { Arguments = "different inert arguments" }],
            "working-directory" => [before with { WorkingDirectory = "different inert folder" }],
            "emulator" => [before with { EmulatorId = "different inert emulator" }],
            "game-file" => [before with { GameFilePath = "different inert game file" }],
            "cover" => [before with { CoverPath = "different inert cover" }],
            "favorite" => [before with { Favorite = true }],
            "hidden" => [before with { Hidden = true }],
            "playtime" => [before with { PlaySeconds = 2 }],
            _ => [before with { LastPlayedUtc = DateTime.UnixEpoch.AddMinutes(1) }]
        };
        Assert.False(PlayniteImportReview.Matches(fresh, receipt));
    }

    [Fact]
    public void Unreviewable_identifiers_payloads_and_receipt_shapes_fail_closed()
    {
        var one = Game();
        Assert.Null(PlayniteImportReview.Create([one, Game(one.Id.ToUpperInvariant())]));
        Assert.Null(PlayniteImportReview.Create([one with { Id = "" }]));
        Assert.Null(PlayniteImportReview.Create([one with { Arguments = new string('x', 4 * 1024 * 1024 + 1) }]));
        Assert.Null(PlayniteImportReview.Create([one with { Arguments = "\uD800" }]));
        Assert.False(PlayniteImportReview.Matches([one], null));
        Assert.False(PlayniteImportReview.Matches([one], new string('A', 64)));
        Assert.False(PlayniteImportReview.Matches([one], new string('a', 65)));
    }
}
