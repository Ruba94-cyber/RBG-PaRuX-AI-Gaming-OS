using System.Net;
using PaRuX.Intelligence;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;

namespace PaRuX.Server;

/// <summary>OpenAI-compatible surface for third-party local/LAN clients (VS Code, OpenCode,
/// custom scripts) that already speak the OpenAI chat-completions protocol.
/// Deliberately a thin authenticated forward to whichever
/// model is loaded, NOT a reimplementation of ChatProxyService's memory/RAG/skills/persona
/// pipeline - that pipeline is PaRuX's own chat contract, this is a narrower,
/// protocol-compatible surface for external tools.
///
/// Both buffered completions and real OpenAI-style SSE streaming are supported. Streaming is a
/// byte-as-it-arrives proxy after the upstream provider accepts the request: PaRuX only rewrites
/// the upstream chunk's model id back to the logical role requested by the client and otherwise
/// preserves SSE event lines, including [DONE]. It never buffers a whole completion and calls it
/// streaming.
///
/// 2026-08-27 (closes this file's own "resolving a requested logical model to a freshly-loaded
/// runtime is Phase 8, separate and larger" gap now that Phase 8 - the Smart Model Router - is
/// real): "model" in the request body genuinely selects which of the 8 text roles gets loaded,
/// routed through the same IRoleRouter seam AgentWorkerService already uses. An external
/// OpenAI-compatible backend (LocalRuntimeService.UsesExternalProvider) has no role/GGUF concept
/// at all - that path remains a plain reachability probe before proxying.</summary>
public sealed partial class LocalApiServerService
{
    private static readonly HttpClient SharedHttp = new(ManagedRuntimePeers.CreateHandler()) { Timeout = TimeSpan.FromMinutes(5) };

    // Limits apply to provider content bytes before charset decoding. SSE
    // successes remain streaming and use the existing independent line bound.
    internal const int MaximumBufferedProviderBytes = 8 * 1024 * 1024;
    internal const int MaximumProviderDiagnosticBytes = 64 * 1024;

    private readonly LocalRuntimeService _runtime;
    private readonly IRoleRouter _router;
    private readonly HttpClient _http;
    private readonly Func<bool> _ownsRuntime;

    /// <summary>The optional HttpClient is a deterministic test seam. Normal DI construction does
    /// not register HttpClient here, so the shared long-lived client is used in production.</summary>
    public LocalApiServerService(
        LocalRuntimeService runtime,
        IRoleRouter router,
        HttpClient? httpClient = null,
        CodingModelSelectionService? codingSelection = null)
        : this(runtime, router, httpClient, () => runtime.ManagedRuntimeOwned, codingSelection)
    {
    }

    // Deterministic ownership seam for in-memory protocol tests. Production construction always
    // uses LocalRuntimeService's fresh, fail-closed OS listener ownership check.
    internal LocalApiServerService(LocalRuntimeService runtime, IRoleRouter router,
        HttpClient? httpClient, Func<bool> ownsRuntime, CodingModelSelectionService? codingSelection = null)
    {
        _ownsRuntime = ownsRuntime;
        _runtime = runtime;
        _router = router;
        _http = httpClient ?? SharedHttp;
        _codingSelection = codingSelection;
    }

    private readonly CodingModelSelectionService? _codingSelection;

