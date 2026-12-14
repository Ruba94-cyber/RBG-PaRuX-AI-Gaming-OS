using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Server;

namespace PaRuX.Server.Orchestration;

/// <summary>Real ILocalCompletionClient - a single non-streaming chat completion against the
/// local llama-server instance LocalRuntimeService manages, same endpoint/shape ChatProxyService
/// uses for the interactive chat path. Model is set to "local-default" (ChatCompletionRequest's
/// own default) rather than resolving an AiProfileService role, since agent work should use
/// whatever model is currently active for undirected helpers. A routed specialist
/// instead names its exact model from the same verified launch under the text lease.
///
/// Structured completions remain engine-neutral above this class. Managed llama-server receives
/// the OpenAI-compatible response_format mapping; USER_MANAGED providers receive it only after a
/// bounded live capability probe proves that endpoint can actually honor JSON Schema.
/// </summary>
public sealed class LlamaServerCompletionClient : ILocalCompletionClient
{
    private static readonly HttpClient Http = new(ManagedRuntimePeers.CreateHandler()) { Timeout = TimeSpan.FromMinutes(5) };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Upper bound on a single orchestration completion. Comfortably above any task
    /// graph, verdict or extraction this client is asked for, while still guaranteeing the request
    /// terminates instead of generating until the context is exhausted.</summary>
    internal const int MaxOrchestrationTokens = 2048;

    private readonly LocalRuntimeService _runtime;

    public LlamaServerCompletionClient(LocalRuntimeService runtime) => _runtime = runtime;

