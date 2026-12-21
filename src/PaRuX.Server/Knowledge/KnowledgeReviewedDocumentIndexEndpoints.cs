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

        RouteHandlerBuilder issues = app.MapPost("/api/v1/knowledge/sources/{id}/issues-reviewed",
            (string id, ReviewedDocumentIndexProof review, KnowledgeJobService svc, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return ReadIssues(svc, id, review, ct);
            });
        DesktopOwnerRouteExtensions.RequireDesktopOwner(issues);
        issues.WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048));

        RouteHandlerBuilder control = app.MapPost("/api/v1/knowledge/sources/{id}/control-reviewed",
            (string id, ReviewedDocumentIndexControl request, KnowledgeJobService svc, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return svc.ControlReviewedFolder(id, request, ct)
                    ? Results.NoContent() : Results.Conflict(new { error = "The reviewed indexing run changed. Refresh before retrying." });
            });
        DesktopOwnerRouteExtensions.RequireDesktopOwner(control);
        control.WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048));
    }

    internal static IResult ReadIssues(KnowledgeJobService svc, string id, ReviewedDocumentIndexProof review, CancellationToken ct) =>
        svc.ReviewFolderProblems(id, review, ct) is { } result
            ? Results.Ok(result)
            : Results.Conflict(new { error = "The exact completed indexing issues are not confirmed." });

    internal static IResult Status(HttpContext http, string id, KnowledgeJobService svc, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        KnowledgeJobStatus? job = svc.Status(id);
        bool owner = DesktopOwnerRouteExtensions.IsDesktopOwner(http);
        bool hasLiveRun = job?.ControlRevision is not null;
        ReviewedDocumentIndexProof? proof = owner && !hasLiveRun ? svc.ReviewFolderIndex(id, job, ct) : null;
        ReviewedDocumentIndexProof? control = owner && hasLiveRun ? svc.ReviewFolderControl(id, job, ct) : null;
        return KnowledgeSourceStatusResponse.Create(http, id, svc.Index, job, proof, control);
    }
}
