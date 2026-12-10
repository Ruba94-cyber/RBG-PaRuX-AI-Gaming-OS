using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchPhoneGrantPresenterTests
{
    private static GoalResearchSavedCollectionPresenter.PhoneGrantLines Present(string? id, bool drafts,
        PairedDeviceInfo[] devices, bool italian = false) =>
        GoalResearchSavedCollectionPresenter.PresentPhoneGrant(new(id, drafts),
            new RemoteAccessStatus { Devices = [.. devices] }, italian);

    [Fact]
    public void Missing_grant_does_not_claim_draft_sharing_even_with_a_stale_flag()
    {
        var lines = Present(null, true, [new() { Id = "unrelated" }]);
        Assert.Equal("No phone grant is saved.", lines.Pairing);
        Assert.Equal("No draft sharing is configured.", lines.DraftPreference);
    }

    [Fact]
    public void Exact_active_inventory_reports_listing_and_safe_saved_name_but_not_authority_or_id()
    {
        var lines = Present("synthetic-exact-id", false,
            [new() { Id = "synthetic-exact-id", Name = "Workshop phone", Expired = false }]);
        Assert.Equal("Saved phone grant: matching pairing is listed and not expired. Recorded name: Workshop phone", lines.Pairing);
        Assert.Equal("Saved preference: do not include generated drafts.", lines.DraftPreference);
        Assert.DoesNotContain("synthetic", lines.ToString());
    }

    [Fact]
    public void Unsafe_saved_name_is_omitted_without_changing_pairing_status()
    {
        var lines = Present("exact", false, [new() { Id = "exact", Name = "https://private-host" }]);
        Assert.Equal("Saved phone grant: matching pairing is listed and not expired.", lines.Pairing);
    }

    [Fact]
    public void Expired_grant_and_saved_draft_preference_remain_separate()
    {
        var lines = Present("synthetic-exact-id", true,
            [new() { Id = "synthetic-exact-id", Expired = true }], italian: true);
        Assert.Contains("è scaduta.", lines.Pairing);
        Assert.Contains("se l’accesso è utilizzabile", lines.DraftPreference);
    }

    [Fact]
    public void A_different_or_case_changed_pairing_cannot_explain_the_saved_grant()
    {
        var lines = Present("exact", true, [new() { Id = "EXACT" }, new() { Id = "different" }]);
        Assert.Equal("Saved phone grant: matching pairing not found.", lines.Pairing);
    }

    [Fact]
    public void Duplicate_exact_inventory_is_not_used_to_infer_pairing_availability()
    {
        var lines = Present("exact", true, [new() { Id = "exact" }, new() { Id = "exact", Expired = true }]);
        Assert.Equal("Saved phone grant: matching pairing is ambiguous.", lines.Pairing);
    }

    [Fact]
    public void Desktop_dialog_presents_the_existing_grant_and_inventory_without_a_new_request()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        Assert.Contains("PresentPhoneGrant(existing, remote,", view);
        Assert.Contains("savedGrant.Pairing", view);
        Assert.Contains("Text = savedGrant.DraftPreference", view);
        Assert.Contains("A saved grant does not confirm that the phone is connected or authorized now.", view);
    }
}
