using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class CorporateNamedAccountReviewEndpoints
{
    internal static void MapCorporateNamedAccountReview(this WebApplication app, Func<bool>? corporate = null,
        Func<CorporateHumanInstallationBootstrap?>? bootstrap = null)
    {
        corporate ??= () => CorporateMode.IsActive;
        bootstrap ??= CorporateHumanInstallationBootstrap.ForCurrentWindowsInstallation;
        app.MapGet(CorporateNamedAccountReview.Route, (HttpContext context) => Read(context, corporate, bootstrap))
            .RequireDesktopOwner();
    }

    private static IResult Read(HttpContext context, Func<bool> corporate,
        Func<CorporateHumanInstallationBootstrap?> bootstrap)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!corporate() || !DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        CorporateHumanInstallationStatus? status = bootstrap()?.ReviewAccounts(context);
        if (!corporate() || !DesktopOwnerRouteExtensions.IsDesktopOwner(context)
            || status is { State: CorporateHumanInstallationState.Denied }) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(Project(status));
    }

    internal static CorporateNamedAccountReview Project(CorporateHumanInstallationStatus? status)
    {
        if (status is { State: CorporateHumanInstallationState.ReviewedAccounts, Accounts: { } registry })
        {
            var rows = registry.Accounts.Values
                .OrderBy(row => row.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(row => new CorporateNamedAccountRow(
                    CorporateNamedAccountReview.IsDisplayNameSafe(row.DisplayName) ? row.DisplayName : null,
                    row.Role == CorporateHumanRole.Viewer ? CorporateNamedAccountReview.Viewer : CorporateNamedAccountReview.Operator,
                    row.Enabled))
                .ToArray();
            return new(CorporateNamedAccountReview.Reviewed, rows);
        }
        return new(status?.State switch
        {
            CorporateHumanInstallationState.Unconfigured => CorporateNamedAccountReview.Unconfigured,
            CorporateHumanInstallationState.BootstrapReady => CorporateNamedAccountReview.BootstrapReady,
            CorporateHumanInstallationState.ProtectedLocationRequired => CorporateNamedAccountReview.ProtectedLocationRequired,
            CorporateHumanInstallationState.IdentityOrLocationUnconfirmed => CorporateNamedAccountReview.IdentityOrLocationUnconfirmed,
            _ => CorporateNamedAccountReview.Unavailable
        }, []);
    }
}
