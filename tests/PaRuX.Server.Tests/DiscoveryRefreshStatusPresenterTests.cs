using System;
using System.Collections.Generic;
using System.IO;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests
{
    [EnglishUi]
    public sealed class DiscoveryRefreshStatusPresenterTests
    {
        private static readonly DateTime BaseTimeUtc = new(2026, 10, 21, 14, 0, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData("older", true, true)]
        [InlineData("older", false, true)]
        [InlineData("matching", true, true)]
        [InlineData("matching-partial", true, false)]
        [InlineData("matching-clipped", true, false)]
        [InlineData("matching-untyped", true, false)]
        [InlineData("missing-legacy", true, false)]
        [InlineData("future-schema", true, false)]
        [InlineData("rollback", false, false)]
        [InlineData("future", false, false)]
        [InlineData("unspecified", false, false)]
        public void Historical_trending_line_never_borrows_a_newer_broad_or_exact_observation(
            string scenario, bool canRefresh, bool confirmed)
        {
            DateTime historical = BaseTimeUtc.AddHours(-2);
            DateTime broad = scenario.StartsWith("matching", StringComparison.Ordinal) ? historical : BaseTimeUtc.AddHours(-1);
            var cat = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = scenario == "rollback" ? BaseTimeUtc.AddMinutes(1) : BaseTimeUtc.AddMinutes(-5),
                LastBroadSuccessUtc = broad,
                LastConfirmedBoundedTrendingUtc = scenario switch
                {
                    "missing-legacy" => null,
                    "future" => BaseTimeUtc.AddMinutes(1),
                    "unspecified" => DateTime.SpecifyKind(historical, DateTimeKind.Unspecified),
                    _ => historical
                },
                SchemaVersion = scenario == "future-schema" ? 2 : 1,
                UnavailableBroadCohorts = scenario == "matching-untyped" ? null : [],
                IncompleteBroadRepositoryCohorts = scenario is "matching-partial" or "older" ? ["trending"] : [],
                CapacityLimitedBroadRefreshUtc = scenario == "matching-clipped" ? broad : null
            };
            string shown = Assert.IsType<string>(DiscoveryRefreshStatusPresenter.HistoricalTrendingLine(
                cat, canRefresh, false, BaseTimeUtc));
            string italian = Assert.IsType<string>(DiscoveryRefreshStatusPresenter.HistoricalTrendingLine(
                cat, canRefresh, true, BaseTimeUtc));
            Assert.StartsWith(confirmed ? "Last confirmed bounded Trending check: 2026-10-21 12:00:00 UTC."
                : "No confirmed bounded Trending check is available.", shown);
            Assert.Contains("does not verify which models are current", shown);
            Assert.Equal(canRefresh && scenario != "matching",
                shown.Contains("refresh the full catalogue, not a single repository", StringComparison.Ordinal));
            Assert.Equal(confirmed, italian.Contains("2026-10-21 12:00:00 UTC", StringComparison.Ordinal));
            Assert.DoesNotContain("2026-10-21 13:", shown);
        }

        [Fact]
        public void Historical_trending_line_reads_only_the_admitted_catalogue_and_current_policy_in_the_view()
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
                directory = directory.Parent;
            Assert.NotNull(directory);
            string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "ModelHubView.cs"));
            int render = view.IndexOf("private void RenderDiscoveryRefreshStatus()", StringComparison.Ordinal);
            int next = view.IndexOf("private static async Task<SuggestionFeedStatusDto?>", render, StringComparison.Ordinal);
            string method = view[render..next];
            Assert.Contains("HistoricalTrendingLine(_discoveryCatalog,", method);
            Assert.Contains("canRefresh: _discoveryOnlinePolicyAllowed == true && string.IsNullOrWhiteSpace(pausedReason)", method);
            Assert.Contains("""presentation.StatusText + "\n" + trending""", method);
            Assert.DoesNotContain("await ", method);
        }

        [Theory]
        [InlineData(true, false, "Last checked")]
        [InlineData(false, false, "Online discovery is disabled")]
        [InlineData(true, true, "Candidate catalog refresh could not be confirmed")]
        public void Reopened_capacity_notice_is_independent_of_current_permission_and_recent_exact_check(
            bool allowed, bool unconfirmed, string prefix)
        {
            var catalog = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = BaseTimeUtc.AddMinutes(-1),
                CapacityLimitedBroadRefreshUtc = BaseTimeUtc.AddHours(-2)
            };
            var status = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                catalog, allowed, pausedReason: null, refreshUnconfirmed: unconfirmed, clock: () => BaseTimeUtc);
            Assert.StartsWith(prefix, status.StatusText);
            Assert.Contains("excluded some repositories due to the catalog limit", status.StatusText);
            Assert.Contains("12:00", status.TooltipText);
            Assert.Null(catalog.LastErrorCode);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Missing_or_newer_than_success_capacity_observation_is_not_claimed(bool newer)
        {
            var catalog = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = BaseTimeUtc.AddMinutes(-2),
                CapacityLimitedBroadRefreshUtc = newer ? BaseTimeUtc.AddMinutes(-1) : null
            };
            var status = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                catalog, true, pausedReason: null, refreshUnconfirmed: false, clock: () => BaseTimeUtc);
            Assert.DoesNotContain("catalog limit", status.StatusText);
        }

        [Fact]
        public void AutomationId_MatchesExpected()
        {
            Assert.Equal("ModelHub_DiscoveryRefresh_Status_Text", DiscoveryRefreshStatusPresenter.StatusTextAutomationId);
        }

        [Fact]
        public void Present_NormalOnline_WithLastSuccessAndNextCheck_MapsToStatusAndTooltip()
        {
            DateTime lastSuccess = BaseTimeUtc - TimeSpan.FromMinutes(5);
            DateTime nextCheck = BaseTimeUtc + TimeSpan.FromMinutes(15);

            DiscoveryRefreshStatusPresentation presentation = DiscoveryRefreshStatusPresenter.Present(
                lastSuccess,
                nextCheck,
                pausedReason: null,
                isOffline: false,
                BaseTimeUtc);

            Assert.Equal("Last checked 5 minutes ago; next check in 15 minutes", presentation.StatusText);
            Assert.NotNull(presentation.TooltipText);
            Assert.Contains("Last checked:", presentation.TooltipText);
            Assert.Contains("Next check:", presentation.TooltipText);
            Assert.Contains("UTC", presentation.TooltipText);
        }

        [Fact]
        public void FormatRelativePast_VariousIntervals_FormatsExpectedRelativeText()
        {
            Assert.Equal("just now", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc, BaseTimeUtc));
            Assert.Equal("just now", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc - TimeSpan.FromSeconds(30), BaseTimeUtc));
            Assert.Equal("just now", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc - TimeSpan.FromSeconds(59), BaseTimeUtc));
            Assert.Equal("1 minute ago", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc - TimeSpan.FromSeconds(60), BaseTimeUtc));
            Assert.Equal("1 minute ago", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc - TimeSpan.FromMinutes(1), BaseTimeUtc));
            Assert.Equal("10 minutes ago", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc - TimeSpan.FromMinutes(10), BaseTimeUtc));
            Assert.Equal("1 hour ago", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc - TimeSpan.FromHours(1), BaseTimeUtc));
            Assert.Equal("3 hours ago", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc - TimeSpan.FromHours(3), BaseTimeUtc));
            Assert.Equal("1 day ago", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc - TimeSpan.FromDays(1), BaseTimeUtc));
            Assert.Equal("4 days ago", DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc - TimeSpan.FromDays(4), BaseTimeUtc));
        }

        [Fact]
        public void FormatRelativeFuture_VariousIntervals_FormatsExpectedRelativeText()
        {
            Assert.Equal("due now", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc, BaseTimeUtc));
            Assert.Equal("due now", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc - TimeSpan.FromSeconds(10), BaseTimeUtc));
            Assert.Equal("in less than a minute", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc + TimeSpan.FromSeconds(30), BaseTimeUtc));
            Assert.Equal("in 1 minute", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc + TimeSpan.FromSeconds(60), BaseTimeUtc));
            Assert.Equal("in 1 minute", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc + TimeSpan.FromMinutes(1), BaseTimeUtc));
            Assert.Equal("in 20 minutes", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc + TimeSpan.FromMinutes(20), BaseTimeUtc));
            Assert.Equal("in 1 hour", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc + TimeSpan.FromHours(1), BaseTimeUtc));
            Assert.Equal("in 4 hours", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc + TimeSpan.FromHours(4), BaseTimeUtc));
            Assert.Equal("in 1 day", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc + TimeSpan.FromDays(1), BaseTimeUtc));
            Assert.Equal("in 3 days", DiscoveryRefreshStatusPresenter.FormatRelativeFuture(BaseTimeUtc + TimeSpan.FromDays(3), BaseTimeUtc));
        }

        [Fact]
        public void Acceptance2_NeverShowsFutureTimeAsLastChecked()
        {
            DateTime futureTime = BaseTimeUtc + TimeSpan.FromMinutes(10);
            DateTime nextCheck = BaseTimeUtc + TimeSpan.FromMinutes(25);

            // Directly verify relative past formatting clamps future to "just now"
            string relativePast = DiscoveryRefreshStatusPresenter.FormatRelativePast(futureTime, BaseTimeUtc);
            Assert.Equal("just now", relativePast);

            string relativePastFarFuture = DiscoveryRefreshStatusPresenter.FormatRelativePast(BaseTimeUtc + TimeSpan.FromDays(10), BaseTimeUtc);
            Assert.Equal("just now", relativePastFarFuture);

            // Verify the status presentation never shows a future time for last checked
            DiscoveryRefreshStatusPresentation presentation = DiscoveryRefreshStatusPresenter.Present(
                futureTime,
                nextCheck,
                pausedReason: null,
                isOffline: false,
                BaseTimeUtc);

            Assert.Equal("Last checked just now; next check in 25 minutes", presentation.StatusText);
            Assert.DoesNotContain("in 10 minutes", presentation.StatusText);
        }

        [Fact]
        public void Acceptance3_StatesOffline_OnlyWhenFailedAndLastTrustedListExists()
        {
            DateTime trustedTime = BaseTimeUtc - TimeSpan.FromHours(2);

            // Case A: Failed flag is true AND last trusted list exists -> States "Offline"
            DiscoveryRefreshStatusPresentation caseA = DiscoveryRefreshStatusPresenter.Present(
                trustedTime,
                nextRefreshUtc: null,
                pausedReason: null,
                isOffline: true,
                BaseTimeUtc);

            Assert.StartsWith("Offline: showing the last trusted list from 2 hours ago", caseA.StatusText);
            Assert.Contains("Offline", caseA.StatusText);

            // Case B: Failed flag is true BUT last trusted list does NOT exist -> Does NOT state "Offline"
            DiscoveryRefreshStatusPresentation caseB = DiscoveryRefreshStatusPresenter.Present(
                lastSuccessUtc: null,
                nextRefreshUtc: null,
                pausedReason: null,
                isOffline: true,
                BaseTimeUtc);

            Assert.DoesNotContain("Offline", caseB.StatusText);
            Assert.Equal(DiscoveryRefreshStatusPresenter.CatalogUnavailableText, caseB.StatusText);

            // Case C: Failed flag is false, last trusted list exists -> Does NOT state "Offline"
            DiscoveryRefreshStatusPresentation caseC = DiscoveryRefreshStatusPresenter.Present(
                trustedTime,
                nextRefreshUtc: BaseTimeUtc + TimeSpan.FromMinutes(10),
                pausedReason: null,
                isOffline: false,
                BaseTimeUtc);

            Assert.DoesNotContain("Offline", caseC.StatusText);
            Assert.StartsWith("Last checked 2 hours ago", caseC.StatusText);

            // Case D: Failed flag is false, last trusted list does not exist -> Does NOT state "Offline"
            DiscoveryRefreshStatusPresentation caseD = DiscoveryRefreshStatusPresenter.Present(
                lastSuccessUtc: null,
                nextRefreshUtc: null,
                pausedReason: null,
                isOffline: false,
                BaseTimeUtc);

            Assert.DoesNotContain("Offline", caseD.StatusText);
            Assert.Equal("Not checked yet", caseD.StatusText);
        }

        [Theory]
        [InlineData("Paused while Gaming is active - Return to AI to resume checks")]
        [InlineData("gaming_active")]
        [InlineData("GamingActive")]
        public void PausedState_GamingActive_ShowsGamingPauseMessage(string inputReason)
        {
            DateTime lastSuccess = BaseTimeUtc - TimeSpan.FromMinutes(10);
            DateTime nextCheck = BaseTimeUtc + TimeSpan.FromMinutes(5);

            // Paused state takes precedence over normal or offline times
            DiscoveryRefreshStatusPresentation presentation = DiscoveryRefreshStatusPresenter.Present(
                lastSuccess,
                nextCheck,
                pausedReason: inputReason,
                isOffline: false,
                BaseTimeUtc);

            Assert.Equal(DiscoveryRefreshStatusPresenter.DefaultPausedReason, presentation.StatusText);
            Assert.NotNull(presentation.TooltipText);
            Assert.Contains("Gaming Mode is active", presentation.TooltipText);
        }

        [Fact]
        public void PausedState_CustomReason_UsesCustomText()
        {
            string customReason = "Discovery paused: custom test pause reason";
            DiscoveryRefreshStatusPresentation presentation = DiscoveryRefreshStatusPresenter.Present(
                lastSuccessUtc: BaseTimeUtc - TimeSpan.FromMinutes(10),
                nextRefreshUtc: null,
                pausedReason: customReason,
                isOffline: true, // even if offline, paused takes priority
                BaseTimeUtc);

            Assert.Equal(customReason, presentation.StatusText);
        }

        [Fact]
        public void Present_CatalogOverloads_MapsModelDiscoveryCatalogCorrectly()
        {
            // Catalog with successful prior check
            var catalogOk = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = BaseTimeUtc - TimeSpan.FromMinutes(12),
                NextRefreshUtc = BaseTimeUtc + TimeSpan.FromMinutes(8),
                LastErrorCode = null
            };

            DiscoveryRefreshStatusPresentation presOk = DiscoveryRefreshStatusPresenter.Present(
                catalogOk,
                pausedReason: null,
                isOffline: null,
                BaseTimeUtc);

            Assert.Equal("Last checked 12 minutes ago; next check in 8 minutes", presOk.StatusText);

            // Catalog with error code indicating failure
            var catalogFailed = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = BaseTimeUtc - TimeSpan.FromHours(1),
                NextRefreshUtc = BaseTimeUtc + TimeSpan.FromMinutes(5),
                LastErrorCode = "network_unavailable"
            };

            DiscoveryRefreshStatusPresentation presFailed = DiscoveryRefreshStatusPresenter.Present(
                catalogFailed,
                pausedReason: null,
                isOffline: null,
                BaseTimeUtc);

            Assert.Equal("Offline: showing the last trusted list from 1 hour ago", presFailed.StatusText);

            // Catalog with null
            DiscoveryRefreshStatusPresentation presNull = DiscoveryRefreshStatusPresenter.Present(
                (ModelDiscoveryCatalog?)null,
                pausedReason: null,
                isOffline: null,
                BaseTimeUtc);

            Assert.Equal("Not checked yet", presNull.StatusText);
        }

        [Fact]
        public void Partial_repository_verification_keeps_its_broad_date_after_an_exact_refresh()
        {
            var catalog = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = BaseTimeUtc - TimeSpan.FromMinutes(2),
                LastBroadSuccessUtc = BaseTimeUtc - TimeSpan.FromMinutes(14),
                UnavailableBroadCohorts = ["new"],
                IncompleteBroadRepositoryCohorts = ["trending"]
            };
            var shown = DiscoveryRefreshStatusPresenter.Present(catalog, null, null, BaseTimeUtc);
            Assert.Contains("Repository checks were incomplete for: Trending.", shown.StatusText);
            Assert.Contains("Feeds unavailable during the last broad check: New.", shown.StatusText);
            Assert.Contains(catalog.LastBroadSuccessUtc.Value.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), shown.TooltipText);
            Assert.Equal("Verifica dei repository incompleta per: Di tendenza.",
                DiscoveryRefreshStatusPresenter.DescribeIncompleteRepositoryChecks(["trending"], italian: true));
            Assert.Null(DiscoveryRefreshStatusPresenter.DescribeIncompleteRepositoryChecks(["private/error"], italian: false));
        }

        [Fact]
        public void Present_WithoutLastSuccessOrNextCheck_FormatsExpectedFallback()
        {
            // Next check scheduled but never succeeded before
            DiscoveryRefreshStatusPresentation presNextOnly = DiscoveryRefreshStatusPresenter.Present(
                lastSuccessUtc: null,
                nextRefreshUtc: BaseTimeUtc + TimeSpan.FromMinutes(5),
                pausedReason: null,
                isOffline: false,
                BaseTimeUtc);

            Assert.Equal("Not checked yet; next check in 5 minutes", presNextOnly.StatusText);

            // Last success recorded but next refresh is not scheduled
            DiscoveryRefreshStatusPresentation presLastOnly = DiscoveryRefreshStatusPresenter.Present(
                lastSuccessUtc: BaseTimeUtc - TimeSpan.FromMinutes(5),
                nextRefreshUtc: null,
                pausedReason: null,
                isOffline: false,
                BaseTimeUtc);

            Assert.Equal("Last checked 5 minutes ago", presLastOnly.StatusText);
        }
        [Theory]
        [InlineData(false, false, null, "Online discovery is disabled")]
        [InlineData(null, false, null, "Online discovery permission could not be confirmed")]
        [InlineData(true, true, null, "Candidate catalog refresh could not be confirmed")]
        [InlineData(true, false, "network_error", "Candidate catalog refresh could not be confirmed")]
        public void Schedule_needs_affirmative_policy_and_successful_catalog_observation(
            bool? onlineAllowed, bool unconfirmed, string? lastError, string expected)
        {
            var cached = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = BaseTimeUtc.AddHours(-1),
                NextRefreshUtc = BaseTimeUtc.AddMinutes(10),
                LastErrorCode = lastError
            };
            var shown = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                cached, onlineAllowed, null, unconfirmed, () => BaseTimeUtc);

            Assert.Equal(expected + "; Last successful check: 2026-10-21 13:00:00 UTC", shown.StatusText);
            Assert.Null(shown.TooltipText);
        }

        [Theory]
        [InlineData("empty")]
        [InlineData("missing")]
        [InlineData("future")]
        [InlineData("sentinel")]
        [InlineData("unspecified")]
        public void Disabled_first_run_or_invalid_date_never_claims_a_saved_catalog(string fixture)
        {
            DateTime? stamp = fixture switch
            {
                "future" => BaseTimeUtc.AddSeconds(1),
                "sentinel" => DateTime.UnixEpoch,
                "unspecified" => DateTime.SpecifyKind(BaseTimeUtc.AddHours(-1), DateTimeKind.Unspecified),
                _ => null
            };
            var catalog = fixture == "missing" ? null : new ModelDiscoveryCatalog
            {
                LastSuccessUtc = stamp,
                NextRefreshUtc = BaseTimeUtc.AddHours(1)
            };

            var shown = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                catalog, false, null, false, () => BaseTimeUtc);
            Assert.Equal("Online discovery is disabled; No verified previous check", shown.StatusText);
        }

        [Fact]
        public void Gaming_keeps_precedence_and_online_with_valid_policy_keeps_schedule()
        {
            var cache = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = BaseTimeUtc,
                NextRefreshUtc = BaseTimeUtc.AddMinutes(10),
                LastErrorCode = "cancelled"
            };
            var paused = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                cache, false, "gaming_active", true, () => BaseTimeUtc);
            Assert.Equal(DiscoveryRefreshStatusPresenter.DefaultPausedReason, paused.StatusText);

            var online = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                cache, true, null, false, () => BaseTimeUtc);
            Assert.Equal("Last checked just now; next check in 10 minutes", online.StatusText);

            var unavailable = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                null, true, null, false, () => BaseTimeUtc);
            Assert.Equal("Candidate catalog refresh could not be confirmed; No verified previous check", unavailable.StatusText);
        }

        [Fact]
        public void A_previously_online_catalog_does_not_keep_its_schedule_during_a_failed_policy_refresh()
        {
            var cached = new ModelDiscoveryCatalog
            {
                LastSuccessUtc = BaseTimeUtc.AddHours(-1),
                NextRefreshUtc = BaseTimeUtc.AddMinutes(10)
            };

            var before = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                cached, true, null, false, () => BaseTimeUtc);
            Assert.Contains("next check", before.StatusText);

            var failedRefresh = DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
                cached, null, null, true, () => BaseTimeUtc);
            Assert.Equal("Online discovery permission could not be confirmed; Last successful check: 2026-10-21 13:00:00 UTC",
                failedRefresh.StatusText);
        }

        [Fact]
        public void View_uses_admitted_advice_and_both_explicit_refusals_avoid_a_saved_catalog_claim()
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
                directory = directory.Parent;
            Assert.NotNull(directory);
            string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "ModelHubView.cs"));

            int start = view.IndexOf("private async Task RefreshAllAsync()", StringComparison.Ordinal);
            Assert.True(start >= 0);
            int reset = view.IndexOf("_discoveryOnlinePolicyAllowed = null;", start, StringComparison.Ordinal);
            int earlyRender = view.IndexOf("RenderCandidates();", start, StringComparison.Ordinal);
            Assert.True(reset > start && earlyRender > reset);

            int admission = view.IndexOf("if (!request.IsCurrent || generation != _refreshGeneration) return;", start, StringComparison.Ordinal);
            Assert.True(admission >= 0);
            int assignment = view.IndexOf("_firstAdvice = adviceTask.Result;", admission, StringComparison.Ordinal);
            int render = view.IndexOf("RenderDiscoveryRefreshStatus();", admission, StringComparison.Ordinal);
            Assert.True(assignment > admission && render > assignment);
            Assert.Contains("_discoveryOnlinePolicyAllowed = _firstAdvice is { } advice ? !advice.OfflineMode : null;", view[assignment..render]);
            int error = view.IndexOf("catch (Exception ex)", render, StringComparison.Ordinal);
            int invalidation = view.IndexOf("private void InvalidatePendingRefresh", error, StringComparison.Ordinal);
            string cleanup = view[error..invalidation];
            Assert.Contains("if (request.IsCurrent && generation == _refreshGeneration)", cleanup);
            Assert.Contains("if (!refreshPublished)", cleanup);
            Assert.Contains("_discoveryOnlinePolicyAllowed = null;", cleanup);
            Assert.Contains("RenderDiscoveryRefreshStatus();", cleanup);

            Assert.Contains("onlinePolicyAllowed: _discoveryOnlinePolicyAllowed,", view);
            Assert.Contains("refreshUnconfirmed: _catalogStale", view);
            Assert.Contains("_explicitDiscoveryStatus.Text = DiscoveryOfflineMessage;", view);
            Assert.Contains("\"offline\" or \"cancelled_internet_off\" => DiscoveryOfflineMessage", view);
            Assert.DoesNotContain("the saved catalog is still available", view);
        }
    }
}
