using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Live 2026-12-07: automatic tuning started a Qwen3.8-27B probe (18.8 GB RAM) while Create &gt; Edit was running, and the
/// edit was refused by RAM admission. A user's media job must count as an active generation for its whole run.
/// </summary>
public sealed class GenerationActivityMediaJobTests
{
    [Fact]
    public void A_user_media_job_is_an_active_generation_until_its_lease_is_released()
    {
        DateTime now = new(2026, 12, 7, 20, 0, 0, DateTimeKind.Utc);
        var activity = new GenerationActivityTracker(() => now);
        now = now.AddHours(1);
        Assert.True(activity.IsIdle(TimeSpan.FromMinutes(10)));

        activity.OnMediaLeaseChanged("media:edit", acquired: true, transition: 1);
        Assert.Equal(1, activity.ActiveRequests);
        Assert.False(activity.IsIdle(TimeSpan.Zero));

        activity.OnMediaLeaseChanged("media:edit", acquired: false, transition: 2);
        Assert.Equal(0, activity.ActiveRequests);
        Assert.False(activity.IsIdle(TimeSpan.FromMinutes(10))); // the job just ended: the idle wait starts again
        now = now.AddMinutes(11);
        Assert.True(activity.IsIdle(TimeSpan.FromMinutes(10)));
    }

    [Theory]
    [InlineData("media-idle:release")]
    [InlineData("media-engine-optimization")]
    [InlineData(MediaIdleReleaseService.ExplicitMediaStartWriter)]
    [InlineData(MediaIdleReleaseService.ExplicitMediaStartCompleted)]
    [InlineData(MediaIdleReleaseService.OwnedMediaRuntimeReplaced)]
    [InlineData("runtime-maintenance:text")]
    [InlineData("engine-race:image-other")]
    [InlineData("music-generate-other")]
    public void Internal_media_leases_are_not_user_work(string owner)
    {
        var activity = new GenerationActivityTracker();
        activity.OnMediaLeaseChanged(owner, acquired: true, transition: 1);
        Assert.Equal(0, activity.ActiveRequests);
    }

    [Fact]
    public void Mixed_case_ordinary_owner_is_tracked_without_changing_idle_writer_admission()
    {
        const string owner = "MeDiA:edit";
        var activity = new GenerationActivityTracker();
        activity.OnMediaLeaseChanged(owner, acquired: true, transition: 1);
        Assert.Equal(1, activity.ActiveRequests);
        Assert.False(MediaIdleReleaseService.TracksJob(owner));
        Assert.True(MediaIdleReleaseService.TracksJob("media:edit"));
        activity.OnMediaLeaseChanged(owner, acquired: false, transition: 2);
        Assert.Equal(0, activity.ActiveRequests);
    }

    [Fact]
    public void A_late_release_for_the_same_owner_does_not_end_a_new_job()
    {
        var activity = new GenerationActivityTracker();
        activity.OnMediaLeaseChanged("media:video", acquired: true, transition: 3);
        activity.OnMediaLeaseChanged("media:video", acquired: false, transition: 2);
        Assert.Equal(1, activity.ActiveRequests);
        activity.OnMediaLeaseChanged("media:video", acquired: false, transition: 4);
        Assert.Equal(0, activity.ActiveRequests);
    }

    [Fact]
    public void Latest_release_clears_an_older_job_even_when_the_newer_acquisition_arrives_late()
    {
        var activity = new GenerationActivityTracker();
        activity.OnMediaLeaseChanged("media:image", acquired: true, transition: 1);
        activity.OnMediaLeaseChanged("media:video", acquired: false, transition: 4);
        activity.OnMediaLeaseChanged("media:video", acquired: true, transition: 3);
        Assert.Equal(0, activity.ActiveRequests);
    }

    [Theory]
    [InlineData(MediaIdleReleaseService.MusicJobOwner)]
    [InlineData(MediaIdleReleaseService.ImageRaceJobOwner)]
    public async Task Managed_media_blocks_idle_calibration_through_drain_and_new_quiet_period(string owner)
    {
        DateTime now = new(2026, 12, 7, 20, 0, 0, DateTimeKind.Utc);
        var activity = new GenerationActivityTracker(() => now);
        var coordinator = new MediaExecutionCoordinator();
        activity.ObserveMediaJobs(coordinator);
        TimeSpan threshold = TimeSpan.FromMinutes(10);
        int notifications = 0;
        activity.Started += () => notifications++;
        now += threshold;
        Assert.True(activity.IsIdle(threshold));

        await using (await coordinator.AcquireAsync(owner, CancellationToken.None))
        {
            Assert.True(notifications > 0);
            Assert.Equal(1, activity.ActiveRequests);
            using (activity.Begin())
            {
                Assert.Equal(2, activity.ActiveRequests);
                Assert.False(activity.IsIdle(TimeSpan.Zero));
            }
            now += TimeSpan.FromHours(1);
            Assert.Equal(1, activity.ActiveRequests);
            Assert.False(activity.IsIdle(threshold));
        }

        Assert.Equal(0, activity.ActiveRequests);
        Assert.Equal(now, activity.LastActivityUtc);
        Assert.False(activity.IsIdle(threshold));
        now += threshold;
        Assert.True(activity.IsIdle(threshold));
        int settled = notifications;
        Assert.True(coordinator.TryAcquireMaintenance("runtime-maintenance:text", out var maintenance));
        maintenance!.Dispose();
        Assert.Equal(settled, notifications);
        Assert.True(activity.IsIdle(threshold));
    }

    [Fact]
    public async Task The_real_coordinator_lease_drives_the_tracker()
    {
        var activity = new GenerationActivityTracker();
        var coordinator = new MediaExecutionCoordinator();
        activity.ObserveMediaJobs(coordinator);
        var transitions = new List<(bool Acquired, long Sequence)>();
        coordinator.MediaLeaseChanged += (_, acquired, sequence) => transitions.Add((acquired, sequence));

        for (int i = 0; i < 2; i++)
        {
            await using (await coordinator.AcquireAsync("media:edit", CancellationToken.None))
                Assert.Equal(1, activity.ActiveRequests);
            Assert.Equal(0, activity.ActiveRequests);
        }

        Assert.Equal(new[] { (true, 1L), (false, 2L), (true, 3L), (false, 4L) }, transitions);
    }
}
