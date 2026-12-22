using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RecommendationMetadataRefreshTests
{
    private static readonly DateTime Checked = new(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("fresh", "Fresh")]
    [InlineData("partial", "Partial")]
    [InlineData("partial detail coverage", "Partial")]
    [InlineData("cooldown", "CheckedRecently")]
    [InlineData("cooldown after exact only", "SavedOnly")]
    [InlineData("exact only", "SavedOnly")]
    [InlineData("later exact after broad receipt", "Fresh")]
    [InlineData("failure", "SavedOnly")]
    [InlineData("mismatch", "SavedOnly")]
    [InlineData("offline during check", "SavedOnly")]
    [InlineData("uncertain Internet", "SavedOnly")]
    [InlineData("Internet OFF", "SavedOnly")]
    [InlineData("blocked", "SavedOnly")]
    [InlineData("Gaming before POST", "SavedOnly")]
    public async Task One_explicit_request_refreshes_before_ranking_or_shows_saved_advice(string scenario, string expected)
    {
        var trace = new List<string>();
        bool mayContact = scenario != "blocked";
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, CatalogFreshness = "live",
            DiscoveryLastSuccessUtc = scenario switch
            {
                "mismatch" => Checked.AddSeconds(-1),
                "later exact after broad receipt" => Checked.AddSeconds(1),
                _ => Checked
            },
            DiscoveryLastBroadSuccessUtc = scenario is "exact only" or "cooldown after exact only" ? null : Checked,
            OfflineMode = scenario == "offline during check"
        };

        var result = await RecommendationMetadataRefresh.RunAsync(() => true, () => mayContact, _ =>
        {
            trace.Add("Internet");
            if (scenario == "uncertain Internet") throw new HttpRequestException();
            if (scenario == "Gaming before POST") mayContact = false;
            return Task.FromResult(scenario != "Internet OFF");
        }, _ =>
        {
            trace.Add("refresh");
            if (scenario == "failure") throw new HttpRequestException();
            return Task.FromResult(new ModelDiscoveryRefreshResult
            {
                Outcome = scenario.StartsWith("cooldown", StringComparison.Ordinal) ? "cooldown" : "refreshed", ObservedUtc = Checked,
                ReasonCode = scenario == "partial" ? "catalogue_capacity_limited" : null,
                IncompleteRepositoryCohorts = scenario == "partial detail coverage" ? ["trending"] : null
            });
        }, _ =>
        {
            trace.Add("rank");
            return Task.FromResult(advice);
        }, default);

        Assert.Same(advice, result.Advice);
        Assert.Equal(expected, result.Outcome.ToString());
        string[] ordered = scenario switch
        {
            "blocked" => ["rank"],
            "uncertain Internet" or "Internet OFF" or "Gaming before POST" => ["Internet", "rank"],
            _ => ["Internet", "refresh", "rank"]
        };
        Assert.Equal(ordered, trace);
    }

    [Theory]
    [InlineData("Internet", false)]
    [InlineData("refresh", false)]
    [InlineData("rank", false)]
    [InlineData("Internet", true)]
    [InlineData("refresh", true)]
    [InlineData("rank", true)]
    public async Task Retiring_or_cancelling_a_visit_stops_later_actions_and_publication(string boundary, bool cancel)
    {
        using var lifetime = new CancellationTokenSource();
        var trace = new List<string>();
        bool current = true;
        Task<T> At<T>(string phase, T reply)
        {
            trace.Add(phase);
            if (phase == boundary)
            {
                if (cancel) lifetime.Cancel();
                else current = false;
            }
            return Task.FromResult(reply);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RecommendationMetadataRefresh.RunAsync(() => current, () => true,
                _ => At("Internet", true), _ => At("refresh", new ModelDiscoveryRefreshResult()),
                _ => At("rank", new FirstModelAdvice()), lifetime.Token));
        Assert.Equal(boundary switch
        {
            "Internet" => ["Internet"],
            "refresh" => ["Internet", "refresh"],
            _ => new[] { "Internet", "refresh", "rank" }
        }, trace);
    }
}
