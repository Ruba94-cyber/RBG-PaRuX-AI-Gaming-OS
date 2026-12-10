using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.DesktopIntegration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalSourceReadPauseTests
{
    private const string SourceId = "fixture-calendar";
    private const string SelectedPath = "synthetic selected directory";
    private static readonly DateTime LastRead = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Pause_keeps_the_exact_selection_and_history_but_leaves_no_legacy_active_key()
    {
        var retained = Active();
        var original = retained[SourceId];
        Dictionary<string, DesktopIntegrationService.ConnectedSource>? saved = null;
        var receipt = DesktopIntegrationService.ChangeCurrentReadPolicy(
            retained, SourceId, original.Revision, true, value => saved = value);
        Assert.True(receipt!.ReadsPaused);
        Assert.Equal(SourceId, receipt.SourceId);
        Assert.NotEqual(original.Revision, receipt.SelectionRevision);
        Assert.True(retained.ContainsKey(SourceId));
        Assert.False(saved!.ContainsKey(SourceId));
        var selected = DesktopIntegrationService.GetSelection(saved, SourceId, out bool paused);
        Assert.True(paused);
        Assert.Equal(SelectedPath, selected!.Path);
        Assert.Equal(LastRead, selected.LastReadUtc);
        Assert.Equal(3, selected.LastItemCount);
        Assert.False(DesktopIntegrationService.TryRecordCurrentSelection(saved, SourceId, original, 9, null, LastRead));
        Assert.False(DesktopIntegrationService.TryRecordCurrentSelection(saved, SourceId, selected, 9, null, LastRead));
    }

    [Fact]
    public void Resume_requires_the_current_paused_identity_and_retires_the_prior_reader()
    {
        var original = Active();
        Dictionary<string, DesktopIntegrationService.ConnectedSource> paused = null!;
        var pause = DesktopIntegrationService.ChangeCurrentReadPolicy(
            original, SourceId, original[SourceId].Revision, true, next => paused = next);
        Dictionary<string, DesktopIntegrationService.ConnectedSource>? resumed = null;
        Assert.Null(DesktopIntegrationService.ChangeCurrentReadPolicy(
            paused, SourceId, original[SourceId].Revision, false, _ => throw new System.InvalidOperationException()));
        var receipt = DesktopIntegrationService.ChangeCurrentReadPolicy(
            paused, SourceId, pause!.SelectionRevision, false, next => resumed = next);
        Assert.False(receipt!.ReadsPaused);
        Assert.False(resumed!.ContainsKey(DesktopIntegrationService.PausedKey(SourceId)));
        Assert.Equal(SelectedPath, resumed[SourceId].Path);
        Assert.NotEqual(original[SourceId].Revision, resumed[SourceId].Revision);
        Assert.False(DesktopIntegrationService.TryRecordCurrentSelection(resumed, SourceId, original[SourceId], 9, null, LastRead));
        Assert.True(DesktopIntegrationService.TryRecordCurrentSelection(resumed, SourceId, resumed[SourceId], 4, null, LastRead));
    }

    [Fact]
    public void A_persistence_failure_does_not_replace_the_retained_selection()
    {
        var retained = Active();
        var original = retained[SourceId];
        Assert.Throws<IOException>(() => DesktopIntegrationService.ChangeCurrentReadPolicy(
            retained, SourceId, original.Revision, true, _ => throw new IOException("fixture")));
        Assert.Same(original, DesktopIntegrationService.GetSelection(retained, SourceId, out bool paused));
        Assert.False(paused);
    }

    [Fact]
    public void A_bare_or_stale_request_never_changes_policy_and_a_current_noop_does_not_rewrite()
    {
        var retained = Active();
        var original = retained[SourceId];
        void Unexpected(Dictionary<string, DesktopIntegrationService.ConnectedSource> _) =>
            throw new InvalidOperationException("There must be no write.");
        Assert.Null(DesktopIntegrationService.ChangeCurrentReadPolicy(retained, SourceId, Guid.Empty, true, Unexpected));
        Assert.Null(DesktopIntegrationService.ChangeCurrentReadPolicy(retained, SourceId, Guid.NewGuid(), true, Unexpected));
        Assert.Null(DesktopIntegrationService.ChangeCurrentReadPolicy(retained, "different", original.Revision, true, Unexpected));
        var noop = DesktopIntegrationService.ChangeCurrentReadPolicy(retained, SourceId, original.Revision, false, Unexpected);
        Assert.False(noop!.ReadsPaused);
        Assert.Equal(original.Revision, noop.SelectionRevision);
        Assert.Null(JsonSerializer.Deserialize<SetLocalSourceReadPolicyRequest>("{}")!.ReadsPaused);
    }

    [Fact]
    public void A_durable_paused_key_does_not_publish_a_revision_or_admit_a_duplicate_active_record()
    {
        var original = Active();
        Dictionary<string, DesktopIntegrationService.ConnectedSource> paused = null!;
        var pause = DesktopIntegrationService.ChangeCurrentReadPolicy(
            original, SourceId, original[SourceId].Revision, true, next => paused = next);
        string json = JsonSerializer.Serialize(paused);
        Assert.DoesNotContain("revision", json, StringComparison.OrdinalIgnoreCase);
        var reloaded = JsonSerializer.Deserialize<Dictionary<string, DesktopIntegrationService.ConnectedSource>>(json)!;
        Assert.False(reloaded.ContainsKey(SourceId));
        reloaded[SourceId] = new DesktopIntegrationService.ConnectedSource { Path = "synthetic legacy conflicting selection" };
        var selected = DesktopIntegrationService.GetSelection(reloaded, SourceId, out bool dormant);
        Assert.True(dormant);
        Assert.Equal(SelectedPath, selected!.Path);
        Assert.NotEqual(pause!.SelectionRevision, selected.Revision);
        Assert.False(DesktopIntegrationService.TryRecordCurrentSelection(reloaded, SourceId, reloaded[SourceId], 3, null, LastRead));
    }

    private static Dictionary<string, DesktopIntegrationService.ConnectedSource> Active() =>
        new(StringComparer.Ordinal)
        {
            [SourceId] = new() { Path = SelectedPath, LastReadUtc = LastRead, LastItemCount = 3 }
        };
}
