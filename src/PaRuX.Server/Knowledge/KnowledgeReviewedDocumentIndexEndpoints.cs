using PaRuX.Contracts;

namespace PaRuX.Server.Knowledge;

internal static class KnowledgeReviewedDocumentIndexEndpoints
{
    internal static void MapStart(IEndpointRouteBuilder app)
    {
        RouteHandlerBuilder start = app.MapPost("/api/v1/knowledge/sources/{id}/index-reviewed",
            (string id, ReviewedDocumentIndexProof review, KnowledgeJobService svc, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return svc.StartReviewedFolderIndex(id, review, ct) is { } receipt
                    ? Results.Json(receipt, statusCode: StatusCodes.Status202Accepted)
                    : Results.Conflict(new { error = "The reviewed folder or indexing state changed. Refresh before retrying." });
            });
        DesktopOwnerRouteExtensions.RequireDesktopOwner(start);
    }

    internal static IResult Status(HttpContext http, string id, KnowledgeJobService svc, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        KnowledgeJobStatus? job = svc.Status(id);
        ReviewedDocumentIndexProof? proof = DesktopOwnerRouteExtensions.IsDesktopOwner(http)
            ? svc.ReviewFolderIndex(id, job, ct) : null;
        return KnowledgeSourceStatusResponse.Create(http, id, svc.Index, job, proof);
    }
}
