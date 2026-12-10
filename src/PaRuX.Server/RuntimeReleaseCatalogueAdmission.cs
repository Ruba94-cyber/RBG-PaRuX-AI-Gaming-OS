namespace PaRuX.Server;

/// <summary>Scopes explicit runtime release-catalogue reads to the original Internet period.</summary>
internal static class RuntimeReleaseCatalogueAdmission
{
    internal static async Task<IResult> RunAsync(HttpContext context, InternetSettingsService internet,
        CancellationToken caller, Func<RuntimeDependencyInternetAdmission, CancellationToken, Task<IResult>> lookup)
    {
        context.Response.Headers.CacheControl = "no-store";
        caller.ThrowIfCancellationRequested();
        RuntimeDependencyInternetAdmission? admission = RuntimeDependencyInternetAdmission.Capture(internet);
        if (admission is null) return Unavailable();

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(caller, admission.Epoch);
        try
        {
            // The runtime services use the same admission at each outbound release-feed request.
            IResult result = await lookup(admission, operation.Token);
            caller.ThrowIfCancellationRequested();
            return admission.IsCurrent ? new CurrentEpochResult(admission, caller, result) : Unavailable();
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException
            or HttpRequestException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            caller.ThrowIfCancellationRequested();
            if (!admission.IsCurrent) return Unavailable();
            throw;
        }
    }

    private sealed class CurrentEpochResult(
        RuntimeDependencyInternetAdmission admission, CancellationToken caller, IResult result) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            // A successful HTTP result may still be waiting for response execution when consent changes.
            caller.ThrowIfCancellationRequested();
            return (admission.IsCurrent ? result : Unavailable()).ExecuteAsync(context);
        }
    }

    private static IResult Unavailable() => Results.Json(new
    {
        error = "The original Internet permission is unavailable. Enable Internet if needed and retry the runtime catalogue.",
        code = "runtime_catalog_internet_unavailable"
    }, statusCode: StatusCodes.Status503ServiceUnavailable);
}
