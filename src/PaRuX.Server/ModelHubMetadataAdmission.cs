using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Scopes interactive model search and repository details to the authorized Internet period.</summary>
internal static class ModelHubMetadataAdmission
{
    internal static async Task<IResult> RunAsync<T>(HttpContext context, InternetSettingsService internet,
        CancellationToken caller, Func<CancellationToken, Task<T>> lookup, bool reportInvalidDataAsBadRequest = false)
    {
        context.Response.Headers.CacheControl = "no-store";

        // Corporate Lite has no general Internet switch; its separate, explicit launch opt-in
        // permits this existing Hugging Face model lane without authorizing other Web traffic.
        bool corporateModelLane = CorporateMode.ModelDownloadsAllowed;
        CancellationToken epoch = corporateModelLane ? CancellationToken.None : internet.SwitchOffToken;
        bool IsCurrent() => !ModelNetworkPolicy.IsOffline()
            && (corporateModelLane ? CorporateMode.ModelDownloadsAllowed
                : !epoch.IsCancellationRequested && internet.SwitchOffToken == epoch);

        if (!IsCurrent()) return Unavailable();

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(caller, epoch);
        try
        {
            Task<T> Start()
            {
                operation.Token.ThrowIfCancellationRequested();
                return lookup(operation.Token);
            }

            // Start the async lookup while the admitted period is current. The lock
            // covers synchronous dispatch, not physical sends or the awaited transport.
            Task<T> pending = corporateModelLane ? Start() : internet.UseEnabledEpoch(epoch, Start);
            T result = await pending;
            caller.ThrowIfCancellationRequested();
            return new CurrentEpochResult(IsCurrent, caller, Results.Ok(result));
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException
            or IOException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException)
        {
            caller.ThrowIfCancellationRequested();
            if (!IsCurrent()) return Unavailable();
            if (reportInvalidDataAsBadRequest && ex is InvalidDataException invalidData)
                return new CurrentEpochResult(IsCurrent, caller, Results.BadRequest(new { error = invalidData.Message }));
            throw;
        }
    }

    private sealed class CurrentEpochResult(Func<bool> isCurrent, CancellationToken caller, IResult result) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            // HTTP response execution is the last application-level admission point.
            // Bytes already emitted as part of an admitted response cannot be recalled.
            caller.ThrowIfCancellationRequested();
            return (isCurrent() ? result : Unavailable()).ExecuteAsync(context);
        }
    }

    private static IResult Unavailable() => Results.Json(new
    {
        error = "Online model metadata is unavailable while Internet access is off.",
        code = "model_metadata_internet_unavailable"
    }, statusCode: StatusCodes.Status503ServiceUnavailable);
}
