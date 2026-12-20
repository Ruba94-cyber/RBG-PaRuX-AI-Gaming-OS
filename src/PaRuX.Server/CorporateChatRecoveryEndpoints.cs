using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class CorporateChatRecoveryEndpoints
{
    internal const string ReviewRoute = "/api/v1/models/corporate-chat-recovery/review";
    internal const string ApplyRoute = "/api/v1/models/corporate-chat-recovery";

    private static readonly CorporateChatRecovery Recovery = new(
        () => CorporateMode.IsActive, () => LocalAiPaths.CorporateChatRecoveryOverridePath,
        () => ModelDownloadService.ModelsDirectory, LocalAiPaths.ObserveBundledCorporateCpuRuntime,
        LocalAiPaths.SaveReviewedCorporateChatRecovery);

    internal static void MapCorporateChatRecovery(this IEndpointRouteBuilder app, CorporateChatRecovery? recovery = null)
    {
        recovery ??= Recovery;
        app.MapPost(ReviewRoute, (HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return recovery.Review(ct) is { } review ? Results.Ok(review) : Unavailable();
        }).RequireDesktopOwner();
        app.MapPost(ApplyRoute, (ApplyCorporateChatRecoveryRequest request, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return recovery.Apply(request.ReviewId, ct) is { } result ? Results.Ok(result) : Unavailable();
        }).RequireDesktopOwner();

        static IResult Unavailable() => Results.Conflict(new { error = "An exact packaged Chat recovery could not be confirmed." });
    }
}
