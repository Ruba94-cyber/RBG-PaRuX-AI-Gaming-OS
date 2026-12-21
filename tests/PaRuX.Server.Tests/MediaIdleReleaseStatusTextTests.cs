using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaIdleReleaseStatusTextTests
{
    private static readonly Guid Scope = Guid.NewGuid();
    private static readonly DateTime Observed = new(2026, 12, 15, 2, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true, false, "ComfyUI acknowledged the cache unload request.", "4B assistant exit unconfirmed.")]
    [InlineData(false, true, "ComfyUI cache unload unconfirmed.", "The 4B assistant exited.")]
    [InlineData(true, true, "ComfyUI acknowledged the cache unload request.", "The 4B assistant exited.")]
    public void Separate_recorded_acknowledgements_never_imply_vram_recovery(bool cache, bool assistant,
        string cacheExpected, string assistantExpected)
    {
        string actual = MediaIdleReleaseStatusText.Present(new(cache && assistant ? "released" : "partially-released",
            Observed, cache, assistant, Scope), false);
        Assert.StartsWith("Last idle cleanup:", actual);
        Assert.Contains(cacheExpected, actual);
        Assert.Contains(assistantExpected, actual);
        Assert.Contains("VRAM was not measured.", actual);
    }

    [Theory]
    [InlineData("released", true, false)]
    [InlineData("partially-released", true, true)]
    [InlineData("not-released", false, true)]
    [InlineData("busy", true, null)]
    [InlineData("armed", null, true)]
    [InlineData("future-state", true, true)]
    public void Contradictory_or_unknown_observation_becomes_unavailable(string state, bool? cache, bool? assistant) =>
        Assert.Equal("Idle cleanup status unavailable.",
            MediaIdleReleaseStatusText.Present(new(state, Observed, cache, assistant, Scope), false));

    [Fact]
    public void A_retired_cycle_does_not_make_positive_claims_from_raw_acknowledgements()
    {
        string actual = MediaIdleReleaseStatusText.Present(new("skipped", Observed, true, true, Scope), true);
        Assert.Contains("saltato o interrotto", actual);
        Assert.DoesNotContain("è terminato", actual);
        Assert.DoesNotContain("ha confermato", actual);
    }

    [Theory]
    [InlineData("released", false, "Recorded:")]
    [InlineData("partially-released", true, "Osservazione registrata:")]
    [InlineData("not-released", false, "Recorded:")]
    [InlineData("failed", true, "Osservazione registrata:")]
    [InlineData("skipped", true, "Osservazione registrata:")]
    public void Terminal_status_labels_the_exact_recorded_instant_without_claiming_current_residency(
        string state, bool italian, string dateLabel)
    {
        bool cache = state is "released" or "partially-released";
        bool assistant = state == "released";
        string text = MediaIdleReleaseStatusText.Present(new(state, Observed, cache, assistant, Scope), italian);
        Assert.EndsWith(dateLabel + " 2026-12-15 02:00:00 UTC.", text);
        Assert.DoesNotContain("2026-12-15", MediaIdleReleaseStatusText.Present(
            new(state, DateTime.SpecifyKind(Observed, DateTimeKind.Local), cache, assistant, Scope), italian));
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("armed")]
    [InlineData("busy")]
    public void In_progress_or_idle_status_does_not_present_a_terminal_timestamp(string state) =>
        Assert.DoesNotContain(" UTC.", MediaIdleReleaseStatusText.Present(new(state, Observed, null, null, Scope), false));

    [Fact]
    public void Old_runtime_missing_time_and_current_states_keep_their_own_meaning()
    {
        Assert.Equal("Idle cleanup status unavailable.", MediaIdleReleaseStatusText.Present(null, false));
        Assert.Equal("Idle cleanup status unavailable.", MediaIdleReleaseStatusText.Present(new("idle", null, null, null, Guid.Empty), false));
        Assert.Equal("Idle cleanup status unavailable.", MediaIdleReleaseStatusText.Present(new("released",
            DateTime.SpecifyKind(Observed, DateTimeKind.Unspecified), true, true, Scope), false));
        Assert.Equal("No media idle cleanup is pending.", MediaIdleReleaseStatusText.Present(new("idle", null, null, null, Scope), false));
        Assert.Equal("Media work is running.", MediaIdleReleaseStatusText.Present(new("busy", Observed, null, null, Scope), false));
        Assert.Contains("nothing is confirmed yet", MediaIdleReleaseStatusText.Present(new("armed", Observed, null, null, Scope), false));
    }

    [Theory]
    [InlineData("runtime-replaced", "The media runtime changed.")]
    [InlineData("superseded", "New media work replaced the idle cycle.")]
    [InlineData("worker-quarantined", "A media worker was isolated.")]
    [InlineData("gpu-busy", "Other GPU work remained active.")]
    public void Exact_no_attempt_reason_does_not_look_like_a_failed_or_confirmed_unload(string reason, string expected)
    {
        string actual = MediaIdleReleaseStatusText.Present(
            new("not-released", Observed, null, null, Scope, reason), false);
        Assert.StartsWith("Idle cleanup was not attempted. ", actual);
        Assert.Contains(expected, actual);
        Assert.Contains("VRAM was not measured.", actual);
        Assert.DoesNotContain("exited", actual);
        Assert.EndsWith("Recorded: 2026-12-15 02:00:00 UTC.", actual);
    }

    [Theory]
    [InlineData("not-released", null, null, "unknown")]
    [InlineData("not-released", false, null, "gpu-busy")]
    [InlineData("idle", null, null, "runtime-replaced")]
    [InlineData("released", true, true, "runtime-replaced")]
    public void Invalid_no_attempt_reason_cannot_override_the_other_fields(
        string state, bool? cache, bool? assistant, string reason) =>
        Assert.Equal("Idle cleanup status unavailable.",
            MediaIdleReleaseStatusText.Present(new(state, Observed, cache, assistant, Scope, reason), false));

    [Fact]
    public void Producer_receipt_round_trips_into_the_current_media_status_reader()
    {
        var settings = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var original = new MediaIdleReleaseService.IdleReleaseStatus("not-released", "ignored producer text",
            Observed, ObservationScope: Scope, NotAttemptedReason: "gpu-busy");
        string wire = System.Text.Json.JsonSerializer.Serialize(original, settings);
        var returned = System.Text.Json.JsonSerializer.Deserialize<MediaIdleReleaseObservation>(wire, settings);
        string actual = MediaIdleReleaseStatusText.Present(returned, true);
        Assert.StartsWith("Il rilascio dopo inattività non è stato tentato.", actual);
        Assert.DoesNotContain("ignored producer text", actual);
        Assert.DoesNotContain("notAttemptedReason", System.Text.Json.JsonSerializer.Serialize(
            original with { NotAttemptedReason = null }, settings));
    }

    [Fact]
    public void Media_tab_display_owns_its_read_and_does_not_start_core_or_arm_cleanup()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(params string[] path) => File.ReadAllText(Path.Combine(new[] { root.FullName, "src", "PaRuX.App" }.Concat(path).ToArray()));
        string view = Read("Views", "ModelHubView.Tabs.cs");
        int stop = view.IndexOf("private void StopEnginePolling()", StringComparison.Ordinal);
        int next = view.IndexOf("private void UpdateEnginePollInterval()", stop, StringComparison.Ordinal);
        Assert.Contains("_mediaIdleStatus.Text = string.Empty;", view[stop..next]);
        Assert.Contains("_mediaIdleStatus.Visibility = Visibility.Collapsed;", view[stop..next]);
        int read = view.IndexOf("await MediaIdleReleaseClient.ReadAsync(token)", StringComparison.Ordinal);
        Assert.True(read >= 0);
        int fence = view.IndexOf("if (!OwnsRead()) return;", read, StringComparison.Ordinal);
        int publish = view.IndexOf("MediaIdleReleaseStatusText.Present", read, StringComparison.Ordinal);
        Assert.True(read >= 0 && read < fence && fence < publish);
        Assert.Contains("&& !CorporateMode.IsActive;", view);
        Assert.Contains("Stopwatch.GetElapsedTime(started) < MediaIdleReadInterval", view);
        Assert.Contains("MediaIdleReadInterval = TimeSpan.FromSeconds(6)", view);
        Assert.Contains("ReferenceEquals(_mediaIdleRead, read) && !token.IsCancellationRequested && CanPollEngines()", view);
        Assert.Contains("_mediaIdleRead = null;", view[stop..next]);
        Assert.Contains("priorIdle?.Cancel();", view[stop..next]);
        int engines = view.IndexOf("private async Task RefreshEnginesAsync()", StringComparison.Ordinal);
        int observation = view.IndexOf("private async Task RefreshMediaIdleStatusAsync()", StringComparison.Ordinal);
        Assert.True(engines >= 0 && engines < observation && observation < read);
        Assert.DoesNotContain("MediaIdleReleaseClient", view[engines..observation]);
        Assert.Contains("_ = RefreshMediaIdleStatusAsync();", view);
        Assert.Contains("idle?.ForCurrent(PaRuXServerController.TryReadReviewedCoreIdentity)", view[fence..]);
        string transport = Read("Services", "MediaIdleObservationRead.cs");
        Assert.Contains("budget.CancelAfter(TimeSpan.FromSeconds(2))", transport);
        Assert.Contains("HttpMethod.Get", transport);
        Assert.Contains("/api/v1/media/idle-release", transport);
        Assert.Contains("readIdentity() == core", transport);
        Assert.Contains("response.Headers.CacheControl?.NoStore != true", transport);
        Assert.DoesNotContain("HttpMethod.Post", transport);
        string client = Read("Services", "MediaIdleReleaseClient.cs");
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity", client);
        Assert.Contains("core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath", client);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", client);
        Assert.DoesNotContain("GetCurrentBootstrap()", client);
        Assert.DoesNotContain("EnsureRunningAsync", client);
    }
}
