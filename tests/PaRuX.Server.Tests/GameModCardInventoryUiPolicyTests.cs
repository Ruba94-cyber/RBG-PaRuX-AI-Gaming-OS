using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameModCardInventoryUiPolicyTests
{
    private const string ReceiptId = "932be441b8174ea3915bb5967bc11c32";

    [Fact]
    public void An_exact_opaque_game_id_is_escaped_once_and_emulator_and_application_cards_are_excluded()
    {
        var game = new ManualGameDto("Legacy game #4", "Fixture", "synthetic.exe");
        Assert.True(GameModCardInventoryPolicy.IsEligible(game));
        Assert.Equal("/api/v1/gaming/library/Legacy%20game%20%234/mods/drop-in",
            GameModCardInventoryPolicy.InventoryPath(game.Id));
        Assert.False(GameModCardInventoryPolicy.IsEligible(game with { Kind = ManualEntryKinds.Application }));
        Assert.False(GameModCardInventoryPolicy.IsEligible(game with { EmulatorId = "fixture" }));
        Assert.False(GameModCardInventoryPolicy.IsEligible(game with { GameFilePath = "fixture.game" }));
        Assert.Null(GameModCardInventoryPolicy.InventoryPath(" "));
        Assert.Null(GameModCardInventoryPolicy.InventoryPath("legacy/id"));
    }

    [Fact]
    public void Verified_empty_is_not_guessed_for_old_offline_error_or_unfamiliar_responses()
    {
        Assert.Equal(GameModCardState.Empty, State("verified-empty", []));
        Assert.Equal(GameModCardState.Deferred, State("gaming", []));
        Assert.Equal(GameModCardState.Unknown, State("unknown", []));
        Assert.Equal(GameModCardState.Unknown, State("new-future-state", []));
        Assert.Equal(GameModCardState.Unknown, State("available", []));
        Assert.Equal(GameModCardState.Unknown, State("verified-empty", [Receipt("installed", "none")]));
        Assert.Equal(GameModCardState.Unknown, GameModCardInventoryPolicy.State(new(GameModCardReadKind.Result)));
        Assert.Equal(GameModCardState.Unknown, GameModCardInventoryPolicy.State(new(GameModCardReadKind.Unknown)));
        Assert.Equal(GameModCardState.Offline, GameModCardInventoryPolicy.State(new(GameModCardReadKind.Offline)));
        Assert.Equal(GameModCardState.Error, GameModCardInventoryPolicy.State(new(GameModCardReadKind.Error)));
    }

    [Fact]
    public void Only_known_safe_receipt_shapes_are_a_complete_projection()
    {
        Assert.Equal(GameModCardState.Ready, State("available", [Receipt("installed", "none"), Receipt("backup-only", "staged")]));
        Assert.Equal(GameModCardState.Unknown, State("available", [Receipt("future-state", "none")]));
        Assert.Equal(GameModCardState.Unknown, State("available", [Receipt("installed", "future-archive")]));
        Assert.Equal(GameModCardState.Unknown, State("available", [Receipt("unverified", "none")]));
        Assert.Equal(GameModCardState.Unknown, State("available", [Receipt("installed", "unverified")]));
        Assert.Equal(GameModCardState.Unknown, State("available", [Receipt("installed", "none") with { ReceiptId = "not-a-receipt" }]));
    }

    [Theory]
    [InlineData(null, "Unavailable")]
    [InlineData("none", "None")]
    [InlineData("verified", "Verified")]
    [InlineData("unknown", "Unverified")]
    [InlineData("future-state", "Unverified")]
    [InlineData("", "Unverified")]
    public void Prerequisite_chain_is_opaque_and_separate_from_direct_evidence(string? chain, string expected)
    {
        var row = Receipt("installed", "none") with
        {
            DependencyState = "verified",
            TransitiveDependencyState = chain
        };
        Assert.Equal(expected, GameModCardInventoryPolicy.PrerequisiteChain(row).ToString());
        Assert.Equal("verified", row.DependencyState);
        Assert.Equal(GameModCardState.Ready, State("available", [row]));
    }

    [Fact]
    public void Replacement_close_and_hidden_view_reject_previous_completions_without_cancelling_the_new_owner()
    {
        using var requests = new GameModCardInventoryRequests();
        var first = requests.Begin();
        var firstToken = first.Token;
        Assert.True(requests.IsCurrent(first));

        var second = requests.Begin();
        Assert.True(firstToken.IsCancellationRequested);
        Assert.False(requests.IsCurrent(first));
        requests.Complete(first);
        Assert.True(requests.IsCurrent(second));

        var secondToken = second.Token;
        requests.Close();
        Assert.True(secondToken.IsCancellationRequested);
        Assert.False(requests.IsCurrent(second));
        requests.Complete(second);

        var third = requests.Begin();
        var thirdToken = third.Token;
        requests.CancelView();
        Assert.True(thirdToken.IsCancellationRequested);
        Assert.False(requests.IsCurrent(third));

        var fourth = requests.Begin();
        requests.Complete(third);
        Assert.True(requests.IsCurrent(fourth));
        requests.Complete(fourth);
        Assert.False(requests.IsCurrent(fourth));
    }

    [Fact]
    public void Desktop_card_only_reads_on_click_with_running_core_and_bounded_response()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string app = Path.Combine(root!.FullName, "src", "PaRuX.App");
        string view = File.ReadAllText(Path.Combine(app, "Views", "ManualGameLibraryView.ModInventory.cs"));
        Assert.Contains("button.Click += async (_, _) => await OpenCardModInventoryAsync", view);
        Assert.Contains("ObserveGameModsAsync(game.Id, request.Token)", view);
        Assert.Contains("_cardModRequests.IsCurrent(request)", view);
        Assert.Contains("source.Focus(FocusState.Programmatic)", view);
        Assert.Contains("row.DependencyState switch", view);
        Assert.Contains("GameModCardInventoryPolicy.PrerequisiteChain(row) switch", view);
        Assert.Contains("archive + dependencies + \"\\n\" + prerequisiteChain", view);
        Assert.DoesNotContain("row.TransitiveDependencyState", view, StringComparison.Ordinal);
        Assert.Contains("This check does not confirm that the game loads them.", view);
        Assert.Contains("Il controllo non conferma che il gioco le carichi.", view);
        string client = File.ReadAllText(Path.Combine(app, "Services", "GamingLibraryClient.cs"));
        int begin = client.IndexOf("internal async Task<GameModCardRead> ObserveGameModsAsync", StringComparison.Ordinal);
        int end = client.IndexOf("public Task<GamingCallResult<List<GameTitleDto>>>", begin, StringComparison.Ordinal);
        string read = client[begin..end];
        Assert.Contains("TryGetAuthenticatedRunningAsync(readToken)", read);
        Assert.Contains("HttpMethod.Get", read);
        Assert.Contains("LoadIntoBufferAsync(64 * 1024, readToken)", read);
        Assert.Contains("deadline.CancelAfter", read);
        Assert.DoesNotContain("Ensure", read, StringComparison.Ordinal);
    }

    private static GameModDropInCardReceiptDto Receipt(string state, string archive) =>
        new(ReceiptId, DateTime.UnixEpoch, state, archive);

    private static GameModCardState State(string state, IReadOnlyList<GameModDropInCardReceiptDto> items) =>
        GameModCardInventoryPolicy.State(new(GameModCardReadKind.Result, new(state, items)));
}
