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

        activity.OnMediaLeaseChanged("media:edit", acquired: true);
        Assert.Equal(1, activity.ActiveRequests);
        Assert.False(activity.IsIdle(TimeSpan.Zero));

        activity.OnMediaLeaseChanged("media:edit", acquired: false);
        Assert.Equal(0, activity.ActiveRequests);
        Assert.False(activity.IsIdle(TimeSpan.FromMinutes(10))); // the job just ended: the idle wait starts again
        now = now.AddMinutes(11);
        Assert.True(activity.IsIdle(TimeSpan.FromMinutes(10)));
    }

    [Theory]
    [InlineData("media-idle:release")]
    [InlineData("media-engine-optimization")]
    public void Internal_media_leases_are_not_user_work(string owner)
    {
        var activity = new GenerationActivityTracker();
        activity.OnMediaLeaseChanged(owner, acquired: true);
        Assert.Equal(0, activity.ActiveRequests);
    }

    [Fact]
    public void A_release_for_another_owner_does_not_end_the_running_job()
    {
        var activity = new GenerationActivityTracker();
        activity.OnMediaLeaseChanged("media:video", acquired: true);
        activity.OnMediaLeaseChanged("media:image", acquired: false);
        Assert.Equal(1, activity.ActiveRequests);
        activity.OnMediaLeaseChanged("media:video", acquired: false);
        Assert.Equal(0, activity.ActiveRequests);
    }

    [Fact]
    public async Task The_real_coordinator_lease_drives_the_tracker()
    {
        var activity = new GenerationActivityTracker();
        var coordinator = new MediaExecutionCoordinator();
        activity.ObserveMediaJobs(coordinator);

        await using (await coordinator.AcquireAsync("media:edit", CancellationToken.None))
            Assert.Equal(1, activity.ActiveRequests);

        Assert.Equal(0, activity.ActiveRequests);
    }
}
