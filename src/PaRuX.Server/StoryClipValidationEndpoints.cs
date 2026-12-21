using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class StoryClipValidationEndpoints
{
    internal static async Task<IResult> Validate(HttpContext context, MediaJobService jobs)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Forbidden();
        var (request, refusal) = await ReadSelectionAsync(context);
        if (refusal != null) return refusal;
        if (request!.IncludeSubmittedVideoRoute) context.Response.Headers.CacheControl = "no-store";
        try
        {
            StoryClipCheckResult? result = await jobs.VerifyStoryClipsAsync(request!, context.RequestAborted);
            return result == null
                ? Results.NotFound(new { error = "The exact completed story clips could not be verified." })
                : Results.Ok(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Problem("Story clip receipts are temporarily unavailable.", statusCode: 503);
        }
    }

    internal static async Task<IResult> Recover(HttpContext context, MediaJobService jobs)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Forbidden();
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        const int cap = 1024;
        if (context.Request.ContentLength is > cap) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            byte[] body = new byte[cap + 1];
            int total = await context.Request.Body.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false,
                cancellationToken: deadline.Token);
            if (total > cap) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            var request = JsonSerializer.Deserialize<StoryClipRecoveryRequest>(body.AsSpan(0, total),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    AllowDuplicateProperties = false,
                    PropertyNameCaseInsensitive = false,
                    UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                    MaxDepth = 3
                });
            if (!StoryClipProvenance.ValidRecovery(request)) return Results.BadRequest();
            if (await jobs.RecoverStoryClipAsync(request!, deadline.Token) is not { } recovered) return Results.NotFound();
            context.Response.RegisterForDispose(recovered.Stream);
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["X-PaRuX-Story-SHA256"] = recovered.Witness.Sha256;
            context.Response.Headers["X-PaRuX-Story-Job"] = request!.JobId;
            context.Response.ContentLength = recovered.Witness.SizeBytes;
            return Results.Stream(recovered.Stream, recovered.Witness.MediaType);
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status408RequestTimeout);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    internal static async Task<IResult> ProvisionRuntime(HttpContext context)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Forbidden();
        if (!StoryManagedFfmpeg.SupportedPlatform)
            return Results.Problem("The local story encoder requires Windows x64.", statusCode: 409);
        if (!string.Equals(context.Request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (context.Request.ContentLength is > StoryManagedFfmpeg.MaximumWheelBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            bool installed = await StoryRuntimeProvisioner.ProvisionAsync(context.Request.Body, timeout.Token);
            return Results.Ok(new { status = installed ? "runtime-provisioned" : "runtime-already-verified" });
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem("Runtime provisioning exceeded its local time limit.", statusCode: 408);
        }
        catch (InvalidDataException)
        {
            return Results.Problem("The wheel did not verify against the reviewed Story encoder release, or the managed runtime is inconsistent.", statusCode: 422);
        }
        catch (UnavailableDuringGamingException)
        {
            return Results.Problem("End Gaming Mode before preparing the local story runtime.", statusCode: 409);
        }
        catch (InvalidOperationException)
        {
            return Results.Problem("Story runtime provisioning is already running.", statusCode: 409);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Problem("The verified story runtime could not be saved.", statusCode: 503);
        }
    }

    internal static async Task<IResult> Assemble(HttpContext context, MediaJobService jobs)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Forbidden();
        var (request, refusal) = await ReadSelectionAsync(context);
        if (refusal != null) return refusal;
        return await AssembleSelected(context, jobs, request!, narration: null);
    }

    internal static async Task<IResult> AssembleFadeJoins(HttpContext context, MediaJobService jobs)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Forbidden();
        var (request, refusal) = await ReadSelectionAsync(context, exactFadeSelection: true);
        if (refusal != null) return refusal;
        return await AssembleSelected(context, jobs, request!, narration: null, fadeJoins: true);
    }

    internal static async Task<IResult> AssemblePortrait(HttpContext context, MediaJobService jobs)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Forbidden();
        var (request, refusal) = await ReadSelectionAsync(context);
        if (refusal != null) return refusal;
        return await AssembleSelected(context, jobs, request!, narration: null, portrait: true);
    }

    internal static Task<IResult> AssembleNarrated(HttpContext context, MediaJobService jobs) =>
        AssembleNarratedCore(context, jobs, portrait: false);

    internal static Task<IResult> AssembleNarratedPortrait(HttpContext context, MediaJobService jobs) =>
        AssembleNarratedCore(context, jobs, portrait: true);

    private static async Task<IResult> AssembleNarratedCore(HttpContext context, MediaJobService jobs, bool portrait)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Forbidden();
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        const int cap = StoryNarratedExportRequest.MaximumJsonBytes;
        if (context.Request.ContentLength is > cap) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[32 * 1024];
        while (true)
        {
            int read = await context.Request.Body.ReadAsync(chunk.AsMemory(), context.RequestAborted);
            if (read == 0) break;
            if (buffer.Length > cap - read) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            buffer.Write(chunk, 0, read);
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
                new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            var request = document.RootElement.Deserialize<StoryNarratedExportRequest>(new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
            });
            if (request?.HoldLastFrameForNarration == true && portrait)
                return Results.BadRequest(new { code = "invalid_story_narration" });
            if (StoryNarrationTrack.Admit(request) is { } track)
                return await AssembleSelected(context, jobs, request!.Selection, track, portrait);
        }
        catch (JsonException) { }
        return Results.BadRequest(new { code = "invalid_story_narration" });
    }

    private static async Task<IResult> AssembleSelected(HttpContext context, MediaJobService jobs,
        StoryClipCheckRequest request, StoryNarrationTrack? narration, bool portrait = false, bool fadeJoins = false)
    {
        try
        {
            StoryAssemblyOutput? output = await jobs.AssembleStoryClipsAsync(request, context.RequestAborted, narration, portrait, fadeJoins);
            if (output == null) return Results.NotFound(new { code = "missing_clip_receipt" });
            // Backstop for pipelines that fail before invoking the file result; disposal is idempotent.
            context.Response.RegisterForDispose(output);
            return new CompletedStoryFile(output, holdNarration: narration?.HoldLastFrame == true, fadeJoins: fadeJoins);
        }
        catch (StoryRuntimeUnavailableException)
        {
            return Results.Json(new { code = "story_runtime_unavailable" }, statusCode: 409);
        }
        catch (StoryFadeJoinTooShortException)
        {
            return Results.Json(new { code = "story_clip_too_short_for_fade" }, statusCode: 422);
        }
        catch (StoryNarrationTooLongException)
        {
            return Results.Json(new { code = "story_narration_longer_than_scene" }, statusCode: 422);
        }
        catch (Exception ex) when (ex is StoryEncoderStillRunningException || ex.InnerException is StoryEncoderStillRunningException)
        {
            return Results.Json(new { code = "encoder_termination_unconfirmed" }, statusCode: 503);
        }
        catch (UnavailableDuringGamingException)
        {
            return Results.Json(new { code = "gaming_active" }, statusCode: 409);
        }
        catch (TimeoutException)
        {
            return Results.Json(new { code = "story_assembly_timeout" }, statusCode: 408);
        }
        catch (InvalidDataException)
        {
            return Results.Json(new { code = "unsupported_or_changed_clip" }, statusCode: 422);
        }
        catch (InvalidOperationException)
        {
            return Results.Json(new { code = "story_assembly_busy" }, statusCode: 409);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Json(new { code = "local_storage_unavailable" }, statusCode: 503);
        }
    }

    internal sealed class CompletedStoryFile(StoryAssemblyOutput output, TimeSpan? sendLimit = null, bool holdNarration = false, bool fadeJoins = false) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            using (output)
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted))
            {
                deadline.CancelAfter(sendLimit ?? TimeSpan.FromSeconds(30));
                try
                {
                    await output.TransferAsync(context.Response.Body, () =>
                    {
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        context.Response.ContentType = "video/mp4";
                        context.Response.ContentLength = output.SizeBytes;
                        context.Response.Headers["Cache-Control"] = "no-store";
                        context.Response.Headers["X-PaRuX-Story-SHA256"] = output.Sha256;
                        if (holdNarration)
                            context.Response.Headers[StoryNarratedExportRequest.NarrationHoldHeader] = StoryNarratedExportRequest.NarrationHoldMode;
                        if (fadeJoins)
                            context.Response.Headers[StoryFadeJoinContract.HeaderName] = StoryFadeJoinContract.Mode;
                    }, deadline.Token).ConfigureAwait(false);
                }
                catch (InvalidDataException) when (!context.Response.HasStarted)
                {
                    context.Response.Clear();
                    await Results.Json(new { code = "invalid_story_output" }, statusCode: 422).ExecuteAsync(context);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    // Incomplete or unconfirmed deliveries must not look like a successful MP4.
                    context.Abort();
                }
            }
        }
    }

    private static IResult Forbidden() => Results.StatusCode(StatusCodes.Status403Forbidden);

    private static async Task<(StoryClipCheckRequest? Request, IResult? Refusal)> ReadSelectionAsync(HttpContext context, bool exactFadeSelection = false)
    {
        // A storyboard has at most 12 clip tuples. Read a fixed bound before deserializing.
        const int maxRequestBytes = 8192;
        if (!context.Request.HasJsonContentType())
            return (null, Results.StatusCode(StatusCodes.Status415UnsupportedMediaType));
        if (context.Request.ContentLength is > maxRequestBytes)
            return (null, Results.StatusCode(StatusCodes.Status413PayloadTooLarge));
        byte[] body = new byte[maxRequestBytes + 1];
        int total = 0;
        while (total < body.Length)
        {
            int read = await context.Request.Body.ReadAsync(body.AsMemory(total), context.RequestAborted);
            if (read == 0) break;
            total += read;
        }
        if (total > maxRequestBytes) return (null, Results.StatusCode(StatusCodes.Status413PayloadTooLarge));

        try
        {
            JsonSerializerOptions options = new(JsonSerializerDefaults.Web);
            if (exactFadeSelection)
            {
                options.AllowDuplicateProperties = false;
                options.PropertyNameCaseInsensitive = false;
                options.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow;
            }
            StoryClipCheckRequest? request = JsonSerializer.Deserialize<StoryClipCheckRequest>(body.AsSpan(0, total), options);
            if (StoryClipProvenance.ValidRequest(request)
                && (!exactFadeSelection || request is { IncludeSubmittedVideoRoute: false, Clips.Count: >= 2 }))
                return (request, null);
        }
        catch (JsonException) { }
        return (null, Results.BadRequest(new { error = "A valid ordered story clip request is required." }));
    }
}
