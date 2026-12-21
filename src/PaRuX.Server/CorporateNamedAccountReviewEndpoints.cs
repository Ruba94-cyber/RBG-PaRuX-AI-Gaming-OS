using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class CorporateNamedAccountReviewEndpoints
{
    internal static void MapCorporateNamedAccountReview(this WebApplication app, Func<bool>? corporate = null,
        Func<CorporateHumanInstallationBootstrap?>? bootstrap = null, TimeProvider? clock = null, bool mapHumanSignIn = false,
        Func<string, CancellationToken, string>? observeEmbedding = null,
        Func<string, CancellationToken, string>? observeChatStarter = null)
    {
        corporate ??= () => CorporateMode.IsActive;
        bootstrap ??= CorporateHumanInstallationBootstrap.ForCurrentWindowsInstallation;
        app.MapGet(CorporateNamedAccountReview.Route, (HttpContext context) => Read(context, corporate, bootstrap))
            .RequireDesktopOwner();
        // One process-local slot for the latest reviewed step; no persisted consent
        // and no duplicate admission once the exact nonce is consumed.
        var setup = new SetupActions(corporate, bootstrap, clock ?? TimeProvider.System);
        app.MapPost(CorporateNamedAccountSetup.Route, (Func<HttpContext, Task<IResult>>)setup.RunAsync).RequireDesktopOwner();
        var enrollment = new CorporateNamedAccountEnrollmentActions(corporate, bootstrap, clock ?? TimeProvider.System);
        app.MapPost(CorporateNamedAccountEnrollment.Route, (Func<HttpContext, Task<IResult>>)enrollment.RunAsync).RequireDesktopOwner();
        var access = new CorporateNamedAccountAccessActions(corporate, bootstrap, clock ?? TimeProvider.System);
        app.MapGet(CorporateNamedAccountAccess.Route, (Func<HttpContext, IResult>)access.Read).RequireDesktopOwner();
        app.MapPost(CorporateNamedAccountAccess.Route, (Func<HttpContext, Task<IResult>>)access.RunAsync).RequireDesktopOwner();
        app.MapPost(CorporateNamedOwnerHistory.Route, (Func<HttpContext, Task<IResult>>)access.ReadOwnerHistoryAsync)
            .RequireDesktopOwner()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(CorporateNamedOwnerHistory.MaximumRequestBytes));
        app.MapPost(CorporateNamedOwnerActivity.Route, (Func<HttpContext, Task<IResult>>)access.ReadOwnerActivityAsync)
            .RequireDesktopOwner()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(CorporateNamedOwnerActivity.MaximumRequestBytes));
        if (mapHumanSignIn) app.MapCorporateNamedHumanSignIn(corporate, bootstrap, access.NamedSignInStamp,
            access.WhileNamedSignInReviewed, clock, observeEmbedding, observeChatStarter);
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

    private sealed class SetupActions(Func<bool> corporate, Func<CorporateHumanInstallationBootstrap?> bootstrap,
        TimeProvider clock)
    {
        private readonly object _gate = new();
        private Pending? _pending;
        private bool _publishing;
        private bool _publicationRetired;
        private sealed record Pending(string Step, string Nonce, long ReviewedAt,
            CorporateHumanInstallationBootstrap Issuer, CorporateHumanInstallationBootstrap.SetupReview? Installation,
            CorporateHumanInstallationBootstrap.VaultSetupReview? Vault);

        private bool Allowed(HttpContext context)
        {
            if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return false;
            if (corporate()) return !context.RequestAborted.IsCancellationRequested;
            // An observed exit from Corporate retires consent even if the
            // profile is subsequently switched back before a confirmation.
            lock (_gate)
            {
                _pending = null;
                _publicationRetired = true;
            }
            return false;
        }

        internal async Task<IResult> RunAsync(HttpContext context)
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!Allowed(context)) return Forbidden();
            CorporateNamedAccountSetupCommand? command = await ReadCommandAsync(context.Request, context.RequestAborted);
            if (!Allowed(context)) return Forbidden();
            if (command is null) return Results.BadRequest();

            if (command.Review is not string nonce)
            {
                lock (_gate)
                {
                    if (!Allowed(context)) return Forbidden();
                    if (_publishing) return Reply(CorporateNamedAccountSetup.Changed);
                    _pending = null;
                    var issuer = bootstrap();
                    var installation = command.Step == CorporateNamedAccountSetup.Installation ? issuer?.ReviewSetup(context) : null;
                    var vault = command.Step == CorporateNamedAccountSetup.EmptyVault ? issuer?.ReviewEmptyVaultSetup(context) : null;
                    if (!Allowed(context)) return Forbidden();
                    if (issuer is null || (installation is null && vault is null))
                        return Reply(CorporateNamedAccountSetup.Unavailable);
                    string review = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                    _pending = new(command.Step, review, clock.GetTimestamp(), issuer, installation, vault);
                    return Reply(command.Step, review);
                }
            }

            Pending pending;
            lock (_gate)
            {
                if (!Allowed(context)) return Forbidden();
                long now = clock.GetTimestamp();
                if (_publishing || _pending is not { } latest || latest.Step != command.Step || latest.Nonce != nonce
                    || now < latest.ReviewedAt || clock.GetElapsedTime(latest.ReviewedAt, now) > TimeSpan.FromMinutes(2))
                    return Reply(CorporateNamedAccountSetup.Changed);
                pending = latest;
                _pending = null;
                _publishing = true;
                _publicationRetired = false;
            }
            bool StillConfigured()
            {
                long now = clock.GetTimestamp();
                if (now < pending.ReviewedAt || clock.GetElapsedTime(pending.ReviewedAt, now) > TimeSpan.FromMinutes(2)
                    || !Allowed(context) || !pending.Issuer.SameConfiguredRoots(bootstrap()) || !Allowed(context))
                    return false;
                lock (_gate) return !_publicationRetired;
            }
            try
            {
                if (!StillConfigured()) return Reply(CorporateNamedAccountSetup.Changed);
                var outcome = pending.Installation is { } reviewedInstallation
                    ? pending.Issuer.PublishReviewedSetup(context, reviewedInstallation, StillConfigured)
                    : pending.Issuer.InitializeReviewedEmptyVault(context, pending.Vault!, StillConfigured);
                if (!Allowed(context)) return Forbidden();
                return Reply(outcome switch
                {
                    CorporateHumanSetupOutcome.Published => CorporateNamedAccountSetup.Published,
                    CorporateHumanSetupOutcome.ReviewChanged => CorporateNamedAccountSetup.Changed,
                    _ => CorporateNamedAccountSetup.Unavailable
                });
            }
            finally
            {
                lock (_gate) _publishing = false;
            }
        }

        private static IResult Forbidden() => Results.StatusCode(StatusCodes.Status403Forbidden);
        private static IResult Reply(string state, string? review = null) =>
            Results.Ok(new CorporateNamedAccountSetup(state, review));

        private static async Task<CorporateNamedAccountSetupCommand?> ReadCommandAsync(HttpRequest request, CancellationToken token)
        {
            if (!request.HasJsonContentType() || request.ContentLength is > CorporateNamedAccountSetup.MaximumBytes) return null;
            byte[] data = new byte[CorporateNamedAccountSetup.MaximumBytes + 1];
            int length = 0;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                while (length < data.Length)
                {
                    int read = await request.Body.ReadAsync(data.AsMemory(length), timeout.Token);
                    if (read == 0) break;
                    length += read;
                }
                if (length == data.Length) return null;
                using var document = JsonDocument.Parse(data.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 2 });
                if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
                string? step = null, review = null;
                bool sawReview = false;
                foreach (var field in document.RootElement.EnumerateObject())
                {
                    if (field.NameEquals("step") && step is null && field.Value.ValueKind == JsonValueKind.String)
                        step = field.Value.GetString();
                    else if (field.NameEquals("review") && !sawReview && field.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                    {
                        sawReview = true;
                        review = field.Value.GetString();
                    }
                    else return null;
                }
                return CorporateNamedAccountSetup.IsStep(step) && sawReview && (review is null || CorporateNamedAccountSetup.IsReview(review))
                    ? new(step!, review) : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException or OperationCanceledException or InvalidOperationException) { return null; }
        }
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