    /// <summary>
    /// The coding role follows Core's measured coding-model choice when it has one; otherwise, or
    /// when that exact model cannot be admitted right now, the role's assigned model is used. The
    /// model that actually served the request is attributed to the running coding task(s).
    /// </summary>
    private async Task<RouteDecisionDto> ResolveRoleAsync(string role, CancellationToken cancellationToken)
    {
        if (_codingSelection == null
            || !string.Equals(role, CodingModelSelectionService.CodingRole, StringComparison.OrdinalIgnoreCase))
            return await _router.ResolveAsync(new RouteRequest { Role = role }, cancellationToken);

        string? note = null;
        RouteDecisionDto? routing = null;
        CodingModelSelectionDto? decision = null;
        try
        {
            decision = await _codingSelection.GetDecisionAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            note = "measured selection unavailable (" + ex.Message + "); assigned coding model used";
        }

        if (decision?.EffectiveSource == CodingModelSelectionMode.Auto && decision.SelectedFileName != null
            && _codingSelection.IsExactLoadBackedOff(decision.SelectedFileName))
        {
            note = "measured choice " + decision.SelectedFileName + " failed to load recently; assigned coding model used";
        }
        else if (decision?.EffectiveSource == CodingModelSelectionMode.Auto && decision.SelectedFileName != null)
        {
            routing = await _router.ResolveAsync(new RouteRequest
            {
                Role = role,
                ExactCandidateFileName = decision.SelectedFileName
            }, cancellationToken);
            note = routing.Success
                ? "auto: " + decision.Reason
                : "measured choice " + decision.SelectedFileName + " could not be loaded (" + routing.Message + "); assigned coding model used";
            if (!routing.Success)
            {
                _codingSelection.RecordExactLoadFailure(decision.SelectedFileName);
                routing = null;
            }
        }
        else
        {
            note ??= decision == null ? "assigned coding model used" : "assigned: " + decision.Reason;
        }

        routing ??= await _router.ResolveAsync(new RouteRequest { Role = role }, cancellationToken);
        if (routing.Success && !string.IsNullOrWhiteSpace(routing.ModelPath))
        {
            try { _codingSelection.RecordCodingResolution(routing.ModelPath, note); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
        return routing;
    }

    /// <summary>"parux-main"/"parux-uncensored" are this endpoint's original two ids, kept
    /// byte-for-byte so no existing external client configuration breaks; every other text role
    /// gets the same "parux-{role}" convention.</summary>
    private static string ModelIdForRole(string role) => "parux-" + (role == "standard" ? "main" : role);

    /// <summary>OpenAI's model object shape. Typed rather than anonymous so the list route and the
    /// single-model retrieve route below cannot drift apart.</summary>
    public sealed record LocalApiModel(
        string id,
        string @object,
        long created,
        string owned_by,
        string? real_model)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string? ModelPath { get; init; }
    }

    /// <summary>Model id used when a client sends a vendor id such as claude-* or gpt-* (Advanced setting).</summary>
    public static string VendorModelDefault { get; set; } = PaRuX.Server.Gateway.GatewayModelAliases.Auto;

    public sealed record GatewayRoutingRecord(string RequestedModel, string AliasSource, string Role, string? ModelFile, DateTime Utc);

    /// <summary>The last routing decision taken for an external request (model actually used), for management/diagnostics.</summary>
    public static GatewayRoutingRecord? LastRoutingDecision { get; private set; }

    private static List<LocalApiModel> BuildModelCatalog()
    {
        var virtualModels = PaRuX.Server.Gateway.GatewayModelAliases.Virtual.Select(v =>
        {
            string? modelPath = v.Role == null ? null : LocalAiPaths.GetRoleModelPathOrNull(v.Role);
            return new LocalApiModel(v.Id, "model", 0, "parux", modelPath != null ? Path.GetFileName(modelPath) : null)
            {
                ModelPath = modelPath
            };
        });
        var virtualIds = new HashSet<string>(PaRuX.Server.Gateway.GatewayModelAliases.Virtual.Select(v => v.Id), StringComparer.OrdinalIgnoreCase);
        var data = virtualModels.Concat(ModelRoleCatalog.TextRoles.Where(role => !virtualIds.Contains(ModelIdForRole(role))).Select(role =>
        {
            string? modelPath = LocalAiPaths.GetRoleModelPathOrNull(role);
            return new LocalApiModel(
                ModelIdForRole(role), "model", 0, "parux",
                modelPath != null ? Path.GetFileName(modelPath) : null)
            {
                ModelPath = modelPath
            };
        })).ToList();

        // The local embedding engine is served over the OpenAI-compatible /v1/embeddings route,
        // so it has to be discoverable here too - clients enumerate /v1/models to find out which
        // embedding model id to send.
        data.Add(new LocalApiModel(
            LocalApiEmbeddingsService.ModelId, "model", 0, "parux", "all-MiniLM-L6-v2"));
        return data;
    }

    public object ListModels() => new { @object = "list", data = ListCatalogModels() };

    internal IReadOnlyList<LocalApiModel> ListCatalogModels() => BuildModelCatalog();

    /// <summary>
    /// OpenAI's single-model retrieve route. Official OpenAI SDKs call it to validate a configured
    /// model id before sending real work, so a client pointed at PaRuX would otherwise get a 404
    /// for a model that /v1/models had just advertised. Returns null for an unknown id so the
    /// endpoint can answer a proper 404 instead of inventing a model entry.
    /// </summary>
    public LocalApiModel? GetModel(string? id) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : BuildModelCatalog().FirstOrDefault(model => string.Equals(model.id, id, StringComparison.Ordinal));

    /// <summary>Lets the HTTP endpoint choose the streaming path without duplicating validation.
    /// Invalid JSON intentionally returns false so CompleteAsync can produce the canonical 400.</summary>
    public static bool RequestsStreaming(string rawBody)
    {
        try
        {
            return JsonNode.Parse(rawBody) is JsonObject obj
                && obj["stream"] is JsonValue streamValue
                && streamValue.TryGetValue(out bool stream)
                && stream;
        }
        catch (JsonException)
        {
            return false;
        }
    }


    /// <summary>
    /// OpenAI's legacy <c>POST /v1/completions</c>. Implemented as a translation over the chat path
    /// rather than a second generation pipeline, so routing, provider readiness, error handling and
    /// model-id resolution stay in exactly one place and cannot drift.
    ///
    /// Streaming is deliberately refused here with an explicit message instead of being silently
    /// downgraded to a buffered response, which would look like a hung stream to the caller.
    /// </summary>
    public async Task<LocalApiCompletionResult> CompleteLegacyAsync(string rawBody, CancellationToken cancellationToken)
    {
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(rawBody); }
        catch (JsonException) { return LocalApiCompletionResult.BadRequest("Invalid JSON body."); }
        if (parsed is not JsonObject request)
            return LocalApiCompletionResult.BadRequest("Request body must be a JSON object.");

        if (request["stream"] is JsonValue streamValue && streamValue.TryGetValue(out bool wantsStream) && wantsStream)
        {
            return LocalApiCompletionResult.BadRequest(
                "Streaming is not supported on the legacy /v1/completions route; use /v1/chat/completions with \"stream\": true.");
        }

        if (request["prompt"] is not JsonValue promptValue
            || !promptValue.TryGetValue(out string? prompt)
            || string.IsNullOrEmpty(prompt))
        {
            return LocalApiCompletionResult.BadRequest(
                "\"prompt\" must be a non-empty string. Array and token-id prompts are not supported by this route.");
        }

        // Carry every other tuning field through untouched; only the prompt/messages shape differs
        // between the two protocols, so allow-listing fields here would silently drop options the
        // upstream provider already understands.
        var chatRequest = new JsonObject();
        foreach (KeyValuePair<string, JsonNode?> property in request)
        {
            if (property.Key is "prompt" or "stream") continue;
            chatRequest[property.Key] = property.Value?.DeepClone();
        }
        chatRequest["messages"] = new JsonArray(
            new JsonObject { ["role"] = "user", ["content"] = prompt });

        LocalApiCompletionResult chatResult =
            await CompleteAsync(chatRequest.ToJsonString(), cancellationToken);
        if (chatResult.Outcome != LocalApiOutcome.Ok) return chatResult;

        return TranslateChatToLegacy(chatResult.Body);
    }

    /// <summary>Rewrites a chat.completion payload into the text_completion shape. If the upstream
    /// body is not the expected shape it is surfaced as an upstream failure rather than returned as
    /// a malformed completion the caller would have to guess about.</summary>
    internal static LocalApiCompletionResult TranslateChatToLegacy(string chatBody)
    {
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(chatBody);
            JsonElement chat = parsed.RootElement;
            if (chat.ValueKind != JsonValueKind.Object || !TryExactLegacyMember(chat, "choices", out var chatChoices)
                || chatChoices.ValueKind != JsonValueKind.Array || chatChoices.GetArrayLength() == 0
                || !TryExactLegacyMember(chat, "error", out var error) || !MissingOrNull(error))
                return InvalidLegacyCompletion();

            var choices = new JsonArray();
            var indices = new HashSet<int>();
            foreach (JsonElement choice in chatChoices.EnumerateArray())
            {
                if (choice.ValueKind != JsonValueKind.Object || !TryExactLegacyMember(choice, "message", out var message)
                    || message.ValueKind != JsonValueKind.Object || !TryExactLegacyMember(message, "content", out var content)
                    || content.ValueKind != JsonValueKind.String
                    || !TryExactLegacyMember(message, "role", out var role)
                    || (!MissingOrNull(role) && (role.ValueKind != JsonValueKind.String || role.GetString() != "assistant"))
                    || !TryExactLegacyMember(choice, "index", out var index)
                    || !TryExactLegacyMember(choice, "finish_reason", out var finish)
                    || (!MissingOrNull(finish) && finish.ValueKind != JsonValueKind.String))
                    return InvalidLegacyCompletion();

                int ordinal = choices.Count;
                if (!MissingOrNull(index) && (index.ValueKind != JsonValueKind.Number
                    || !index.TryGetInt32(out ordinal) || ordinal < 0))
                    return InvalidLegacyCompletion();
                if (!indices.Add(ordinal)) return InvalidLegacyCompletion();
                choices.Add(new JsonObject
                {
                    ["index"] = ordinal,
                    ["text"] = content.GetString(),
                    ["logprobs"] = null,
                    ["finish_reason"] = MissingOrNull(finish) ? null : finish.GetString()
                });
            }

            var legacy = new JsonObject
            {
                ["id"] = Keep("id") ?? ("cmpl-" + Guid.NewGuid().ToString("N")),
                ["object"] = "text_completion",
                ["created"] = Keep("created") ?? (JsonNode)0,
                ["model"] = Keep("model"),
                ["choices"] = choices
            };
            if (Keep("usage") is JsonNode usage) legacy["usage"] = usage;
            return LocalApiCompletionResult.Ok(legacy.ToJsonString());

            JsonNode? Keep(string name) => chat.TryGetProperty(name, out var value) && !MissingOrNull(value)
                ? JsonNode.Parse(value.GetRawText()) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return LocalApiCompletionResult.UpstreamFailure("The local model returned an unparseable response.");
        }

