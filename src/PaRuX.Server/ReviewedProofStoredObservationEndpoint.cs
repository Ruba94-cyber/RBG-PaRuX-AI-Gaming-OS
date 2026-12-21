using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Answers about one explicitly reviewed persisted proof. No writer, runtime or proof provider is reachable here.</summary>
internal static class ReviewedProofStoredObservationEndpoint
{
    private const int MaximumBodyBytes = 4096;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 6
    };

    internal static void Map(WebApplication app)
    {
        app.MapPost(ReviewedProofStoredObservationRequest.Route, (HttpContext context, CandidateRecommendationStore store) =>
            HandleAsync(context, store.Load, () => DateTimeOffset.UtcNow))
            .RequireDesktopOwner()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaximumBodyBytes));
    }

    internal static async Task<IResult> HandleAsync(HttpContext context, Func<CandidateRecommendationSnapshot> readStore,
        Func<DateTimeOffset> utcNow)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!CandidateUtilityEndpoints.IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (context.Request.ContentLength > MaximumBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (context.Request.QueryString.HasValue) return Results.BadRequest();

        CancellationToken caller = context.RequestAborted;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
        using var body = new BoundedReadStream(context.Request.Body, MaximumBodyBytes);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        ReviewedProofStoredObservationRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<ReviewedProofStoredObservationRequest>(body, Wire, budget.Token)
                .ConfigureAwait(false);
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (InvalidDataException) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && budget.IsCancellationRequested)
        { return Results.StatusCode(StatusCodes.Status408RequestTimeout); }

        var requested = utcNow();
        if (request is null || !request.IsFreshAt(requested)
            || ReviewedProofPromotionBinding.Capture(request.ExpectedGeneration, request.CandidateKey,
                request.ManagedFileName, request.Challenger, request.Comparison) is not { } exact)
            return Results.BadRequest();

        bool matches = false;
        DateTimeOffset observed = requested;
        try
        {
            budget.Token.ThrowIfCancellationRequested();
            DateTime? first = ExactActiveCommit(readStore(), exact, request.DispatchedUtc, utcNow());
            budget.Token.ThrowIfCancellationRequested();
            if (first is not null)
            {
                var current = readStore();
                observed = utcNow();
                matches = request.IsFreshAt(observed) && observed >= requested
                    && ExactActiveCommit(current, exact, request.DispatchedUtc, observed) == first;
            }
            else observed = utcNow();
            budget.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && budget.IsCancellationRequested)
        { return Results.StatusCode(StatusCodes.Status408RequestTimeout); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        return Results.Ok(new ReviewedProofStoredObservation(matches, observed));
    }

    // Existing begin and commit each increment the store generation. A different, pending,
    // reverted or superseded generation cannot establish the currently stored reviewed proof.
    // The witness is not causal evidence about the lost request or evidence of live model load.
    private static DateTime? ExactActiveCommit(CandidateRecommendationSnapshot snapshot, ReviewedProofPromotionBinding exact,
        DateTimeOffset dispatchedUtc, DateTimeOffset observedUtc) =>
        snapshot.Generation == exact.ExpectedGeneration + 2 && snapshot.GetActiveRecord() is { } active
        && active.PromotedUtc.Kind == DateTimeKind.Utc && active.PromotedUtc >= dispatchedUtc.UtcDateTime
        && active.PromotedUtc <= observedUtc.UtcDateTime && exact.Matches(active.Proof, exact.ExpectedGeneration)
            ? active.PromotedUtc : null;
}
