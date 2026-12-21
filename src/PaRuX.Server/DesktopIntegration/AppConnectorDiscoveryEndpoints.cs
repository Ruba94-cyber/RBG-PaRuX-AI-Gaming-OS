using PaRuX.Contracts;

namespace PaRuX.Server.DesktopIntegration;

internal static class AppConnectorDiscoveryEndpoints
{
    internal static void MapAppConnectorDiscovery(WebApplication app)
    {
        app.MapGet("/api/v2/connectors", (DesktopIntegrationService sources, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(AppConnectorDiscoveryCatalog.Describe(sources));
        }).RequireDesktopOwner();

        app.MapGet(LocalSourcePreviewReceipt.Route, PreviewLocalSelection).RequireDesktopOwner();
        app.MapPost(LocalSourceRemovalRequest.Route, RemoveLocalSelection).RequireDesktopOwner();
    }

    internal static IResult PreviewLocalSelection(string id, Guid? revision, int? limit,
        DesktopIntegrationService sources, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (revision is not Guid expected || expected == Guid.Empty)
            return Results.BadRequest(new { error = "An exact local source selection is required." });
        try
        {
            int take = Math.Clamp(limit ?? 20, 1, 100);
            var items = sources.ReadReviewedSelection(id, expected, new DesktopReadLimits(MaxItems: take), context.RequestAborted)
                .Select(item => new DesktopIntegrationItem
                {
                    SourceId = item.SourceId,
                    Kind = item.Kind,
                    Id = item.Id,
                    Title = item.Title,
                    Subtitle = item.Subtitle,
                    Timestamp = item.Timestamp,
                    Excerpt = item.WholeSlideExcerpt(400) ?? (item.Body.Length <= 400 ? item.Body : item.Body[..400] + "…"),
                    Location = item.Location
                }).ToList();
            context.RequestAborted.ThrowIfCancellationRequested();
            return Results.Ok(new LocalSourcePreviewReceipt(id, expected, items));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (InvalidDataException) { return Results.BadRequest(new { error = "Unknown local source." }); }
        catch (InvalidOperationException)
        {
            return Results.Conflict(new { error = "The local source selection changed or is paused. Refresh before trying again." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Problem("That source could not be read right now.");
        }
    }

    internal static IResult RemoveLocalSelection(string id, LocalSourceRemovalRequest? request,
        DesktopIntegrationService sources, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (request is null || request.SelectionRevision == Guid.Empty)
            return Results.BadRequest(new { error = "An exact local source selection is required." });
        try
        {
            return sources.RemoveReviewedSelection(id, request.SelectionRevision) is { } removed
                ? Results.Ok(removed)
                : Results.Conflict(new { error = "The local source selection changed. Refresh before trying again." });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Problem("The local source removal could not be saved.");
        }
    }
}

internal static class AppConnectorDiscoveryCatalog
{
    // Discover only actual registered local sources. The public shape deliberately does
    // not use GetStatuses, which probes candidate paths and includes paths/read errors.
    internal static AppConnectorDiscoveryResponse Describe(DesktopIntegrationService sources)
    {
        IReadOnlySet<string> configured = sources.ConfiguredSourceIds();
        var descriptors = new List<AppConnectorDescriptor>();

        foreach (DesktopSourceDefinition source in DesktopIntegrationCatalog.All)
        {
            AppConnectorResourceKind kind;
            switch (source.Reader)
            {
                case DesktopSourceReader.MarkdownVault: kind = AppConnectorResourceKind.Notes; break;
                case DesktopSourceReader.OfficeDocuments: kind = AppConnectorResourceKind.Documents; break;
                case DesktopSourceReader.EmlFolder:
                case DesktopSourceReader.MboxFolder: kind = AppConnectorResourceKind.MailExport; break;
                case DesktopSourceReader.IcsCalendar: kind = AppConnectorResourceKind.CalendarExport; break;
                case DesktopSourceReader.ChromiumBookmarks: kind = AppConnectorResourceKind.Bookmarks; break;
                default: continue; // An unsupported new reader does not get a capability until classified.
            }
            descriptors.Add(new AppConnectorDescriptor(
                source.Id, Version: 1, source.DisplayName, kind,
                AppConnectorTransport.LocalFiles,
                AppConnectorAuthorization.DesktopOwnerAndExplicitSourceSelection,
                configured.Contains(source.Id)
                    ? AppConnectorSelection.SelectionSavedUnverified
                    : AppConnectorSelection.RequiresLocalSelection,
                AppConnectorOfflineScope.RequiresAvailableLocalFiles,
                new[] { AppConnectorCapability.ReadOnlyPreview }));
        }

        return new AppConnectorDiscoveryResponse(SchemaVersion: 1, DiscoveryRequiresOnline: false, descriptors);
    }
}
