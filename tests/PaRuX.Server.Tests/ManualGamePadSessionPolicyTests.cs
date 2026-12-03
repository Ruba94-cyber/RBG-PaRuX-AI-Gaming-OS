using System.Text.RegularExpressions;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManualGamePadSessionPolicyTests
{
    private static readonly Guid Epoch = new("f79cc64466ee47e899a176f915621381");
    private static readonly Guid OtherEpoch = new("d8b256f538114f04919eed6dd6332e2a");
    private const string FirstGame = "25d4aa0e7d3c4fa2b8b9d930d420571d", SecondGame = "5612f51faae945c29d34ace47440ebc6";

    [Theory]
    [InlineData(ManualEntryKinds.Game, false, true, GameStartStates.Verified, true, true)]
    [InlineData(ManualEntryKinds.Game, false, true, GameStartStates.Verified, false, false)]
    [InlineData(ManualEntryKinds.Game, false, true, GameStartStates.ProcessStarted, false, false)]
    [InlineData(ManualEntryKinds.Game, false, true, GameStartStates.Requested, false, false)]
    [InlineData(ManualEntryKinds.Game, false, false, GameStartStates.Verified, true, false)]
    [InlineData(ManualEntryKinds.Application, false, true, GameStartStates.Verified, true, false)]
    [InlineData(ManualEntryKinds.Game, true, true, GameStartStates.Verified, true, false)]
    [InlineData("other", false, true, GameStartStates.Verified, true, false)]
    public void Only_verified_monitored_manual_game_launch_admits_an_automatic_mapping_switch(
        string kind, bool alternate, bool launched, string proof, bool monitored, bool expected)
    {
        var result = new ManualGameLaunchResult(launched, monitored, "inert fixture") { StartState = proof };
        Assert.Equal(expected, ManualGamePadSessionPolicy.CanSwitchForManualLaunch(kind, alternate, result));
    }

    [Fact]
    public void Missing_results_and_ordinary_legacy_handoffs_cannot_admit_a_mapping()
    {
        Assert.False(ManualGamePadSessionPolicy.CanSwitchForManualLaunch(ManualEntryKinds.Game, false, null));
        Assert.False(ManualGamePadSessionPolicy.CanSwitchForManualLaunch(ManualEntryKinds.Game, false,
            new ManualGameLaunchResult(true, false, "legacy handoff")));
    }

    [Fact]
    public void Only_the_exact_newest_game_stop_allows_restoring_the_owner_default()
    {
        var fence = new ManualGamePadSessionFence(Epoch);
        var older = new ManualGamePadSessionIdentity(Epoch, 17, FirstGame);
        var newer = new ManualGamePadSessionIdentity(Epoch, 19, SecondGame);
        Assert.True(fence.TryStart(older));
        Assert.True(fence.TryStart(newer));

        Assert.False(fence.TryStop(older));
        Assert.False(fence.TryStop(newer with { CoreEpoch = OtherEpoch }));
        Assert.False(fence.TryStop(newer with { GameId = FirstGame }));
        Assert.False(fence.TryStart(older));
        Assert.Equal(newer, fence.Active);

        Assert.True(fence.TryStop(newer));
        Assert.Null(fence.Active);
        Assert.False(fence.TryStop(newer));
        Assert.False(fence.TryStart(newer));
    }

    [Fact]
    public void A_trusted_exit_arriving_before_launch_confirmation_fences_the_old_start_without_clearing_another_game()
    {
        var fence = new ManualGamePadSessionFence(Epoch);
        var current = new ManualGamePadSessionIdentity(Epoch, 21, FirstGame);
        var exited = new ManualGamePadSessionIdentity(Epoch, 22, SecondGame);
        Assert.True(fence.TryStart(current));
        Assert.False(fence.TryStop(exited));
        Assert.False(fence.TryStart(exited));
        Assert.Equal(current, fence.Active);
        Assert.True(fence.TryStop(current));

        Assert.False(fence.TryStart(new ManualGamePadSessionIdentity(Epoch, 23, "steam:title-key")));
        Assert.False(fence.TryStart(exited with { CoreEpoch = OtherEpoch, Version = 99 }));
        Assert.False(fence.TryStop(exited with { CoreEpoch = OtherEpoch, Version = 99 }));
        Assert.True(fence.TryStart(exited with { Version = 23 }));
    }

    [Fact]
    public void Actual_manual_launch_source_has_one_profile_call_behind_verified_admission_and_no_store_handoff_call()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        const string prefix = "VirtualPadActivationController.Current.NotifyGameStartedAsync(";
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ManualGameLibraryView.Launch.cs"));
        Assert.DoesNotContain("NotifyStoreGameStarted", view, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(view, Regex.Escape(prefix)));
        Assert.Matches(
            @"ManualGamePadSessionPolicy\.CanSwitchForManualLaunch\(game\.Kind, alternate is not null, launch\)\s*&&\s*" +
            @"launch\.ManualPadSession is \{ \} pad && pad\.Identity\?\.GameId == game\.Id\)\s*_" +
            @"\s*=\s*" + Regex.Escape(prefix + "pad)"), view);
        Assert.Contains("Return to AI manually", view, StringComparison.Ordinal);
    }
}