        static bool MissingOrNull(JsonElement value) =>
            value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;
    }

    private static LocalApiCompletionResult InvalidLegacyCompletion() =>
        LocalApiCompletionResult.UpstreamFailure("The local model returned an unexpected text completion shape.");

    private static bool TryExactLegacyMember(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (value.ValueKind != JsonValueKind.Undefined || !property.NameEquals(name)) return false;
            value = property.Value;
        }

        return true;
    }

    /// <summary>
    /// Reuse the exact gateway preparation used by a parux-coding structured Chat
    /// request: resolve/load the assigned coding model, normalize the provider model
    /// alias, and count the fully rendered chat template including response_format.
    /// No completion is generated. Unavailable external providers return null and
    /// the desktop agent retains its conservative character budget.
    /// </summary>
    public async Task<int?> TryCountRenderedCodingPromptAsync(
        string rawBody, CancellationToken cancellationToken)
    {
        if (_runtime.UsesExternalProvider) return null;
        (PreparedCompletion? prepared, LocalApiCompletionResult? error) =
            await PrepareAsync(rawBody, requireStreaming: false, cancellationToken)
                .ConfigureAwait(false);
        if (error != null || prepared == null) return null;
        var counter = new RuntimeTokenCounter(_http);
        return await counter.TryCountRenderedChatPromptAsync(
            _runtime.ProviderEndpoint, prepared.Body, cancellationToken, LocalAiProcessManager.ReadTextLaunchBinding(),
            () => !_runtime.UsesExternalProvider && !_runtime.GamingMode && !_runtime.IsGamingEpochClosed)
            .ConfigureAwait(false);
    }

    public Task<LocalApiCompletionResult> CompleteAsync(string rawBody, CancellationToken cancellationToken) =>
        CompleteBufferedAsync(rawBody, observeAnthropicCache: false, cancellationToken);

    internal Task<LocalApiCompletionResult> CompleteAnthropicBufferedAsync(string rawBody, CancellationToken cancellationToken) =>
        CompleteBufferedAsync(rawBody, observeAnthropicCache: true, cancellationToken);

    private async Task<LocalApiCompletionResult> CompleteBufferedAsync(
        string rawBody, bool observeAnthropicCache, CancellationToken cancellationToken)
    {
        (PreparedCompletion? prepared, LocalApiCompletionResult? error) =
            await PrepareAsync(rawBody, requireStreaming: false, cancellationToken);
        if (error != null) return error;
        using HttpRequestMessage upstream = BuildUpstreamRequest(prepared!);
        return await CompletePreparedAsync(prepared!, upstream, _http, expectedProviderAlias: null, cancellationToken,
            observeAnthropicCache);
    }

    internal Task<LocalApiCompletionResult> CompleteOllamaReasoningReplayAsync(
        string rawBody, CancellationToken cancellationToken) =>
        ReplayOllamaReasoningHistoryAsync(rawBody, null, cancellationToken);

    internal Task<LocalApiCompletionResult> StreamOllamaReasoningReplayAsync(
        string rawBody, OllamaStreamTranslator destination, CancellationToken cancellationToken) =>
        ReplayOllamaReasoningHistoryAsync(rawBody, destination, cancellationToken);

    private async Task<LocalApiCompletionResult> ReplayOllamaReasoningHistoryAsync(
        string rawBody, OllamaStreamTranslator? destination, CancellationToken cancellationToken)
    {
        // Only the native translator can select this path. A caller
        // cannot select it via an OpenAI body member or a provider URL.
        if (_runtime.UsesExternalProvider) return ReplayUnavailable();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _runtime.GamingCancellationToken);
        var ct = cancellation.Token;
        using var context = MediaExecutionCoordinator.EnterContextScope();
        try
        {
            var launch = LocalAiProcessManager.GetVerifiedTextLaunchBinding();
            JsonObject? body = JsonNode.Parse(rawBody) as JsonObject;
            // Do not call PrepareAsync/ResolveAsync here: an unsupported
            // replay must not start or swap a runtime to investigate support.
            if (body?["model"] is not JsonValue selector || !selector.TryGetValue(out string? requestedModel)
                || RequestsStreaming(rawBody) != (destination is not null)
                || !OllamaManagedReasoningReplay.TryBindCurrent(launch, requestedModel,
                    LocalAiPaths.GetRoleModelPathOrNull, out string alias, out string role)
                || PaRuX.Server.Gateway.ConstrainedOutputGuard.Validate(body) is not null)
                return ReplayUnavailable();

            string endpoint = _runtime.ProviderEndpoint;
            bool StillCurrent() => !ct.IsCancellationRequested && !_runtime.UsesExternalProvider
                && !_runtime.GamingMode && !_runtime.IsGamingEpochClosed
                && !GamingHardOffWatch.MarkerActive() && !HotModelPoolCatalog.IsActive
                && _runtime.ProviderEndpoint == endpoint
                && ReferenceEquals(launch, LocalAiProcessManager.GetVerifiedTextLaunchBinding())
                && ExactTextModelProof.SameAbsolutePath(launch!.Descriptor!.ModelPath, LocalAiPaths.GetRoleModelPathOrNull(role));

            if (!StillCurrent() || !Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri))
                return ReplayUnavailable();
            await using var lease = await _runtime.AcquireTextInferenceAsync("ollama:reasoning-replay", ct);
            if (!StillCurrent()) return ReplayUnavailable();

            // The ordinary gateway handler permits the benchmark in-process
            // host too. Replay requires only this exact attested child socket.
            using var http = new HttpClient(new ManagedRuntimeKeyHandler(AttestedLoopbackHttp.CreateHandler(
                server => server.Address.Equals(IPAddress.Loopback) && server.Port == uri.Port && StillCurrent()
                    ? [launch!.Identity] : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false,
                connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy)))
            { Timeout = Timeout.InfiniteTimeSpan };
            GuardAgainstThinkingStarvation(body);
            body["model"] = alias;
            var prepared = new PreparedCompletion(body, requestedModel!);
            using var upstream = new HttpRequestMessage(HttpMethod.Post, new Uri(uri, "/v1/chat/completions"))
            {
                Content = new StringContent(prepared.Body.ToJsonString(), Encoding.UTF8, "application/json")
            };
            if (!StillCurrent()) return ReplayUnavailable();
            LocalApiCompletionResult result;
            if (destination is null)
                result = await CompletePreparedAsync(prepared, upstream, http, alias, ct);
            else
            {
                using var deadline = StartBufferedProviderDeadline(ct);
                upstream.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
                using HttpResponseMessage response = await http.SendAsync(
                    upstream, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                result = await ObserveOllamaReasoningReplayStreamAsync(response, destination,
                    prepared.RequestedModel, alias, StillCurrent, ct).ConfigureAwait(false);
            }
            if (!StillCurrent()) return ReplayUnavailable();
            return result.StatusCode == 200 ? result : ReplayFailed();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ReplayUnavailable();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or JsonException or ArgumentException)
        {
            // Provider diagnostics may include transcript fragments. Preserve
            // the failure without echoing or logging those diagnostics.
            return ReplayFailed();
        }
    }

    internal static async Task<LocalApiCompletionResult> ObserveOllamaReasoningReplayStreamAsync(HttpResponseMessage response,
        OllamaStreamTranslator destination, string logicalModel, string alias, Func<bool> stillCurrent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var representation = response.Content.Headers.ContentType;
        if (response.StatusCode != HttpStatusCode.OK
            || response.Headers.NonValidated.Contains("Content-Range")
            || response.Content.Headers.NonValidated.Contains("Content-Range")
            || response.Content.Headers.NonValidated.Contains("Content-Encoding")
            || !string.Equals(representation?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
            || (representation?.CharSet is { } charset
                && !string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))
            || !stillCurrent()) return ReplayFailed();

        try
        {
            destination.RequireManagedReplayWitness(alias, stillCurrent);
            await PumpSseAsync(response.Content, destination, logicalModel, stopAtDoneMarker: true, ct)
                .ConfigureAwait(false);
            return destination.ManagedReplayWitnessComplete ? LocalApiCompletionResult.Ok(string.Empty) : ReplayFailed();
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException
            or DecoderFallbackException)
        {
            // Fixed diagnostic: this lane never echoes an upstream event or its history.
            return ReplayFailed();
        }
    }

    private static LocalApiCompletionResult ReplayFailed() => LocalApiCompletionResult.UpstreamFailure(
        "The exact managed local runtime could not complete the reasoning replay.");

    private static LocalApiCompletionResult ReplayUnavailable() => LocalApiCompletionResult.BadRequest(
        "Assistant thinking history requires a current verified single-model local runtime with reasoning replay enabled. "
        + "Select its explicit assigned Chat model (automatic routing and model switching are not used), "
        + "or explicitly omit prior thinking from the client history.");

    private async Task<LocalApiCompletionResult> CompletePreparedAsync(PreparedCompletion prepared,
        HttpRequestMessage upstream, HttpClient http, string? expectedProviderAlias, CancellationToken cancellationToken,
        bool observeAnthropicCache = false)
    {
        using var deadline = StartBufferedProviderDeadline(cancellationToken);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string payload;
        AnthropicPromptCacheRead? cache = null;
        try
        {
            using HttpResponseMessage response = await http.SendAsync(
                upstream, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
                return await ReadProviderErrorAsync(response, deadline.Token);

            var whole = observeAnthropicCache && prepared.Body["model"] is JsonValue model && model.TryGetValue<string>(out string? dispatchedAlias)
                ? AnthropicPromptCacheRead.Capture(response, dispatchedAlias) : null;
            payload = await ReadBoundedProviderBodyAsync(response.Content, MaximumBufferedProviderBytes, deadline.Token);
            if (whole is not null)
                cache = await AnthropicPromptCacheRead.ObserveBufferedAsync(whole, response.Content, payload, deadline.Token,
                    cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            string resolvedModel = prepared?.Body?["model"]?.ToString() ?? "unknown";
            string requested = prepared?.RequestedModel ?? "unknown";
            return LocalApiCompletionResult.UpstreamFailure(
                $"Upstream request timed out after {stopwatch.ElapsedMilliseconds}ms for model \"{requested}\" (resolved: \"{resolvedModel}\").");
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            return LocalApiCompletionResult.UpstreamFailure("The local model provider response exceeded the 8 MiB buffered completion limit.");
        }
        catch (InvalidOperationException)
        {
            return LocalApiCompletionResult.UpstreamFailure("The local model provider response could not be decoded.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LocalApiCompletionResult.UpstreamFailure("Could not reach the local model provider: " + ex.Message);
        }

        JsonNode? result;
        try
        {
            result = JsonNode.Parse(payload);
        }
        catch (JsonException)
        {
            return LocalApiCompletionResult.UpstreamFailure("The local model returned an unparseable response.");
        }

        if (result is not JsonObject resultObj)
            return LocalApiCompletionResult.UpstreamFailure("The local model returned no completion object.");
        if (expectedProviderAlias is not null && (!resultObj.TryGetPropertyValue("model", out JsonNode? observed)
            || observed is not JsonValue value || !value.TryGetValue(out string? alias)
            || !string.Equals(expectedProviderAlias, alias, StringComparison.Ordinal)))
            return LocalApiCompletionResult.UpstreamFailure("The exact managed reasoning-replay model was not confirmed.");
        resultObj["model"] = prepared.RequestedModel;
        return LocalApiCompletionResult.Ok(resultObj.ToJsonString()) with { PromptCacheRead = cache };
    }

    private CancellationTokenSource StartBufferedProviderDeadline(CancellationToken caller)
    {
        // ResponseHeadersRead limits the client's built-in timeout to headers.
        // A single linked deadline preserves that same budget through the
        // buffered body; it is not supplied to successful SSE readers.
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        if (_http.Timeout != Timeout.InfiniteTimeSpan)
            deadline.CancelAfter(_http.Timeout);
        return deadline;
    }

    private static async Task<string> ReadBoundedProviderBodyAsync(HttpContent content, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (content.Headers.ContentLength is long advertised && advertised > limit)
            throw new HttpRequestException(HttpRequestError.ConfigurationLimitExceeded, "Provider content exceeds the buffering limit.");

        // This .NET bounded buffer enforces the actual bytes written even
        // when length is absent. The string decoder below reads only from
        // that capped snapshot and preserves the original charset/BOM rules.
        await content.LoadIntoBufferAsync(limit, ct);
        ct.ThrowIfCancellationRequested();
        return await content.ReadAsStringAsync(ct);
    }

    private static async Task<LocalApiCompletionResult> ReadProviderErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        int status = (int)response.StatusCode;
        try
        {
            return LocalApiCompletionResult.UpstreamError(status, await ReadBoundedProviderBodyAsync(
                response.Content, MaximumProviderDiagnosticBytes, ct));
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            return ProviderErrorWithoutDiagnostic(status, "The local model provider diagnostic exceeded the 64 KiB response limit.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            return ProviderErrorWithoutDiagnostic(status, "The local model provider diagnostic could not be read.");
        }
    }

    private static LocalApiCompletionResult ProviderErrorWithoutDiagnostic(int status, string message) =>
        LocalApiCompletionResult.UpstreamError(status, JsonSerializer.Serialize(new { error = new { message } }));

    private static async Task<LocalApiCompletionResult> ReadStreamingAdmissionErrorAsync(
        HttpResponseMessage response, CancellationToken deadline, CancellationToken caller)
    {
        try { return await ReadProviderErrorAsync(response, deadline); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return ProviderErrorWithoutDiagnostic((int)response.StatusCode, "The local model provider diagnostic timed out.");
        }
    }

    /// <summary>Opens the provider with ResponseHeadersRead and proxies SSE events directly to
    /// destination. Failures before a successful upstream response are returned as a normal JSON
    /// error result; once streaming starts, transport exceptions deliberately propagate because
    /// an HTTP status can no longer be honestly changed after bytes have reached the client.</summary>
    public Task<LocalApiCompletionResult> StreamAsync(
        string rawBody, Stream destination, CancellationToken cancellationToken) =>
        StreamCoreAsync(rawBody, destination, stopAtDoneMarker: false, cancellationToken);

    // Ollama encodes its terminal NDJSON only when the upstream pump returns. A
    // complete OpenAI terminal marker closes that turn even if the HTTP body stays open.
    internal Task<LocalApiCompletionResult> StreamOllamaAsync(
        string rawBody, OllamaStreamTranslator destination, CancellationToken cancellationToken) =>
        StreamCoreAsync(rawBody, destination, stopAtDoneMarker: true, cancellationToken);

    private async Task<LocalApiCompletionResult> StreamCoreAsync(
        string rawBody, Stream destination, bool stopAtDoneMarker, CancellationToken cancellationToken)
    {
        (PreparedCompletion? prepared, LocalApiCompletionResult? error) =
            await PrepareAsync(rawBody, requireStreaming: true, cancellationToken);
        if (error != null) return error;

        using HttpRequestMessage upstream = BuildUpstreamRequest(prepared!);
        upstream.Headers.TryAddWithoutValidation("Accept", "text/event-stream");

        using var deadline = StartBufferedProviderDeadline(cancellationToken);
        HttpResponseMessage response;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            response = await _http.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            string resolvedModel = prepared?.Body?["model"]?.ToString() ?? "unknown";
            string requested = prepared?.RequestedModel ?? "unknown";
            return LocalApiCompletionResult.UpstreamFailure(
                $"Upstream streaming request timed out after {stopwatch.ElapsedMilliseconds}ms for model \"{requested}\" (resolved: \"{resolvedModel}\").");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            return LocalApiCompletionResult.UpstreamFailure("Could not reach the local model provider: " + ex.Message);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                return await ReadStreamingAdmissionErrorAsync(response, deadline.Token, cancellationToken);

            try
            {
                await PumpSseAsync(response.Content, destination, prepared!.RequestedModel, stopAtDoneMarker, cancellationToken);
                return LocalApiCompletionResult.Ok(string.Empty);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return LocalApiCompletionResult.UpstreamFailure("The local model provider stream terminated unexpectedly: " + ex.Message);
            }
        }
    }

    public sealed record ChatStreamToolDelta(int Index, string? Id, string? Name, string? Arguments);

    /// <summary>One provider SSE chunk reduced to what protocol encoders need.</summary>
    public sealed record ChatStreamChunk(string? Text, IReadOnlyList<ChatStreamToolDelta> Tools, string? FinishReason, JsonNode? Usage);

    /// <summary>
    /// The single internal stream every gateway protocol is encoded from: the provider's OpenAI
    /// chat SSE, parsed into text/tool-call deltas as they arrive. <paramref name="onStarted"/>
    /// runs once the provider has accepted the request, so errors before that point are still
    /// returned as an ordinary result with an honest HTTP status.
    /// </summary>
    public async Task<LocalApiCompletionResult> StreamChunksAsync(
        string rawBody, Func<Task> onStarted, Func<ChatStreamChunk, Task> onChunk, CancellationToken cancellationToken,
        bool exactResponsesUsage = false)
    {
        string body = rawBody;
        try
        {
            if (JsonNode.Parse(rawBody) is JsonObject request)
            {
                request["stream"] = true;
                // Usage arrives in the final chunk; protocol encoders report it (Codex requires it).
                request["stream_options"] = new JsonObject { ["include_usage"] = true };
                body = request.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // PrepareAsync reports the malformed body.
        }

        (PreparedCompletion? prepared, LocalApiCompletionResult? error) =
            await PrepareAsync(body, requireStreaming: true, cancellationToken);
        if (error != null) return error;

        using HttpRequestMessage upstream = BuildUpstreamRequest(prepared!);
        upstream.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        using var deadline = StartBufferedProviderDeadline(cancellationToken);
        HttpResponseMessage response;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            response = await _http.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            string resolvedModel = prepared?.Body?["model"]?.ToString() ?? "unknown";
            string requested = prepared?.RequestedModel ?? "unknown";
            return LocalApiCompletionResult.UpstreamFailure(
                $"Upstream streaming request timed out after {stopwatch.ElapsedMilliseconds}ms for model \"{requested}\" (resolved: \"{resolvedModel}\").");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            return LocalApiCompletionResult.UpstreamFailure("Could not reach the local model provider: " + ex.Message);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                return await ReadStreamingAdmissionErrorAsync(response, deadline.Token, cancellationToken);

            Stream opened;
            try
            {
                opened = await response.Content.ReadAsStreamAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return LocalApiCompletionResult.UpstreamFailure("Opening the local model stream timed out.");
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or NotSupportedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return LocalApiCompletionResult.UpstreamFailure("The local model response stream could not be opened.");
            }

            await using Stream source = opened;
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
                return LocalApiCompletionResult.UpstreamFailure("Opening the local model stream timed out.");
            if (!source.CanRead)
                return LocalApiCompletionResult.UpstreamFailure("The local model response stream could not be opened.");

            // Only admit the downstream protocol after a readable upstream
            // stream exists, and do not give successful stream reads the opening deadline.
            await onStarted();
            var contentType = response.Content.Headers.ContentType;
            bool usageRepresentation = exactResponsesUsage && response.StatusCode == HttpStatusCode.OK
                && !response.Headers.NonValidated.Contains("Content-Range")
                && !response.Content.Headers.NonValidated.Contains("Content-Range")
                && !response.Content.Headers.NonValidated.Contains("Content-Encoding")
                && string.Equals(contentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
                && (contentType?.CharSet is not { } charset
                    || string.Equals(charset.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase));
            try
            {
                return await PumpGatewayChunksAsync(source, onChunk, exactResponsesUsage, usageRepresentation,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return LocalApiCompletionResult.UpstreamFailure("The local model provider stream terminated unexpectedly: " + ex.Message);
            }
        }
    }

    internal static async Task<LocalApiCompletionResult> PumpGatewayChunksAsync(Stream source,
        Func<ChatStreamChunk, Task> onChunk, bool exactResponsesUsage, bool usageRepresentation, CancellationToken ct)
    {
        using var reader = new StreamReader(source, Encoding.UTF8, leaveOpen: true);
        var bounded = new BoundedSseLineReader(reader);
        var witness = exactResponsesUsage && usageRepresentation ? new ResponsesGatewayUsageWitness() : null;
        bool completed = false;
        while (await bounded.ReadFramedLineAsync(ct) is { IsTerminated: true, Text: var line })
        {
            ThrowIfProviderErrorEvent(line);
            if (witness is not null)
            {
                if (reader.CurrentEncoding.CodePage != Encoding.UTF8.CodePage) witness = null;
                else witness.ObserveLine(line);
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]")
            {
                completed = true;
                if (witness?.NeedsTerminalBoundary == true)
                {
                    // Older output transport stops at the DONE line. Only
                    // accounting looks for its blank event boundary, bounded
                    // independently so an incomplete trailer cannot hang text.
                    using var trailer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    trailer.CancelAfter(TimeSpan.FromMilliseconds(250));
                    try
                    {
                        if (await bounded.ReadFramedLineAsync(trailer.Token) is { IsTerminated: true, Text: "" })
                            witness.ObserveLine(string.Empty);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    catch (IOException) when (!ct.IsCancellationRequested) { }
                }
                break;
            }
            ChatStreamChunk? chunk = ParseStreamChunk(data, includeUsage: !exactResponsesUsage);
            if (chunk == null) continue;
            if (chunk.FinishReason != null) completed = true;
            await onChunk(chunk);
        }
        // Keep the existing output end semantics. Only the exact accounting
        // witness upgrades a terminal report; a legacy clean EOF cannot.
        if (!completed) throw new IOException(IncompleteStreamMessage);
        ct.ThrowIfCancellationRequested();
        if (witness?.TakeUsage() is { } exact)
            await onChunk(new(null, [], null, exact));
        return LocalApiCompletionResult.Ok(string.Empty);
    }

    /// <summary>Parses one OpenAI chat.completion.chunk; reasoning deltas are not client output and are dropped.</summary>
    internal static ChatStreamChunk? ParseStreamChunk(string data, bool includeUsage = true)
    {
        JsonObject? chunk;
        try { chunk = JsonNode.Parse(data) as JsonObject; }
        catch (JsonException) { return null; }
        if (chunk == null) return null;
        ThrowIfProviderErrorPayload(chunk);

        JsonObject? choice = chunk["choices"] is JsonArray choices && choices.Count > 0 ? choices[0] as JsonObject : null;
        JsonObject? delta = choice?["delta"] as JsonObject;
        string? text = delta?["content"] is JsonValue content && content.TryGetValue(out string? value) ? value : null;
        var tools = new List<ChatStreamToolDelta>();
        if (delta?["tool_calls"] is JsonArray calls)
        {
            for (int position = 0; position < calls.Count; position++)
            {
                if (calls[position] is not JsonObject call) continue;
                int index = call["index"] is JsonValue indexValue && indexValue.TryGetValue(out int parsed) ? parsed : position;
                string? Read(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
                tools.Add(new ChatStreamToolDelta(index, Read(call["id"]), Read(call["function"]?["name"]), Read(call["function"]?["arguments"])));
            }
        }
        string? finish = choice?["finish_reason"] is JsonValue finishValue && finishValue.TryGetValue(out string? reason) ? reason : null;
        if (string.IsNullOrWhiteSpace(finish)) finish = null;
        JsonNode? usage = includeUsage && chunk["usage"] is JsonObject usageObject ? usageObject.DeepClone() : null;
        if (text == null && tools.Count == 0 && finish == null && usage == null) return null;
        return new ChatStreamChunk(text, tools, finish, usage);
    }

    private async Task<(PreparedCompletion? Prepared, LocalApiCompletionResult? Error)> PrepareAsync(
        string rawBody, bool requireStreaming, CancellationToken cancellationToken)
    {
        JsonNode? body;
        try
        {
            body = JsonNode.Parse(rawBody);
        }
        catch (JsonException)
        {
            return (null, LocalApiCompletionResult.BadRequest("Invalid JSON body."));
        }

        if (body is not JsonObject obj)
            return (null, LocalApiCompletionResult.BadRequest("Request body must be a JSON object."));
        if (obj["messages"] is not JsonArray messages || messages.Count == 0)
            return (null, LocalApiCompletionResult.BadRequest("\"messages\" must be a non-empty array."));
        // Constrained output (response_format / json_schema / grammar) is forwarded to llama-server untouched;
        // a malformed or contradictory constraint is refused here instead of surfacing as an opaque engine error.
        if (PaRuX.Server.Gateway.ConstrainedOutputGuard.Validate(obj) is { } constraintError)
            return (null, LocalApiCompletionResult.BadRequest(constraintError));

        bool streaming = false;
        if (obj.TryGetPropertyValue("stream", out JsonNode? streamNode) && streamNode != null)
        {
            if (streamNode is not JsonValue streamValue || !streamValue.TryGetValue(out streaming))
                return (null, LocalApiCompletionResult.BadRequest("\"stream\" must be a boolean."));
        }

        if (requireStreaming && !streaming)
            return (null, LocalApiCompletionResult.BadRequest("This streaming path requires \"stream\": true."));
        if (!requireStreaming && streaming)
            return (null, LocalApiCompletionResult.BadRequest(
                "Streaming requests must use the SSE streaming path; set \"stream\": false or omit it for a buffered completion."));

        string requestedModel = "parux-main";
        if (obj.TryGetPropertyValue("model", out JsonNode? modelNode) && modelNode != null)
        {
            if (modelNode is not JsonValue modelValue
                || !modelValue.TryGetValue(out string? modelId)
                || string.IsNullOrWhiteSpace(modelId))
                return (null, LocalApiCompletionResult.BadRequest("\"model\" must be a non-empty string."));
            requestedModel = modelId;
        }

        // Virtual ids (parux-auto/-code/-reasoning/-fast/-vision), parux-{role} ids and the vendor
        // ids agent clients send by default all resolve here, for every protocol adapter alike.
        PaRuX.Server.Gateway.GatewayModelAliases.Resolution? alias =
            PaRuX.Server.Gateway.GatewayModelAliases.Resolve(requestedModel, VendorModelDefault);
        if (alias == null)
        {
            string knownIds = string.Join(", ", PaRuX.Server.Gateway.GatewayModelAliases.Virtual.Select(v => v.Id)
                .Concat(ModelRoleCatalog.TextRoles.Select(ModelIdForRole))
                .Distinct(StringComparer.Ordinal));
            return (null, LocalApiCompletionResult.BadRequest(
                "Unknown model \"" + requestedModel + "\". Known models: " + knownIds + "."));
        }
        RouteRequest? autoRoute = alias.Automatic ? PaRuX.Server.Gateway.GatewayModelAliases.AutoRouteRequest(obj) : null;
        string role = autoRoute?.Role ?? alias.Role ?? "standard";

        // llama-server exposes only the hashed per-entry aliases while a resident multi-model pool
        // is active, so the logical single-model id is valid only when no pool is serving.
        string providerModel = "local-default";
        if (_runtime.UsesExternalProvider)
        {
            try
            {
                await _runtime.EnsureReadyAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (null, LocalApiCompletionResult.UpstreamFailure("The local runtime is not ready: " + ex.Message));
            }
        }
        else
        {
            RouteDecisionDto routing;
            try
            {
                routing = autoRoute != null && autoRoute.Role == null
                    ? await _router.ResolveAsync(autoRoute, cancellationToken)
                    : await ResolveRoleAsync(role, cancellationToken);
                LastRoutingDecision = new GatewayRoutingRecord(requestedModel, alias.Source,
                    autoRoute?.Role ?? alias.Role ?? "auto", routing.Success ? Path.GetFileName(routing.ModelPath ?? string.Empty) : null,
                    DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (null, LocalApiCompletionResult.UpstreamFailure(
                    "Routing to model \"" + requestedModel + "\" failed: " + ex.Message));
            }
            if (!routing.Success)
                return (null, LocalApiCompletionResult.UpstreamFailure(
                    "Could not ensure model \"" + requestedModel + "\" was loaded: " + routing.Message));
            providerModel = ChatProxyService.ResolveProviderModel(routing);
        }

        // Routing may load a model, but a healthy response alone cannot establish who owns the
        // runtime port. Apply the same final prompt-egress boundary to every protocol adapter.
        if (!_ownsRuntime())
            return (null, LocalApiCompletionResult.UpstreamFailure(
                "PaRuX does not exclusively own the local runtime port; your prompt was not sent. "
                + "Close the other program using that port and load the model again."));

        obj["stream"] = requireStreaming;
        obj["model"] = providerModel;
        GuardAgainstThinkingStarvation(obj);
        return (new PreparedCompletion(obj, requestedModel), null);
    }

    /// <summary>
    /// A reasoning-capable local model can spend its entire per-request token budget on hidden
    /// "thinking" before emitting any visible answer, leaving an ordinary bounded client request
    /// (any OpenAI SDK caller that sets max_tokens, which is common and expected usage) with an
    /// empty completion and finish_reason "length" - a silent failure from the caller's point of
    /// view. This endpoint is deliberately a thin, untouched-fields passthrough (see the class
    /// doc comment), so this only adds a field the caller left unset rather than overriding one
    /// they specified: a caller who already supplied chat_template_kwargs, or who requested a
    /// budget generous enough to plausibly cover this server's own configured thinking length,
    /// keeps exactly the reasoning behavior it asked for. MinimumThinkingBudgetTokens mirrors the
    /// smallest --reasoning-budget PaRuX itself ever launches llama-server with (see
    /// LocalAiProcessManager); a caller asking for less than that cannot be safely budgeted for
    /// both thinking and a visible answer, so thinking is turned off for that one request instead
    /// of risking an empty response.
    /// </summary>
    private const int MinimumThinkingBudgetTokens = 512;

    internal static void GuardAgainstThinkingStarvation(JsonObject obj)
    {
        if (obj.ContainsKey("chat_template_kwargs")) return;
        // max_completion_tokens is OpenAI's current name for the same cap; llama-server honours
        // either, so a small value in either field starves hidden thinking identically.
        int? maxTokens = null;
        foreach (string key in new[] { "max_completion_tokens", "max_tokens" })
        {
            if (obj.TryGetPropertyValue(key, out JsonNode? node) && node is JsonValue value && value.TryGetValue(out int parsed))
            {
                maxTokens = parsed;
                break;
            }
        }
        if (maxTokens is not { } cap || cap <= 0 || cap >= MinimumThinkingBudgetTokens) return;

        obj["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
    }

    private HttpRequestMessage BuildUpstreamRequest(PreparedCompletion prepared)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post, _runtime.ProviderEndpoint.TrimEnd('/') + "/v1/chat/completions")
        {
            Content = new StringContent(prepared.Body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        // No-op unless the endpoint is genuinely remote and the user stored a key.
        ExternalTextProviderService.ApplyRemoteAuthorization(request, _runtime.ProviderEndpoint);
        return request;
    }

    private static async Task PumpSseAsync(
        HttpContent content, Stream destination, string requestedModel, bool stopAtDoneMarker, CancellationToken cancellationToken)
    {
        await using Stream source = await content.ReadAsStreamAsync(cancellationToken);
        bool strictReplay = destination is OllamaStreamTranslator { HasManagedReplayWitness: true };
        using var reader = new StreamReader(source, strictReplay ? new UTF8Encoding(false, true) : Encoding.UTF8,
            detectEncodingFromByteOrderMarks: !strictReplay);
        var bounded = new BoundedSseLineReader(reader);
        bool completed = false;
        if (stopAtDoneMarker)
        {
            if (destination is not OllamaStreamTranslator translator)
                throw new InvalidOperationException("The native SSE router requires an Ollama translator.");
            while (await bounded.ReadFramedLineAsync(cancellationToken) is { IsTerminated: true, Text: var line })
            {
                var signal = await translator.WriteSseLineAsync(line, cancellationToken).ConfigureAwait(false);
                completed |= signal != OllamaStreamTranslator.SseSignal.None;
                if (line.Length == 0) await translator.FlushAsync(cancellationToken);
                if (signal == OllamaStreamTranslator.SseSignal.Done) break;
            }
        }
        else
        {
            while (await bounded.ReadFramedLineAsync(cancellationToken) is { IsTerminated: true, Text: var line })
            {
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfProviderErrorEvent(line);
                (string rewritten, bool terminal) = RewriteSseDataLine(line, requestedModel);
                completed |= terminal;
                byte[] bytes = Encoding.UTF8.GetBytes(rewritten + "\n");
                await destination.WriteAsync(bytes, cancellationToken);
                if (line.Length == 0) await destination.FlushAsync(cancellationToken);
            }
        }
        await destination.FlushAsync(cancellationToken);
        if (!completed) throw new IOException(IncompleteStreamMessage);
    }

    private const string IncompleteStreamMessage = "the stream ended before the model finished its answer";

    private const string ProviderStreamError = "the model reported a streaming error";

    private static void ThrowIfProviderErrorEvent(string line)
    {
        if (line.StartsWith("event:", StringComparison.Ordinal) && line.AsSpan(6).Trim().SequenceEqual("error"))
            throw new IOException(ProviderStreamError);
    }

    private static void ThrowIfProviderErrorPayload(JsonObject chunk)
    {
        // Provider-owned text need not be safe to repeat in the client error response.
        if (chunk["error"] is not null) throw new IOException(ProviderStreamError);
    }

    // Caller must have observed a physical line delimiter. Never turn an EOF
    // fragment into a terminal protocol frame by adding a newline downstream.
    private static (string Line, bool Terminal) RewriteSseDataLine(string line, string requestedModel)
    {
        if (!line.StartsWith("data:", StringComparison.Ordinal)) return (line, false);

        string data = line[5..].Trim();
        if (data == "[DONE]") return (line, true);
        if (data.Length == 0) return (line, false);

        try
        {
            if (JsonNode.Parse(data) is not JsonObject chunk) return (line, false);
            ThrowIfProviderErrorPayload(chunk);
            JsonObject? choice = chunk["choices"] is JsonArray { Count: > 0 } choices ? choices[0] as JsonObject : null;
            bool terminal = choice?["finish_reason"] is JsonValue value &&
                value.TryGetValue(out string? finish) && !string.IsNullOrWhiteSpace(finish);
            bool rewrite = chunk.ContainsKey("model");
            if (rewrite) chunk["model"] = requestedModel;
            if (!terminal && choice?["finish_reason"] is not null)
            {
                choice["finish_reason"] = null;
                rewrite = true;
            }
            return (rewrite ? "data: " + chunk.ToJsonString() : line, terminal);
        }
        catch (JsonException)
        {
            // A non-JSON SSE data line is still valid SSE; proxy it untouched.
        }

        return (line, false);
    }

    private sealed record PreparedCompletion(JsonObject Body, string RequestedModel);
}

/// <summary>
/// OpenAI-compatible <c>POST /v1/embeddings</c>. PaRuX already ships and uses a local embedding
/// engine (MiniLM, 384-dim) for Memory and RAG retrieval, but before this it was reachable only
/// through PaRuX's own API - so third-party tooling that speaks the OpenAI embeddings protocol
/// (retrieval libraries, IDE extensions, other agent runtimes) could use a competing local runtime
/// as its embedding provider but not PaRuX. This closes that interop gap without introducing any
/// cloud dependency: it is a thin protocol adapter over the exact same local engine.
///
/// It never fabricates vectors. If the engine is not installed or cannot load, the caller gets an
/// explicit 503 telling it how to install the engine, rather than zeros that would silently poison
/// a caller's vector store.
/// </summary>
public sealed class LocalApiEmbeddingsService
{
    /// <summary>Matches ListModels' "parux-{role}" convention so a client can discover and use
    /// this id the same way it discovers chat models.</summary>
    public const string ModelId = "parux-embedding";

    private readonly EmbeddingService _embeddings;

    public LocalApiEmbeddingsService(EmbeddingService embeddings) => _embeddings = embeddings;

    public LocalApiCompletionResult CreateEmbeddings(string rawBody) => CreateEmbeddings(rawBody, truncate: true);

    // Ollama's modern /api/embed can request an exact no-truncation check. The
    // OpenAI-compatible and legacy Ollama callers retain the original default.
    internal LocalApiCompletionResult CreateEmbeddings(string rawBody, bool truncate, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(rawBody); }
        catch (JsonException) { return LocalApiCompletionResult.BadRequest("Request body is not valid JSON."); }
        if (parsed is not JsonObject request)
            return LocalApiCompletionResult.BadRequest("Request body must be a JSON object.");

        if (!TryReadInputs(request["input"], out List<string> inputs, out string? inputError))
            return LocalApiCompletionResult.BadRequest(inputError!);

        // "float" is the default; base64 is deliberately rejected rather than silently ignored,
        // which would hand the caller float arrays it is not expecting to parse.
        string? encodingFormat = request["encoding_format"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(encodingFormat)
            && !string.Equals(encodingFormat, "float", StringComparison.OrdinalIgnoreCase))
        {
            return LocalApiCompletionResult.BadRequest(
                "Only encoding_format \"float\" is supported by the local PaRuX embedding engine.");
        }

        if (!_embeddings.IsInstalled)
        {
            return new LocalApiCompletionResult(
                LocalApiOutcome.UpstreamFailure,
                503,
                JsonSerializer.Serialize(new
                {
                    error = new
                    {
                        message = "The local PaRuX embedding engine is not installed. "
                            + "Install it with POST /api/v1/embeddings/engine/install, then retry."
                    }
                }));
        }

        List<(float[] Vector, int TokenCount)>? strict = null;
        if (!truncate)
        {
            strict = _embeddings.TryEmbedStrictBatch(inputs, ct, out int tooLongIndex);
            if (tooLongIndex >= 0)
                return LocalApiCompletionResult.BadRequest(
                    "Embedding input at index " + tooLongIndex + " exceeds the local model's token limit with truncate=false.");
            if (strict is null)
                return LocalApiCompletionResult.UpstreamError(503, JsonSerializer.Serialize(new
                {
                    error = new { message = "The local PaRuX embedding engine failed to embed the batch." }
                }));
        }

        var data = new JsonArray();
        int totalTokens = 0;
        for (int index = 0; index < inputs.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            float[]? vector;
            int encodedTokenCount;
            if (strict is not null)
                (vector, encodedTokenCount) = strict[index];
            else
                vector = _embeddings.TryEmbed(inputs[index], out encodedTokenCount, ct);
            ct.ThrowIfCancellationRequested();
            if (vector == null)
            {
                return new LocalApiCompletionResult(
                    LocalApiOutcome.UpstreamFailure,
                    503,
                    JsonSerializer.Serialize(new
                    {
                        error = new
                        {
                            message = "The local PaRuX embedding engine failed to embed input at index "
                                + index + "."
                        }
                    }));
            }

            var embedding = new JsonArray();
            foreach (float value in vector) embedding.Add(value);
            data.Add(new JsonObject
            {
                ["object"] = "embedding",
                ["index"] = index,
                ["embedding"] = embedding
            });
            totalTokens = checked(totalTokens + encodedTokenCount);
        }

        var response = new JsonObject
        {
            ["object"] = "list",
            ["data"] = data,
            ["model"] = ModelId,
            ["usage"] = new JsonObject
            {
                ["prompt_tokens"] = totalTokens,
                ["total_tokens"] = totalTokens
            }
        };
        string payload = response.ToJsonString();
        ct.ThrowIfCancellationRequested();
        return LocalApiCompletionResult.Ok(payload);
    }

    /// <summary>OpenAI accepts a single string or an array of strings. Token-id array inputs are
    /// rejected explicitly: this engine embeds text, and silently mis-reading token ids as text
    /// would return confidently wrong vectors.</summary>
    private static bool TryReadInputs(JsonNode? input, out List<string> inputs, out string? error)
    {
        inputs = new List<string>();
        error = null;

        switch (input)
        {
            case null:
                error = "\"input\" is required.";
                return false;
            case JsonValue value when value.TryGetValue(out string? single):
                if (string.IsNullOrEmpty(single)) { error = "\"input\" may not be empty."; return false; }
                inputs.Add(single);
                return true;
            case JsonArray array:
                if (array.Count == 0) { error = "\"input\" may not be an empty array."; return false; }
                foreach (JsonNode? item in array)
                {
                    if (item is JsonValue itemValue && itemValue.TryGetValue(out string? text) && text.Length > 0)
                    {
                        inputs.Add(text);
                        continue;
                    }
                    error = "\"input\" array must contain only non-empty strings; "
                        + "token-id array input is not supported by the local embedding engine.";
                    return false;
                }
                return true;
            default:
                error = "\"input\" must be a string or an array of strings.";
                return false;
        }
    }
}

public enum LocalApiOutcome { Ok, BadRequest, UpstreamFailure }

public sealed record LocalApiCompletionResult(LocalApiOutcome Outcome, int StatusCode, string Body)
{
    internal AnthropicPromptCacheRead? PromptCacheRead { get; init; }

    public static LocalApiCompletionResult Ok(string json) => new(LocalApiOutcome.Ok, 200, json);

    public static LocalApiCompletionResult BadRequest(string message) =>
        new(LocalApiOutcome.BadRequest, 400, JsonSerializer.Serialize(new { error = new { message } }));

    public static LocalApiCompletionResult UpstreamFailure(string message) =>
        new(LocalApiOutcome.UpstreamFailure, 502, JsonSerializer.Serialize(new { error = new { message } }));

    public static LocalApiCompletionResult UpstreamError(int statusCode, string body) =>
        new(LocalApiOutcome.UpstreamFailure, statusCode, body);
}