    public Task<CompletionResult> CompleteAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken cancellationToken) =>
        CompleteCoreAsync(systemPrompt, userPrompt, structuredOutput: null, structuredOutputApplied: false, cancellationToken);

    public async Task<CompletionResult> CompleteRoutedAsync(string? modelPath, string systemPrompt,
        string userPrompt, CancellationToken cancellationToken)
    {
        if (_runtime.UsesExternalProvider) return CompletionResult.Failure("The routed model must be local.");
        var launch = CurrentLaunch();
        string endpoint = _runtime.ProviderEndpoint;
        await using MediaExecutionCoordinator.Lease textLease = await _runtime
            .AcquireTextInferenceAsync("orchestration:routed-completion", cancellationToken).ConfigureAwait(false);
        var uri = new Uri(endpoint);
        return await CompleteOnRoutedLaunchAsync(modelPath, launch, CurrentLaunch,
            () => !_runtime.UsesExternalProvider && !_runtime.GamingMode && !_runtime.IsGamingEpochClosed
                && !GamingHardOffWatch.MarkerActive() && _runtime.ProviderEndpoint == endpoint,
            async (current, alias, stillCurrent, ct) =>
            {
                using var client = new HttpClient(new ManagedRuntimeKeyHandler(AttestedLoopbackHttp.CreateHandler(
                    server => server.Address.Equals(IPAddress.Loopback) && server.Port == uri.Port && stillCurrent()
                        ? [current.Identity] : Array.Empty<ExpectedPeerIdentity>(),
                    allowUnattestedWhenPlatformUnsupported: false,
                    connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy)))
                { Timeout = Timeout.InfiniteTimeSpan };
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMinutes(5));
                return await SendAsync(client, endpoint, alias, systemPrompt, userPrompt,
                    structuredOutput: null, structuredOutputApplied: false, requireModelEcho: true, deadline.Token).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);

        static TextLaunchBinding? CurrentLaunch()
        {
            TextLaunchBinding? current = LocalAiProcessManager.ReadTextLaunchBinding();
            return current is not null && current.VerifyStillCurrent(LocalAiProcessManager.ReadTextLaunchBinding)
                ? current : null;
        }
    }

    internal static async Task<CompletionResult> CompleteOnRoutedLaunchAsync(string? modelPath, TextLaunchBinding? launch,
        Func<TextLaunchBinding?> readLaunch, Func<bool> scopeCurrent,
        Func<TextLaunchBinding, string, Func<bool>, CancellationToken, Task<CompletionResult>> send, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (launch is null || !TryResolveRoutedAlias(launch, modelPath, out string alias) || !StillCurrent())
            return Refused();

        CompletionResult result = await send(launch, alias, StillCurrent, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return StillCurrent() ? result : Refused();

        bool StillCurrent() => !ct.IsCancellationRequested && scopeCurrent() && ReferenceEquals(launch, readLaunch());
        static CompletionResult Refused() => CompletionResult.Failure(
            "The exact routed local model is no longer confirmed; no other model was selected.");
    }

    private static bool TryResolveRoutedAlias(TextLaunchBinding launch, string? modelPath, out string alias)
    {
        alias = string.Empty;
        if (launch.Descriptor is { } single)
        {
            if (launch.LaunchedPoolEntries.Count != 0 || !ExactTextModelProof.SameAbsolutePath(single.ModelPath, modelPath)
                || !SafeAlias(single.ModelAlias)) return false;
            alias = single.ModelAlias!;
            return true;
        }

        // Use the immutable argv-derived pool, not the mutable catalogue/default.
        if (launch.HasDescriptorRefusal || launch.LaunchedPoolEntries.Count is < 2 or > 3) return false;
        var entries = launch.LaunchedPoolEntries;
        if (entries.Any(entry => entry is null || !SafeAlias(entry.Alias))
            || entries.Select(entry => entry.Alias).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            return false;
        var matching = entries.Where(entry => ExactTextModelProof.SameAbsolutePath(entry.ModelPath, modelPath)).Take(2).ToArray();
        if (matching.Length != 1) return false;
        alias = matching[0].Alias;
        return true;
    }

    private static bool SafeAlias(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public async Task<CompletionResult> CompleteStructuredAsync(
        string systemPrompt,
        string userPrompt,
        LocalStructuredOutputRequest structuredOutput,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(structuredOutput);
        LocalStructuredOutputRequest validated = structuredOutput.Validate();

        if (_runtime.UsesExternalProvider)
        {
            ExternalTextProviderService.StructuredOutputProbeEvidence evidence =
                await ExternalTextProviderService.ProbeStructuredOutputAsync(
                    _runtime.ProviderEndpoint, cancellationToken).ConfigureAwait(false);
            if (!evidence.Supported)
            {
                CompletionResult fallback = await CompleteCoreAsync(
                    systemPrompt, userPrompt, structuredOutput: null,
                    structuredOutputApplied: false, cancellationToken).ConfigureAwait(false);
                return fallback with { StructuredOutputApplied = false };
            }
        }

        return await CompleteCoreAsync(
            systemPrompt, userPrompt, validated,
            structuredOutputApplied: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CompletionResult> CompleteCoreAsync(
        string systemPrompt,
        string userPrompt,
        LocalStructuredOutputRequest? structuredOutput,
        bool structuredOutputApplied,
        CancellationToken cancellationToken)
    {
        await using MediaExecutionCoordinator.Lease textLease = await _runtime
            .AcquireTextInferenceAsync("orchestration:completion", cancellationToken).ConfigureAwait(false);
        string alias = HotModelPoolCatalog.TryGetDefaultAlias(out string poolAlias) ? poolAlias : "local-default";
        return await SendAsync(Http, _runtime.ProviderEndpoint, alias, systemPrompt, userPrompt,
            structuredOutput, structuredOutputApplied, requireModelEcho: false, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<CompletionResult> SendAsync(HttpClient client, string endpoint, string alias,
        string systemPrompt, string userPrompt, LocalStructuredOutputRequest? structuredOutput,
        bool structuredOutputApplied, bool requireModelEcho, CancellationToken cancellationToken)
    {
        var payload = new JsonObject
        {
            ["model"] = alias,
            ["stream"] = false,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = userPrompt }
            },
            // This client serves orchestration utilities - planner task graphs, verifier verdicts,
            // eval answers, research extraction - where the returned *content* is the artifact and
            // the model's private deliberation is not consumed by anything.
            //
            // Leaving thinking on here is not a quality/speed trade, it is a hang. Measured on the
            // 4B fallback model over Vulkan, asking for a two-sentence summary of supplied text:
            // with thinking the request had produced no content after 10 minutes and was abandoned
            // (a shorter capped run showed the entire budget consumed by reasoning_content with
            // content empty and finish_reason "length", which every caller here reads as failure);
            // with thinking disabled the same request answered correctly in 12.6 s. An answer that
            // never arrives has no quality to protect.
            //
            // User-facing chat does NOT use this client - ChatProxyService proxies the provider
            // directly - so reasoning remains fully intact where a user can actually see it.
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
            // Safety net so a runaway generation cannot occupy the runtime indefinitely even if a
            // template ignores the flag above. Generous enough not to truncate a real answer.
            ["max_tokens"] = MaxOrchestrationTokens
        };
        if (structuredOutput != null)
            payload["response_format"] = StructuredOutputJson.BuildOpenAiResponseFormat(structuredOutput);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint + "/v1/chat/completions")
        {
            Content = new StringContent(payload.ToJsonString(JsonOptions), Encoding.UTF8, "application/json")
        };
        // No-op unless the endpoint is genuinely remote and the user stored a key.
        ExternalTextProviderService.ApplyRemoteAuthorization(request, endpoint);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, requireModelEcho ? HttpCompletionOption.ResponseHeadersRead
                : HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CompletionResult.Failure(
                "Could not reach the local model provider: " + ex.Message,
                structuredOutputApplied);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                if (requireModelEcho)
                    return CompletionResult.Failure($"The routed local provider returned HTTP {(int)response.StatusCode}.");
                string detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return CompletionResult.Failure(
                    $"Model provider returned HTTP {(int)response.StatusCode}: {Trim(detail)}",
                    structuredOutputApplied);
            }

            // vNext Phase 55 (failure injection, directive section 119: "worker crash") - a real
            // gap found by reasoning through what happens on an unexpected response shape (e.g. a
            // 200 with "choices":[]): the JsonArray indexer below throws for an out-of-range
            // index, which is neither a JsonException nor OperationCanceledException. Wrapping the
            // whole extraction keeps this method's contract honest: bad provider output becomes a
            // Failure result rather than stranding an orchestration task.
            try
            {
                if (requireModelEcho)
                    await response.Content.LoadIntoBufferAsync(256 * 1024, cancellationToken).ConfigureAwait(false);
                string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (requireModelEcho && !ConfirmsModel(json, alias))
                    return CompletionResult.Failure("The local model reply did not confirm the exact routed model.");
                JsonNode? resultNode = JsonNode.Parse(json);
                string? content = resultNode?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(content))
                    return CompletionResult.Failure("The model returned an empty response.", structuredOutputApplied);
                if (structuredOutputApplied && !StructuredOutputJson.IsValidJsonPayload(content))
                    return CompletionResult.Failure(
                        "The provider claimed structured output but returned invalid JSON.",
                        structuredOutputApplied: true);
                return CompletionResult.Ok(content, structuredOutputApplied);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return CompletionResult.Failure(
                    "Could not parse the model response: " + ex.Message,
                    structuredOutputApplied);
            }
        }
    }

    private static bool ConfirmsModel(string json, string alias)
    {
        using JsonDocument document = JsonDocument.Parse(json,
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
        bool matched = false;
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, "model", StringComparison.OrdinalIgnoreCase))
            {
                if (matched || property.Name != "model" || property.Value.ValueKind != JsonValueKind.String
                    || property.Value.GetString() != alias) return false;
                matched = true;
            }
            else if (string.Equals(property.Name, "error", StringComparison.OrdinalIgnoreCase)
                && (property.Name != "error" || property.Value.ValueKind != JsonValueKind.Null))
                return false;
        }
        return matched;
    }

    private static string Trim(string value)
    {
        value = value.Trim();
        return value.Length <= 300 ? value : value[..300] + "…";
    }
}
