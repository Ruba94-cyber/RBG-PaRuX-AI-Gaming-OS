using System;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    public sealed record DiscoveryRefreshStatusPresentation(
        string StatusText,
        string? TooltipText = null);

    /// <summary>
    /// Pure presenter for Model Hub candidate discovery refresh status (BIC-16).
    /// Maps last check time, next scheduled time, offline state and gaming pauses
    /// to a single visible status line and optional tooltip text.
    /// </summary>
    public static class DiscoveryRefreshStatusPresenter
    {
        public const string StatusTextAutomationId = "ModelHub_DiscoveryRefresh_Status_Text";
        public const string DefaultPausedReason = "Paused while Gaming is active - Return to AI to resume checks";
        public const string CatalogUnavailableText = "Candidate catalog unavailable";

        public static DiscoveryRefreshStatusPresentation Present(
            DateTime? lastSuccessUtc,
            DateTime? nextRefreshUtc,
            string? pausedReason = null,
            bool isOffline = false,
            Func<DateTime>? clock = null)
        {
            DateTime now = (clock ?? (() => DateTime.UtcNow))();
            if (now.Kind == DateTimeKind.Unspecified)
                now = DateTime.SpecifyKind(now, DateTimeKind.Utc);
            else if (now.Kind == DateTimeKind.Local)
                now = now.ToUniversalTime();

            // 1. Paused state (e.g. Gaming Mode active)
            if (!string.IsNullOrWhiteSpace(pausedReason))
            {
                string text = string.Equals(pausedReason.Trim(), "gaming_active", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(pausedReason.Trim(), "GamingActive", StringComparison.OrdinalIgnoreCase)
                    ? DefaultPausedReason
                    : pausedReason.Trim();

                return new DiscoveryRefreshStatusPresentation(
                    text,
                    "Discovery is paused while Gaming Mode is active. Return to AI mode to resume automatic checks.");
            }

            // 2. Offline state (catalog flag indicates refresh failure)
            // Acceptance: states "Offline" ONLY when the catalog flag says the last refresh failed AND a last trusted list exists.
            if (isOffline)
            {
                if (lastSuccessUtc.HasValue)
                {
                    string relativeTime = FormatRelativePast(lastSuccessUtc.Value, now);
                    string status = "Offline: showing the last trusted list from " + relativeTime;
                    string tooltip = "Offline: discovery refresh failed. Showing last trusted catalog from "
                        + ToUtcString(lastSuccessUtc.Value) + ".";
                    return new DiscoveryRefreshStatusPresentation(status, tooltip);
                }

                return new DiscoveryRefreshStatusPresentation(
                    CatalogUnavailableText,
                    "The candidate discovery catalog could not be loaded.");
            }

            // 3. Normal / Online state
            if (lastSuccessUtc.HasValue)
            {
                string pastRelative = FormatRelativePast(lastSuccessUtc.Value, now);
                if (nextRefreshUtc.HasValue)
                {
                    string futureRelative = FormatRelativeFuture(nextRefreshUtc.Value, now);
                    string status = "Last checked " + pastRelative + "; next check " + futureRelative;
                    string tooltip = "Last checked: " + ToUtcString(lastSuccessUtc.Value)
                        + "\nNext check: " + ToUtcString(nextRefreshUtc.Value);
                    return new DiscoveryRefreshStatusPresentation(status, tooltip);
                }

                return new DiscoveryRefreshStatusPresentation(
                    "Last checked " + pastRelative,
                    "Last checked: " + ToUtcString(lastSuccessUtc.Value));
            }

            if (nextRefreshUtc.HasValue)
            {
                string futureRelative = FormatRelativeFuture(nextRefreshUtc.Value, now);
                return new DiscoveryRefreshStatusPresentation(
                    "Not checked yet; next check " + futureRelative,
                    "Next check: " + ToUtcString(nextRefreshUtc.Value));
            }

            return new DiscoveryRefreshStatusPresentation(UiText.Pick("Not checked yet", "Non ancora controllato"), null);
        }

        public static DiscoveryRefreshStatusPresentation Present(
            DateTime? lastSuccessUtc,
            DateTime? nextRefreshUtc,
            string? pausedReason,
            bool isOffline,
            DateTime nowUtc) => Present(lastSuccessUtc, nextRefreshUtc, pausedReason, isOffline, () => nowUtc);

        public static DiscoveryRefreshStatusPresentation Present(
            ModelDiscoveryCatalog? catalog,
            string? pausedReason = null,
            bool? isOffline = null,
            Func<DateTime>? clock = null)
        {
            bool offline = isOffline ?? IsFailedRefreshCode(catalog?.LastErrorCode);
            DateTime now = (clock ?? (() => DateTime.UtcNow))();
            return WithBreadthNotices(Present(catalog?.LastSuccessUtc, catalog?.NextRefreshUtc, pausedReason, offline,
                now), catalog, now);
        }

        public static DiscoveryRefreshStatusPresentation Present(
            ModelDiscoveryCatalog? catalog,
            string? pausedReason,
            bool? isOffline,
            DateTime nowUtc) => Present(catalog, pausedReason, isOffline, () => nowUtc);

        /// <summary>Show a future check only after this view has affirmative online policy evidence.</summary>
        public static DiscoveryRefreshStatusPresentation PresentWithOnlinePolicy(
            ModelDiscoveryCatalog? catalog,
            bool? onlinePolicyAllowed,
            string? pausedReason,
            bool refreshUnconfirmed,
            Func<DateTime>? clock = null)
        {
            if (!string.IsNullOrWhiteSpace(pausedReason))
                return Present(catalog, pausedReason, clock: clock);

            DateTime now = (clock ?? (() => DateTime.UtcNow))();
            if (now.Kind == DateTimeKind.Local) now = now.ToUniversalTime();
            DateTime? lastCheck = catalog?.LastSuccessUtc is { Kind: DateTimeKind.Utc } success
                && success > DateTime.UnixEpoch && success <= now ? success : null;

            if (onlinePolicyAllowed == true && !refreshUnconfirmed && catalog is not null
                && !IsFailedRefreshCode(catalog.LastErrorCode))
                return WithBreadthNotices(Present(lastCheck, catalog.NextRefreshUtc, null, false, now), catalog, now);

            string label = onlinePolicyAllowed switch
            {
                false => UiText.Pick("Online discovery is disabled", "La ricerca online è disattivata"),
                null => UiText.Pick("Online discovery permission could not be confirmed",
                    "Impossibile confermare l'autorizzazione alla ricerca online"),
                true => UiText.Pick("Candidate catalog refresh could not be confirmed",
                    "Impossibile confermare l'aggiornamento del catalogo dei candidati")
            };
            string details = lastCheck is { } verified
                ? UiText.Pick("Last successful check: ", "Ultimo controllo riuscito: ")
                    + verified.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC"
                : UiText.Pick("No verified previous check", "Nessun controllo precedente verificato");
            return WithBreadthNotices(new DiscoveryRefreshStatusPresentation(label + "; " + details), catalog, now);
        }

        /// <summary>Historical breadth only; never use this line to admit comparisons or starter choices.</summary>
        internal static string? HistoricalTrendingLine(ModelDiscoveryCatalog? catalog, bool canRefresh,
            bool italian, DateTime nowUtc)
        {
            if (catalog is null) return null;
            DateTime? confirmed = ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(catalog, nowUtc);
            string historical = confirmed is { } date
                ? (italian ? "Ultima verifica confermata del campione del feed Di tendenza: "
                    : "Last confirmed bounded Trending check: ")
                    + date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC."
                : (italian ? "Nessuna verifica confermata del campione del feed Di tendenza."
                    : "No confirmed bounded Trending check is available.");
            string scope = italian ? " Non dimostra quali modelli siano attuali."
                : " This does not verify which models are current.";
            bool needsBroadCheck = confirmed is not { } last || catalog.LastBroadSuccessUtc != last
                || catalog.BroadRefreshFailed || catalog.LastErrorCode is not null || nowUtc - last > TimeSpan.FromHours(24);
            string action = canRefresh && needsBroadCheck
                ? (italian ? " Per ricontrollare il feed, aggiorna il catalogo completo, non un singolo repository."
                    : " To check the feed again, refresh the full catalogue, not a single repository.")
                : string.Empty;
            return historical + scope + action;
        }

        private static DiscoveryRefreshStatusPresentation WithBreadthNotices(
            DiscoveryRefreshStatusPresentation presentation, ModelDiscoveryCatalog? catalog, DateTime now)
        {
            if (now.Kind == DateTimeKind.Local) now = now.ToUniversalTime();
            if (now.Kind != DateTimeKind.Utc || catalog?.LastSuccessUtc is not { Kind: DateTimeKind.Utc } success
                || success > now)
                return presentation;

            void AddNotice(string notice, DateTime observation) => presentation = presentation with
            {
                StatusText = presentation.StatusText + " · " + notice,
                TooltipText = (presentation.TooltipText is { Length: > 0 } tooltip ? tooltip + "\n" : string.Empty)
                    + notice + " " + ToUtcString(observation)
            };

            if (catalog.LastBroadSuccessUtc is { Kind: DateTimeKind.Utc } broad
                && broad > DateTime.UnixEpoch && broad <= success
                && catalog.UnavailableBroadCohorts is { Count: > 0 } missing
                && ModelDiscoveryObservation.IsValidBroadCohortObservation(missing))
            {
                string sources = string.Join(", ", missing.Select(cohort => cohort switch
                {
                    "new" => UiText.Pick("New", "Nuovi"),
                    "popular" => UiText.Pick("Popular", "Popolari"),
                    "recently_updated" => UiText.Pick("Recently updated", "Aggiornati di recente"),
                    "trending" => UiText.Pick("Trending", "Di tendenza"),
                    _ => throw new InvalidOperationException()
                }));
                AddNotice(UiText.Pick("Feeds unavailable during the last broad check: ",
                    "Feed non disponibili nell’ultimo controllo generale: ") + sources + ".", broad);
            }

            if (catalog.LastBroadSuccessUtc is { Kind: DateTimeKind.Utc } detailCheck
                && detailCheck > DateTime.UnixEpoch && detailCheck <= success
                && DescribeIncompleteRepositoryChecks(catalog.IncompleteBroadRepositoryCohorts, UiText.IsItalian) is { } incomplete)
                AddNotice(incomplete, detailCheck);

            if (catalog.CapacityLimitedBroadRefreshUtc is { Kind: DateTimeKind.Utc } limited
                && limited > DateTime.UnixEpoch && limited <= success)
                AddNotice(UiText.Pick("The last broad results excluded some repositories due to the catalog limit.",
                    "L’ultima ricerca generale ha escluso alcuni repository per il limite del catalogo."), limited);
            return presentation;
        }

        internal static string? DescribeIncompleteRepositoryChecks(
            System.Collections.Generic.IReadOnlyCollection<string>? cohorts, bool italian)
        {
            if (cohorts is not { Count: > 0 } || !ModelDiscoveryObservation.IsValidBroadCohortObservation(cohorts))
                return null;
            string names = string.Join(", ", cohorts.Select(cohort => cohort switch
            {
                "popular" => italian ? "Popolari" : "Popular",
                "new" => italian ? "Nuovi" : "New",
                "recently_updated" => italian ? "Aggiornati di recente" : "Recently updated",
                "trending" => italian ? "Di tendenza" : "Trending",
                _ => throw new InvalidOperationException()
            }));
            return (italian ? "Verifica dei repository incompleta per: " : "Repository checks were incomplete for: ") + names + ".";
        }

        /// <summary>
        /// Formats a past timestamp as relative text. Clamps future timestamps to 'just now'
        /// to guarantee a time in the future is never shown as 'last checked'.
        /// </summary>
        public static string FormatRelativePast(DateTime timestampUtc, DateTime nowUtc)
        {
            if (timestampUtc.Kind == DateTimeKind.Local) timestampUtc = timestampUtc.ToUniversalTime();
            if (nowUtc.Kind == DateTimeKind.Local) nowUtc = nowUtc.ToUniversalTime();

            if (timestampUtc > nowUtc)
            {
                // Never show future time as last checked
                return "just now";
            }

            TimeSpan elapsed = nowUtc - timestampUtc;
            if (elapsed < TimeSpan.FromSeconds(60))
                return "just now";
            if (elapsed < TimeSpan.FromMinutes(2))
                return "1 minute ago";
            if (elapsed < TimeSpan.FromHours(1))
                return (int)elapsed.TotalMinutes + " minutes ago";
            if (elapsed < TimeSpan.FromHours(2))
                return "1 hour ago";
            if (elapsed < TimeSpan.FromDays(1))
                return (int)elapsed.TotalHours + " hours ago";
            if (elapsed < TimeSpan.FromDays(2))
                return "1 day ago";

            return (int)elapsed.TotalDays + " days ago";
        }

        /// <summary>
        /// Formats a future scheduled timestamp as relative text.
        /// </summary>
        public static string FormatRelativeFuture(DateTime timestampUtc, DateTime nowUtc)
        {
            if (timestampUtc.Kind == DateTimeKind.Local) timestampUtc = timestampUtc.ToUniversalTime();
            if (nowUtc.Kind == DateTimeKind.Local) nowUtc = nowUtc.ToUniversalTime();

            if (timestampUtc <= nowUtc)
                return "due now";

            TimeSpan remaining = timestampUtc - nowUtc;
            if (remaining < TimeSpan.FromSeconds(60))
                return "in less than a minute";
            if (remaining < TimeSpan.FromMinutes(2))
                return "in 1 minute";
            if (remaining < TimeSpan.FromHours(1))
                return "in " + (int)remaining.TotalMinutes + " minutes";
            if (remaining < TimeSpan.FromHours(2))
                return "in 1 hour";
            if (remaining < TimeSpan.FromDays(1))
                return "in " + (int)remaining.TotalHours + " hours";
            if (remaining < TimeSpan.FromDays(2))
                return "in 1 day";

            return "in " + (int)remaining.TotalDays + " days";
        }

        /// <summary>True only for real refresh failures; a user cancellation is not an offline state.</summary>
        public static bool IsFailedRefreshCode(string? lastErrorCode) =>
            !string.IsNullOrWhiteSpace(lastErrorCode)
            && !string.Equals(lastErrorCode.Trim(), "cancelled", StringComparison.OrdinalIgnoreCase);

        private static string ToUtcString(DateTime dt)
        {
            if (dt.Kind == DateTimeKind.Local) dt = dt.ToUniversalTime();
            return dt.ToString("yyyy-MM-dd HH:mm:ss") + " UTC";
        }
    }
}
