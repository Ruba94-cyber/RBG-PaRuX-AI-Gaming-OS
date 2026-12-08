using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class PairedGgufOfferEndpoints
{
    internal const string Offers = "/api/v2/mobile/model-download-offers";
    internal const string OwnerGrant = "/api/v1/models/paired-gguf/grant";
    private const int BodyLimit = 2048;
    private static readonly SemaphoreSlim ReviewSlots = new(2, 2);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 3
    };

    internal sealed record GrantRequest(string DeviceId, bool? Enabled, bool Confirm);
    internal sealed record OfferRequest(Guid RequestId, string RepoId, string Revision, string RepositoryPath);
    internal sealed record ConfirmRequest(Guid RequestId, bool Confirm);

    internal static void MapPairedGgufOffers(this WebApplication app)
    {
        app.MapPost(OwnerGrant, async (PairedGgufOfferLedger ledger, PrincipalRoleStore roles, RemoteAccessService remote,
            HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (CorporateMode.IsActive) return Results.StatusCode(StatusCodes.Status403Forbidden);
            GrantRequest? request = await ReadBodyAsync<GrantRequest>(context);
            if (request is not { Confirm: true, Enabled: { } enable } || !PairedGgufOfferLedger.ValidDevice(request.DeviceId))
                return Results.BadRequest(new { error = "invalid_paired_model_grant" });
            if (enable && !HasOperatorAccess(request.DeviceId, roles, remote))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (context.RequestAborted.IsCancellationRequested)
                return Results.StatusCode(StatusCodes.Status408RequestTimeout);
            return ledger.SetOwnerGrant(request.DeviceId, enable) ? Results.NoContent()
                : Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }).RequireDesktopOwner();

        app.MapPost(Offers, async (PairedGgufOfferLedger ledger, ModelDownloadService models, LocalRuntimeService runtime,
            PrincipalRoleStore roles, RemoteAccessService remote, InternetSettingsService internet, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (OperatorDevice(context, roles, remote) is not { } peer)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (ledger.AvailableGrant(peer) is not { } epoch)
                return Results.Conflict(new { error = "paired_model_owner_grant_required" });
            if (runtime.GamingMode || ModelNetworkPolicy.IsOffline() || !internet.GetEnabled()) return NotAvailable();
            OfferRequest? request = await ReadBodyAsync<OfferRequest>(context);
            if (request is null || request.RequestId == Guid.Empty)
                return Results.BadRequest(new { error = "invalid_paired_model_selection" });
            if (!ReviewSlots.Wait(0)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            try
            {
                using var review = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, internet.SwitchOffToken);
                PairedGgufOfferSelection pin = await models.ResolvePairedOfficialGgufAsync(
                    request.RepoId, request.Revision, request.RepositoryPath, review.Token);
                if (!HasOperatorAccess(peer, roles, remote)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (runtime.GamingMode || ModelNetworkPolicy.IsOffline() || !internet.GetEnabled()) return NotAvailable();
                context.RequestAborted.ThrowIfCancellationRequested();
                PairedGgufIssueResult issued = ledger.Issue(peer, request.RequestId, pin, epoch);
                return issued.Offer is { } offer ? Results.Ok(offer) : Reject(issued.Outcome);
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            { return NotAvailable(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
            { return NotAvailable(); }
            finally { ReviewSlots.Release(); }
        });

        app.MapGet(Offers + "/{offerId}", (string offerId, PairedGgufOfferLedger ledger, ModelDownloadService models,
            PrincipalRoleStore roles, RemoteAccessService remote, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (OperatorDevice(context, roles, remote) is not { } peer)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return ledger.ReadReceipt(peer, offerId) is { } receipt ? ReceiptResult(receipt, models) : Results.NotFound();
        });

        app.MapPost(Offers + "/{offerId}/start", async (string offerId, PairedGgufOfferLedger ledger,
            ModelDownloadService models, LocalRuntimeService runtime, PrincipalRoleStore roles,
            RemoteAccessService remote, InternetSettingsService internet, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (OperatorDevice(context, roles, remote) is not { } peer)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            ConfirmRequest? request = await ReadBodyAsync<ConfirmRequest>(context);
            if (request is not { Confirm: true } || request.RequestId == Guid.Empty)
                return Results.BadRequest(new { error = "invalid_paired_model_confirmation" });
            if (runtime.GamingMode || ModelNetworkPolicy.IsOffline() || !internet.GetEnabled()) return NotAvailable();
            if (!ReviewSlots.Wait(0)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            try
            {
                context.RequestAborted.ThrowIfCancellationRequested();
                PairedGgufClaimResult attempt = ledger.TryClaim(peer, offerId, request.RequestId, confirmed: true);
                if (attempt.Admission is not { } admission)
                    return attempt.Receipt is { } replay ? ReceiptResult(replay, models) : Reject(attempt.Outcome);

                CancellationToken internetEpoch = internet.SwitchOffToken;
                using var admissionCancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, internetEpoch);
                bool LiveAuthority() => HasOperatorAccess(peer, roles, remote) && !internetEpoch.IsCancellationRequested
                    && !runtime.GamingMode && !ModelNetworkPolicy.IsOffline();
                try
                {
                    if (ledger.OfferGrantEpoch(peer, offerId) is not { } epoch || ledger.AvailableGrant(peer) != epoch || !LiveAuthority())
                        return RecordRefusal();
                    PairedGgufOfferSelection expected = admission.Offer.Selection;
                    PairedGgufOfferSelection current = await models.ResolvePairedOfficialGgufAsync(
                        expected.RepoId, expected.Revision, expected.RepositoryPath, admissionCancellation.Token);
                    context.RequestAborted.ThrowIfCancellationRequested();
                    if (current != expected || !LiveAuthority() || !ledger.ReserveOwnerGrant(peer, epoch, admission))
                        return RecordRefusal();

                    ModelDownloadStatus? job = await models.StartPairedPinnedGgufAsync(current,
                        () => LiveAuthority() && ledger.MayOpenReservedTransfer(peer, epoch, admission),
                        () => LiveAuthority() && ledger.MayContinueReservedTransfer(peer, epoch, admission),
                        internetEpoch, admissionCancellation.Token);
                    bool accepted = job is not null && job.Status is not ("failed" or "cancelled");
                    ledger.Record(admission, job is null ? PairedGgufOfferState.AlreadyVerified
                        : accepted ? PairedGgufOfferState.Queued : PairedGgufOfferState.Refused, accepted ? job!.Id : null);
                    return ledger.ReadReceipt(peer, offerId) is { } receipt ? ReceiptResult(receipt, models) : NotAvailable();
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                {
                    ledger.Record(admission, PairedGgufOfferState.Uncertain);
                    throw;
                }
                catch (OperationCanceledException) when (internetEpoch.IsCancellationRequested)
                { return RecordRefusal(); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
                { return RecordRefusal(); }

                IResult RecordRefusal()
                {
                    ledger.Record(admission, PairedGgufOfferState.Refused);
                    return ledger.ReadReceipt(peer, offerId) is { } receipt ? ReceiptResult(receipt, models) : NotAvailable();
                }
            }
            finally { ReviewSlots.Release(); }
        });
    }

    private static string? OperatorDevice(HttpContext context, PrincipalRoleStore roles, RemoteAccessService remote)
    {
        if (context.Items["PaRuXOwner"] is not string owner || !owner.StartsWith("device:", StringComparison.Ordinal))
            return null;
        string peer = owner["device:".Length..];
        return HasOperatorAccess(peer, roles, remote) ? peer : null;
    }

    private static bool HasOperatorAccess(string peer, PrincipalRoleStore roles, RemoteAccessService remote) =>
        !CorporateMode.IsActive && PairedGgufOfferLedger.ValidDevice(peer)
        && remote.Enabled && remote.IsDevicePaired(peer) && roles.RoleOf("device:" + peer) == PrincipalRoles.Operator;

    private static IResult NotAvailable() => Results.Conflict(new { error = "paired_model_review_unavailable" });

    private static IResult Reject(PairedGgufLedgerOutcome outcome) => outcome switch
    {
        PairedGgufLedgerOutcome.NotFound => Results.NotFound(),
        PairedGgufLedgerOutcome.Invalid => Results.BadRequest(new { error = "invalid_paired_model_selection" }),
        PairedGgufLedgerOutcome.Expired => Results.Json(new { error = "paired_model_offer_expired" }, statusCode: 410),
        PairedGgufLedgerOutcome.Capacity => Results.StatusCode(StatusCodes.Status429TooManyRequests),
        _ => NotAvailable()
    };

    private static IResult ReceiptResult(PairedGgufOfferReceipt receipt, ModelDownloadService models)
    {
        string? status = receipt.DownloadId is { } id ? models.Get(id)?.Status : null;
        return Results.Ok(new { receipt.OfferId, receipt.OfferRequestId, receipt.StartRequestId,
            state = receipt.State.ToString(),
            transferStatus = status is "queued" or "downloading" or "retrying" or "paused" or "completed" or "failed" or "cancelled"
                ? status : null });
    }

    private static async Task<T?> ReadBodyAsync<T>(HttpContext context) where T : class
    {
        if (context.Request.QueryString.HasValue || context.Request.ContentLength > BodyLimit
            || !context.Request.HasJsonContentType())
            return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        using var bounded = new BoundedReadStream(context.Request.Body, BodyLimit);
        try
        {
            using JsonDocument document = await JsonDocument.ParseAsync(bounded,
                new JsonDocumentOptions { MaxDepth = 3 }, limit.Token);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!document.RootElement.EnumerateObject().All(property => seen.Add(property.Name))) return null;
            return document.RootElement.Deserialize<T>(Wire);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; }
    }
}
