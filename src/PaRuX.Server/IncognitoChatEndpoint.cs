using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Private text inference is separate from the shared-history, context, tool and cloud paths.</summary>
internal static class IncognitoChatEndpoint
{
    internal const string Route = "/api/v1/chat/incognito/completions";
    private const int MaximumBodyBytes = 256 * 1024;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        // The dedicated privacy boundary accepts one canonical wire shape.
        // Otherwise case aliases bind to the same DTO property as the exact
        // spelling even though the duplicate-property check sees two names.
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12
    };

    internal static Task RunAsync(HttpContext context, LocalRuntimeService runtime) =>
        HandleAsync(context, (request, ct) => ForwardAsync(request, context.Response, runtime, ct));

    // The local-runtime transport is supplied only after authorization and validation, so negative
    // tests can exercise the actual HTTP body boundary without launching or contacting any model.
    internal static async Task HandleAsync(HttpContext context, Func<ChatCompletionRequest, CancellationToken, Task> forward)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)
            && !(context.Items["PaRuXOwner"] is string owner
                && owner.StartsWith("device:", StringComparison.Ordinal) && owner.Length > "device:".Length))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (!context.Request.HasJsonContentType())
        {
            response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }
        if (context.Request.ContentLength > MaximumBodyBytes)
        {
            response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        CancellationToken ct = context.RequestAborted;
        var (request, oversized) = await ReadPrivateRequestAsync(context.Request.Body, ct).ConfigureAwait(false);
        if (oversized)
        {
            response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }
        if (!IsPrivateText(request))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await response.WriteAsJsonAsync(new { error = new
            {
                message = "Incognito accepts only text from this conversation, without saved context, tools, or attachments."
            } }, ct);
            return;
        }
        await forward(request!, ct).ConfigureAwait(false);
    }

    private static async Task<(ChatCompletionRequest? Request, bool Oversized)> ReadPrivateRequestAsync(
        Stream body, CancellationToken ct)
    {
        var bytes = new byte[MaximumBodyBytes + 1];
        try
        {
            int read = await body.ReadAtLeastAsync(bytes, bytes.Length, false, ct).ConfigureAwait(false);
            if (read > MaximumBodyBytes) return (null, true);
            try
            {
                return (JsonSerializer.Deserialize<ChatCompletionRequest>(bytes.AsSpan(0, read), Wire), false);
            }
            catch (JsonException)
            {
                return (null, false);
            }
        }
        finally
        {
            // Clear our raw request copy before writing any response or starting a potentially
            // long-lived inference stream. Only the parsed request is needed after this point.
            Array.Clear(bytes);
        }
    }

    private static bool IsPrivateText(ChatCompletionRequest? request) =>
        request is
        {
            Incognito: true, Stream: true, ConversationId: null, IncludeConversationHistory: false,
            Documents: null, ComputerUseConsent: false, SkillId: null, SkillParameters.Count: 0,
            ForcedModelRoute: null, PresetId: null, Messages.Count: > 0 and <= 128
        }
        && ChatSamplingOptions.Validate(request) is null
        && request.Messages.All(m => m is { Role: "system" or "user" or "assistant", Content: not null,
            Images.Count: 0, Audio.Count: 0 })
        && request.Messages[^1].Role == (request.ContinueFinalMessage ? "assistant" : "user");

    internal static JsonObject BuildLocalPayload(ChatCompletionRequest request, string alias)
    {
        var payload = new JsonObject
        {
            ["model"] = alias,
            ["messages"] = new JsonArray(request.Messages.Select(m => (JsonNode)new JsonObject
                { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
            ["stream"] = true,
            ["cache_prompt"] = false,
            ["n_cache_reuse"] = 0,
            ["stream_options"] = new JsonObject { ["include_usage"] = true }
        };
        ChatSamplingOptions.Apply(payload, request);
        ChatProxyService.ApplyContinuation(payload, request, usesExternalProvider: false);
        return payload;
    }

    private static async Task ForwardAsync(ChatCompletionRequest request, HttpResponse downstream,
        LocalRuntimeService runtime, CancellationToken aborted)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(aborted, runtime.GamingCancellationToken);
        CancellationToken ct = linked.Token;
        using var execution = MediaExecutionCoordinator.EnterContextScope();
        try
        {
            // Do not change global routing preferences or load a different model for this text turn.
            // If cold, locally prepare the configured resident; no fallback to another provider.
            await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
            await using var text = await runtime.AcquireTextInferenceAsync("chat:incognito", ct);
            var launch = LocalAiProcessManager.GetVerifiedTextLaunchBinding();
            string endpoint = LocalRuntimeService.CurrentManagedProviderEndpoint;
            bool StillCurrent() => launch is not null && !runtime.GamingMode && !runtime.IsGamingEpochClosed
                && !GamingHardOffWatch.MarkerActive() && !ct.IsCancellationRequested
                && endpoint == LocalRuntimeService.CurrentManagedProviderEndpoint
                && ReferenceEquals(launch, LocalAiProcessManager.GetVerifiedTextLaunchBinding());
            if (launch?.Descriptor?.ModelAlias is not { Length: > 0 and <= 128 } alias
                || !alias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || !StillCurrent())
            {
                await UnavailableAsync(downstream, aborted).ConfigureAwait(false);
                return;
            }

            var uri = new Uri(endpoint);
            using var client = new HttpClient(new ManagedRuntimeKeyHandler(AttestedLoopbackHttp.CreateHandler(
                server => server.Address.Equals(IPAddress.Loopback) && server.Port == uri.Port && StillCurrent()
                    ? [launch.Identity] : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false,
                connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy)))
            { Timeout = Timeout.InfiniteTimeSpan };
            using var upstream = new HttpRequestMessage(HttpMethod.Post, new Uri(uri, "/v1/chat/completions"))
            {
                Content = JsonContent.Create(BuildLocalPayload(request, alias))
            };
            using var answer = await client.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!answer.IsSuccessStatusCode || !StillCurrent())
            {
                await UnavailableAsync(downstream, aborted).ConfigureAwait(false);
                return;
            }

            downstream.StatusCode = StatusCodes.Status200OK;
            downstream.ContentType = "text/event-stream";
            downstream.Headers["X-Accel-Buffering"] = "no";
            await using var stream = await answer.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await ChatProxyService.PumpRawAsync(reader, downstream, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException)
        {
            // Do not echo provider exceptions or write a false completion after partial output.
            if (!downstream.HasStarted) await UnavailableAsync(downstream, aborted).ConfigureAwait(false);
            else downstream.HttpContext.Abort();
        }
    }

    private static Task UnavailableAsync(HttpResponse downstream, CancellationToken ct)
    {
        downstream.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return downstream.WriteAsJsonAsync(new { error = new
        {
            message = "Incognito needs a verified PaRuX-managed local text model. No other provider was contacted."
        } }, ct);
    }
}
