using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaJobRetentionTests
{
    [Fact]
    public void Polling_snapshot_keeps_asset_metadata_but_strips_large_payload()
    {
        var status = new MediaJobStatus
        {
            Id = "job-1",
            Type = "video",
            Status = "completed",
            ProgressPercent = 100,
            Asset = new MediaAsset
            {
                FileName = "clip.mp4",
                MediaType = "video/mp4",
                Base64Data = new string('x', 1_000_000),
                Width = 1280,
                Height = 720,
                DurationSeconds = 8,
                Fps = 24
            }
        };

        MediaJobStatus polling = MediaJobService.SnapshotStatus(status, includePayload: false);
        MediaJobStatus detail = MediaJobService.SnapshotStatus(status, includePayload: true);

        Assert.NotNull(polling.Asset);
        Assert.Equal("clip.mp4", polling.Asset!.FileName);
        Assert.Equal(1280, polling.Asset.Width);
        Assert.Equal(string.Empty, polling.Asset.Base64Data);
        Assert.Equal(status.Asset.Base64Data, detail.Asset!.Base64Data);
        Assert.NotSame(status.Asset, polling.Asset);
    }

    [Fact]
    public void Mobile_status_strips_payload_paths_and_raw_diagnostics_without_altering_job()
    {
        var original = new MediaJobStatus
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = "image", Status = "completed",
            Stage = @"Reading C:\private\document.txt",
            Error = @"C:\private\secret.txt", ErrorCode = "internal",
            ProgressPercent = 100,
            Asset = new MediaAsset
            {
                FileName = @"C:\private\result.png", FilePath = @"C:\private\result.png",
                Base64Data = "AQ==", MediaType = "image/png", Width = 512
            }
        };
        var metadata = MediaJobService.MetadataStatus(MediaJobService.SnapshotStatus(original, false));
        Assert.Equal("Completed", metadata.Stage);
        Assert.Null(metadata.Error);
        Assert.Null(metadata.ErrorCode);
        Assert.Null(metadata.ErrorDetail);
        Assert.Equal("result.png", metadata.Asset!.FileName);
        Assert.Null(metadata.Asset.FilePath);
        Assert.Empty(metadata.Asset.Base64Data);
        Assert.Equal(512, metadata.Asset.Width);
        Assert.Equal("AQ==", original.Asset!.Base64Data);
        Assert.NotNull(original.Asset.FilePath);
        Assert.Contains("private", original.Stage);
    }

    [Theory]
    [InlineData("completed", "AQ==", "output.png", "inline")]
    [InlineData("completed", "", "output.png", "desktop-only")]
    [InlineData("completed", "", null, "unavailable")]
    [InlineData("running", "AQ==", "output.png", null)]
    [InlineData("cancelled", "AQ==", null, null)]
    [InlineData("unknown", "AQ==", null, null)]
    public void Mobile_content_availability_has_exact_optional_wire_values(
        string status, string content, string? path, string? expected)
    {
        var original = new MediaJobStatus
        {
            Status = status,
            Asset = new MediaAsset { FileName = "output.png", Base64Data = content, FilePath = path }
        };
        MediaJobStatus metadata = MediaJobService.MetadataStatus(MediaJobService.SnapshotStatus(original, includePayload: false));
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
            metadata, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        bool hasAvailability = json.RootElement.TryGetProperty("mobileContentAvailability", out var element);
        Assert.Equal(expected != null, hasAvailability);
        if (hasAvailability) Assert.Equal(expected, element.GetString());
        Assert.Equal(string.Empty, metadata.Asset!.Base64Data);
        Assert.Null(metadata.Asset.FilePath);
        Assert.Equal(content, original.Asset.Base64Data);
        Assert.Equal(path, original.Asset.FilePath);
    }

    [Fact]
    public void Mobile_metadata_route_has_read_only_paired_access_and_no_corporate_viewer_access()
    {
        const string route = "/api/v2/mobile/media-jobs/0123456789abcdef0123456789abcdef";
        Assert.True(PairedDeviceEndpointPolicy.IsAllowed("GET", route));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", route));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("DELETE", route));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", route + "/extra"));
        Assert.False(WebSessionEndpointPolicy.IsAllowed("GET", route));
        Assert.False(PrincipalRoleStore.AllowsCorporate(PrincipalRoles.Viewer, "GET", route));
    }

    [Fact]
    public void Retention_is_bounded_by_count_for_small_terminal_jobs()
    {
        DateTime now = DateTime.UtcNow;
        var jobs = Enumerable.Range(0, MediaJobService.MaximumRetainedTerminalJobs + 10)
            .Select(index => ($"job-{index}", now.AddSeconds(index), 0L))
            .ToList();

        HashSet<string> keep = MediaJobService.SelectTerminalJobsToKeep(jobs);

        Assert.Equal(MediaJobService.MaximumRetainedTerminalJobs, keep.Count);
        Assert.Contains($"job-{jobs.Count - 1}", keep);
        Assert.DoesNotContain("job-0", keep);
    }

    [Fact]
    public void Retention_prunes_old_payloads_when_aggregate_memory_budget_is_exceeded()
    {
        DateTime now = DateTime.UtcNow;
        long halfBudgetPlusOne = MediaJobService.MaximumRetainedPayloadCharacters / 2 + 1;
        var jobs = new[]
        {
            ("old", now, halfBudgetPlusOne),
            ("new", now.AddMinutes(1), halfBudgetPlusOne)
        };

        HashSet<string> keep = MediaJobService.SelectTerminalJobsToKeep(jobs);

        Assert.Single(keep);
        Assert.Contains("new", keep);
    }

    [Fact]
    public void Newest_oversized_result_is_kept_so_the_creator_can_fetch_it_once()
    {
        DateTime now = DateTime.UtcNow;
        var jobs = new[]
        {
            ("older", now, 1L),
            ("oversized", now.AddMinutes(1), MediaJobService.MaximumRetainedPayloadCharacters + 1)
        };

        HashSet<string> keep = MediaJobService.SelectTerminalJobsToKeep(jobs);

        Assert.Single(keep);
        Assert.Contains("oversized", keep);
    }
}
