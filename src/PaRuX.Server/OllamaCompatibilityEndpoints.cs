using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>
/// Ollama-shaped provider surface over PaRuX's authoritative OpenAI-compatible local serving path.
/// The adapter is semantic, not cosmetic: every non-null field is either translated deliberately or
/// rejected with a useful 400. This prevents a client from asking for tools, vision, JSON Schema or
/// a residency behavior and receiving an ordinary text completion that silently ignored the intent.
/// </summary>
public static class OllamaCompatibilityEndpoints
{
    private const int CompatibilitySchemaVersion = 1;
    private const int MaximumImagesPerMessage = 4;
    private const int MaximumReasoningHistoryCharacters = 128 * 1024;
    private const int MaximumRepeatWindowTokens = 131_072;
    private const int MaximumImageBase64Characters = 16 * 1024 * 1024;
    private static readonly IReadOnlyList<string> SupportedSamplingOptions = Array.AsReadOnly(
        new[] { "temperature", "top_p", "top_k", "min_p", "typical_p", "seed", "stop", "num_predict", "frequency_penalty",
            "presence_penalty", "repeat_penalty", "repeat_last_n" });

    public static void MapOllamaCompatibilityEndpoints(this WebApplication app)
    {
        app.MapGet("/api/version", () => Results.Ok(new
        {
            version = ParuxVersion(),
            parux_ollama_compatibility = CompatibilitySchemaVersion
        }));

        // PaRuX-specific additive discovery endpoint. Native Ollama clients never need to call it,
        // while integrations that care about exact semantics can feature-detect without guessing.
        app.MapGet("/api/parux/capabilities", () => Results.Ok(BuildCapabilityContract()));

        app.MapGet("/api/tags", (LocalApiServerService localApi) =>
            Results.Ok(BuildTags(localApi.ListCatalogModels())));

        app.MapPost("/api/show", async (HttpRequest request, HttpResponse httpResponse, LocalApiServerService localApi, CancellationToken ct) =>
        {
            string? body = await ReadBodyAsync(request, httpResponse, ct);
            if (body == null) return Results.Empty;
            return BuildShowResult(body, localApi.ListCatalogModels);
        });

        app.MapPost("/api/chat", async (
            HttpRequest request, HttpResponse response, LocalApiServerService localApi, CancellationToken ct) =>
        {
            var duration = OllamaRequestDuration.Start();
            string? body = await ReadBodyAsync(request, response, ct);
            if (body == null) return;
            await AnswerAsync(body, response, localApi, generate: false, ct, duration);
        });

        app.MapPost("/api/generate", async (
            HttpRequest request, HttpResponse response, LocalApiServerService localApi, CancellationToken ct) =>
        {
            var duration = OllamaRequestDuration.Start();
            string? body = await ReadBodyAsync(request, response, ct);
            if (body == null) return;
            await AnswerAsync(body, response, localApi, generate: true, ct, duration);
        });

        app.MapGet("/api/ps", async (LocalAiProcessManager process, CancellationToken ct) =>
        {
            if (process.GetVerifiedCurrentRouterLaunchBinding() is { } router)
            {
                IReadOnlyList<HotModelPoolCatalog.Entry> loaded =
                    await OllamaOwnedHotPoolResidency.ReadAsync(process, router, ct).ConfigureAwait(false);
                return Results.Ok(new { models = loaded.Select(entry => DescribeRunningModel(entry.Alias, entry.ModelPath)).ToArray() });
            }
            var resident = await OllamaOwnedTextResidency.ReadAsync(process, ct).ConfigureAwait(false);
            IReadOnlyDictionary<string, object>[] models = resident is null
                ? [] : [DescribeRunningModel("local-default", resident.ModelPath, resident.ContextLength)];
            return Results.Ok(new { models });
        });

        app.MapPost("/api/embeddings", async (
            HttpRequest request, HttpResponse response, LocalApiEmbeddingsService embeddingsApi, CancellationToken ct) =>
        {
            string? body = await ReadBodyAsync(request, response, ct);
            if (body == null) return Results.Empty;
            return HandleEmbeddings(body, embeddingsApi, ct);
        });

        app.MapPost("/api/embed", async (
            HttpRequest request, HttpResponse response, CancellationToken ct) =>
        {
            string? body = await ReadBodyAsync(request, response, ct);
            if (body == null) return Results.Empty;
            return HandleEmbedWith(body, (payload, truncate, token) => request.HttpContext.RequestServices
                .GetRequiredService<LocalApiEmbeddingsService>().CreateEmbeddings(payload, truncate, token), ct);
        });
    }

    internal static IResult BuildShowResult(string body,
        Func<IReadOnlyList<LocalApiServerService.LocalApiModel>> listCatalog)
    {
        if (!TryReadShowModel(body, out string name, out string? optionError))
            return Results.BadRequest(new
            {
                error = optionError ?? "a single non-empty model selector is required",
                parux_ollama_compatibility = CompatibilitySchemaVersion
            });
        // Reuse only the advertised catalogue, and require a unique match
        // even when one colliding spelling is identical to the input.
        LocalApiServerService.LocalApiModel? model = null;
        foreach (LocalApiServerService.LocalApiModel candidate in listCatalog())
        {
            if (!string.Equals(candidate.id, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (model is not null)
                return Results.NotFound(new { error = "model '" + name + "' not found" });
            model = candidate;
        }
        if (model == null)
            return Results.NotFound(new { error = "model '" + name + "' not found" });

        return Results.Ok(new
        {
            license = string.Empty,
            modelfile = string.Empty,
            parameters = string.Empty,
            template = string.Empty,
            // Official SDKs require this key even when the logical alias has no exposed
            // architecture metadata. Do not invent physical-model parameters for an alias.
            model_info = new Dictionary<string, object>(),
            details = OllamaShowDetails.ForConfiguredRoute(model.ModelPath,
                string.Equals(model.id, LocalApiEmbeddingsService.ModelId, StringComparison.Ordinal)),
            capabilities = BuildShowCapabilities(model.id, model)
        });
    }

    internal static object BuildCapabilityContract() => new
    {
        schema_version = CompatibilitySchemaVersion,
        protocol = "ollama-compatible",
        implementation = "PaRuX",
        behavior = "supported-or-explicit-error",
        chat = new
        {
            streaming = true,
            tools = "buffered",
            streaming_tools = true,
            streaming_tools_requires_think_false = true,
            vision_base64_images = true,
            format_json = true,
            format_json_schema = true,
            think_boolean = true,
            think_levels = false,
            thinking_history = "explicit-attested-managed-text",
            keep_alive = false,
            logprobs = true
        },
        generate = new
        {
            streaming = true,
            vision_base64_images = true,
            format_json = true,
            format_json_schema = true,
            think_boolean = true,
            think_levels = false,
            suffix = false,
            raw = false,
            keep_alive = false,
            logprobs = true
        },
        embeddings = true,
        embed = true,
        embed_empty_batch = true,
        embed_truncate = true,
        embed_dimensions = new[] { EmbeddingService.Dimensions },
        embed_prefix_dimensions = new { min = 1, max = EmbeddingService.Dimensions - 1 },
        ps = true,
        options = SupportedSamplingOptions,
        unsupported_status = 400
    };

    public static IReadOnlyList<string> BuildShowCapabilities(
        string? modelId,
        LocalApiServerService.LocalApiModel? model)
    {
        if (model == null)
            return Array.Empty<string>();

        return BuildShowCapabilities(
            modelId,
            model.ModelPath ?? model.real_model,
            FindProjectorCandidates(modelId, model.ModelPath));
    }

    public static IReadOnlyList<string> BuildShowCapabilities(
        string? modelId,
        string? modelPath,
        IEnumerable<string>? projectorCandidates)
    {
        string modelFileName = string.IsNullOrWhiteSpace(modelPath) ? string.Empty : Path.GetFileName(modelPath);
        string category = ModelCategoryClassifier.Classify(
            modelId ?? string.Empty,
            new[] { modelFileName },
            tags: null);

        if (category == ModelCategoryClassifier.Embedding)
            return new[] { "embedding" };
        if (category == ModelCategoryClassifier.Reranker)
            return Array.Empty<string>();

        // Vision is decided by the projector manifest family plus a managed projector pairing, not by
        // the single-winner name category: a 4B "Thinking" or natively multimodal model whose name
        // classifies as reasoning/general is still vision-capable once its projector is paired.
        IReadOnlyList<string> nameCapabilities = ModelCategoryClassifier.CapabilitiesOf(modelFileName, null, modelId);
        var capabilities = new List<string> { "completion", "chat" };
        if (HasPairedVisionProjector(modelPath, projectorCandidates))
            capabilities.Add("vision");
        capabilities.Add("tools");
        if (nameCapabilities.Contains(ModelCategoryClassifier.Reasoning))
            capabilities.Add("thinking");
        return capabilities;
    }

    public static string[] FindProjectorCandidates(string? modelId, string? modelPath)
    {
        if (VisionProjectorManifest.Default.FamilyFor(modelPath) is not { VisionCapable: true })
            return Array.Empty<string>();

        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            return Array.Empty<string>();

        string? directory = Path.GetDirectoryName(modelPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return Array.Empty<string>();

        try
        {
            return Directory.EnumerateFiles(directory, "*.gguf", SearchOption.TopDirectoryOnly)
                .Where(GgufFileNaming.IsProjector)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static bool HasPairedVisionProjector(string? modelPath, IEnumerable<string>? projectorCandidates)
    {
        VisionProjectorManifest manifest = VisionProjectorManifest.Default;
        VisionFamily? family = manifest.FamilyFor(modelPath);
        if (family is not { VisionCapable: true })
            return false;

        string[] matchingProjectors = (projectorCandidates ?? Array.Empty<string>())
            .Where(GgufFileNaming.IsProjector)
            .Where(path => string.Equals(
                Path.GetDirectoryName(path) ?? string.Empty,
                Path.GetDirectoryName(modelPath) ?? string.Empty,
                StringComparison.OrdinalIgnoreCase))
            .Where(path => manifest.FamilyFor(path)?.Id == family.Id)
            .ToArray();
        return manifest.ChooseProjector(matchingProjectors) != null;
    }

    private static readonly HashSet<string> EmbeddingFields = new(StringComparer.Ordinal)
    { "model", "input" };

    /// <summary>
    /// The embedding service takes a model and text. The modern route can explicitly select
    /// a bounded normalized prefix of the native width (zero means the default), and
    /// control text truncation. No per-request model or residency options are emulated.
    /// </summary>
    internal static IResult? ReadEmbeddingRequest(string body, bool legacy,
        out JsonNode? input, out bool truncate) => ReadEmbeddingRequest(body, legacy, out input, out truncate, out _);

    private static IResult? ReadEmbeddingRequest(string body, bool legacy,
        out JsonNode? input, out bool truncate, out int dimensions)
    {
        input = null;
        truncate = true;
        dimensions = 0;
        try
        {
            JsonObject root = ReadCompletionRequest(body);
            foreach ((string name, JsonNode? value) in root)
            {
                if (value == null || EmbeddingFields.Contains(name) || (legacy && name == "prompt")) continue;
                // Native SDKs can serialize an initialized option map as {}.
                // No options were requested; populated or malformed maps remain unsupported.
                if (name == "options" && value is JsonObject { Count: 0 }) continue;
                if (!legacy && name == "truncate")
                {
                    if (value is not JsonValue flag || !flag.TryGetValue(out truncate))
                        return InvalidEmbeddingRequest("'truncate' must be a boolean");
                    continue;
                }
                if (!legacy && name == "dimensions")
                {
                    if (value is not JsonValue dimensionValue || !dimensionValue.TryGetValue(out int dimension)
                        || dimension < 0)
                        return InvalidEmbeddingRequest("'dimensions' must be a non-negative integer");
                    if (dimension > EmbeddingService.Dimensions)
                        return InvalidEmbeddingRequest("The local embedding model supports dimensions from 0 to "
                            + EmbeddingService.Dimensions + " (0 for the default)");
                    dimensions = dimension;
                    continue;
                }
                string guidance = name switch
                {
                    "keep_alive" => "PaRuX owns model residency",
                    "truncate" => "use /api/embed for explicit truncation control",
                    "dimensions" => "use /api/embed to request the native embedding dimension",
                    "options" => "embedding runtime options are not configurable per request",
                    "prompt" => "use input on /api/embed",
                    _ => "this field is not supported"
                };
                return InvalidEmbeddingRequest(Unsupported("embedding request field '" + name + "'", guidance).Message);
            }

            JsonNode? modernInput = root["input"];
            JsonNode? legacyPrompt = legacy ? root["prompt"] : null;
            input = legacyPrompt ?? modernInput;
            if (input == null) return InvalidEmbeddingRequest(legacy ? "prompt is required" : "input is required");
            if (legacy)
            {
                if (input is not JsonValue text || !text.TryGetValue(out string? promptText)
                    || string.IsNullOrWhiteSpace(promptText))
                    return InvalidEmbeddingRequest("prompt must be a non-empty string");

                // Keep the existing single-input alias, but never embed one text
                // while silently discarding a second, different non-null input.
                if (legacyPrompt != null && modernInput != null &&
                    (modernInput is not JsonValue alias || !alias.TryGetValue(out string? aliasText)
                        || !string.Equals(promptText, aliasText, StringComparison.Ordinal)))
                    return InvalidEmbeddingRequest("prompt and input must specify the same text on /api/embeddings");
            }

            // A vector cannot be relabeled as if it came from the client's requested model.
            // The compatibility routes currently serve only this explicitly discoverable alias.
            string model = RequireString(root, "model");
            if (!string.Equals(model, LocalApiEmbeddingsService.ModelId, StringComparison.Ordinal))
                return Results.NotFound(new
                {
                    error = "requested embedding model not found; use '" + LocalApiEmbeddingsService.ModelId + "'",
                    parux_ollama_compatibility = CompatibilitySchemaVersion
                });

            if (!legacy)
            {
                // Ollama v0.13.5 treats a literal empty scalar like an empty
                // batch, but every string in an array is an ordered input.
                // Reject unsupported shapes before resolving the engine.
                if (input is JsonValue scalar && scalar.TryGetValue(out string? text) && text is not null)
                {
                    if (text.Length == 0) input = new JsonArray();
                }
                else if (input is not JsonArray batch || batch.Any(item =>
                    item is not JsonValue value || !value.TryGetValue(out string? itemText) || itemText is null))
                {
                    return InvalidEmbeddingRequest("'input' must be a string or an array of strings");
                }
            }
            return null;
        }
        catch (OllamaCompatibilityException exception) { return InvalidEmbeddingRequest(exception.Message); }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return InvalidEmbeddingRequest("invalid request body");
        }
    }

    private static IResult InvalidEmbeddingRequest(string message) => Results.BadRequest(new
    {
        error = message,
        parux_ollama_compatibility = CompatibilitySchemaVersion
    });

    internal static IResult HandleEmbeddings(string body, LocalApiEmbeddingsService embeddingsApi, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ReadEmbeddingRequest(body, legacy: true, out JsonNode? input, out _) is IResult rejected) return rejected;

        var openAiRequest = new JsonObject
        {
            ["model"] = LocalApiEmbeddingsService.ModelId,
            ["input"] = input!.DeepClone()
        };

        LocalApiCompletionResult result = embeddingsApi.CreateEmbeddings(openAiRequest.ToJsonString(), truncate: true, ct);
        ct.ThrowIfCancellationRequested();
        if (result.StatusCode != StatusCodes.Status200OK)
        {
            string message = ExtractErrorMessage(result.Body);
            return Results.Json(new
            {
                error = message,
                parux_ollama_compatibility = CompatibilitySchemaVersion
            }, statusCode: result.StatusCode);
        }

        IResult translated = TranslateEmbedResponse(result.Body, inputCount: 1, legacy: true,
            expectedDimensions: EmbeddingService.Dimensions);
        ct.ThrowIfCancellationRequested();
        return translated;
    }

    internal static IResult HandleEmbed(string body, LocalApiEmbeddingsService embeddingsApi, CancellationToken ct = default) =>
        HandleEmbedWith(body, (payload, truncate, token) => embeddingsApi.CreateEmbeddings(payload, truncate, token), ct);

    internal static IResult HandleEmbedWith(string body,
        Func<string, bool, CancellationToken, LocalApiCompletionResult> createEmbeddings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ReadEmbeddingRequest(body, legacy: false, out JsonNode? input, out bool truncate,
            out int dimensions) is IResult rejected) return rejected;

        // An explicitly empty modern batch needs no inference or residency
        // changes. All request validation, including the exact model alias,
        // has already succeeded. Do not materialize the embedding service.
        ct.ThrowIfCancellationRequested();
        if (input is JsonArray { Count: 0 })
            return Results.Ok(new { model = LocalApiEmbeddingsService.ModelId, embeddings = Array.Empty<float[]>() });

        var openAiRequest = new JsonObject
        {
            ["model"] = LocalApiEmbeddingsService.ModelId,
            ["input"] = input!.DeepClone()
        };

        LocalApiCompletionResult result = createEmbeddings(openAiRequest.ToJsonString(), truncate, ct);
        ct.ThrowIfCancellationRequested();
        if (result.StatusCode != StatusCodes.Status200OK)
        {
            string message = ExtractErrorMessage(result.Body);
            return Results.Json(new
            {
                error = message,
                parux_ollama_compatibility = CompatibilitySchemaVersion
            }, statusCode: result.StatusCode);
        }

        int inputCount = input is JsonArray batch ? batch.Count : 1;
        IResult translated = TranslateEmbedResponse(result.Body, inputCount, expectedDimensions: EmbeddingService.Dimensions,
            requestedDimensions: dimensions);
        ct.ThrowIfCancellationRequested();
        return translated;
    }

    internal static IResult TranslateEmbedResponse(string body, int inputCount, bool legacy = false,
        int? expectedDimensions = null, int requestedDimensions = 0)
    {
        try
        {
            using JsonDocument responseDoc = JsonDocument.Parse(body, new JsonDocumentOptions
            {
                MaxDepth = 12,
                AllowDuplicateProperties = false
            });
            JsonElement root = responseDoc.RootElement;
            if (inputCount < 1 || (legacy && inputCount != 1) || root.ValueKind != JsonValueKind.Object
                || (root.TryGetProperty("error", out JsonElement error) && error.ValueKind != JsonValueKind.Null)
                || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array
                || data.GetArrayLength() != inputCount)
                return InvalidEmbedResponse();

            // Ollama's native wire omits indices. Restore input order only when the
            // complete result supplies exactly one valid vector for each index.
            var embeddings = new float[inputCount][];
            int dimensions = expectedDimensions ?? -1;
            foreach (JsonElement row in data.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object
                    || !row.TryGetProperty("index", out JsonElement position) || position.ValueKind != JsonValueKind.Number
                    || !position.TryGetInt32(out int index) || index < 0 || index >= inputCount
                    || embeddings[index] is not null
                    || !row.TryGetProperty("embedding", out JsonElement embedding) || embedding.ValueKind != JsonValueKind.Array
                    || embedding.GetArrayLength() == 0)
                    return InvalidEmbedResponse();

                dimensions = dimensions < 0 ? embedding.GetArrayLength() : dimensions;
                if (embedding.GetArrayLength() != dimensions) return InvalidEmbedResponse();
                float[] vector = new float[dimensions];
                int column = 0;
                foreach (JsonElement cell in embedding.EnumerateArray())
                {
                    if (cell.ValueKind != JsonValueKind.Number || !cell.TryGetSingle(out float value)
                        || !float.IsFinite(value)) return InvalidEmbedResponse();
                    vector[column++] = value;
                }
                // Read and validate all native coordinates before projecting an
                // explicit prefix; malformed tails cannot certify a partial result.
                if (requestedDimensions > dimensions) return InvalidEmbedResponse();
                if (!legacy && requestedDimensions > 0 && requestedDimensions < dimensions)
                {
                    if (!TryNormalizeEmbeddingPrefix(vector, requestedDimensions, out float[] prefix))
                        return InvalidEmbedResponse();
                    vector = prefix;
                }
                embeddings[index] = vector;
            }

            if (legacy) return Results.Ok(new { embedding = embeddings[0] });

            int? promptTokens = root.TryGetProperty("usage", out JsonElement usage)
                && usage.ValueKind == JsonValueKind.Object
                && usage.TryGetProperty("prompt_tokens", out JsonElement pt)
                && pt.ValueKind == JsonValueKind.Number && pt.TryGetInt32(out int count) && count >= 0
                ? count : null;

            return Results.Ok(new
            {
                model = LocalApiEmbeddingsService.ModelId,
                embeddings,
                prompt_eval_count = promptTokens
            });
        }
        catch (JsonException) { return InvalidEmbedResponse(); }
    }

    // Ollama v0.13.5 EmbedHandler normalizes a sliced prefix with float
    // accumulation and a 1e-12 denominator floor. PaRuX's embedding service
    // already returns a normalized full vector; never change that default wire.
    private static bool TryNormalizeEmbeddingPrefix(float[] vector, int dimensions, out float[] prefix)
    {
        prefix = vector[..dimensions];
        float sumSquares = 0;
        foreach (float component in prefix) sumSquares += component * component;
        if (!float.IsFinite(sumSquares)) return false;
        float multiplier = (float)(1.0 / Math.Max(Math.Sqrt(sumSquares), 1e-12));
        for (int i = 0; i < prefix.Length; i++) prefix[i] *= multiplier;
        return true;
    }

    private static IResult InvalidEmbedResponse() =>
        Results.Json(new
        {
            error = "Local embedding response does not match the requested inputs.",
            parux_ollama_compatibility = CompatibilitySchemaVersion
        }, statusCode: StatusCodes.Status502BadGateway);

    private static string ExtractErrorMessage(string responseBody)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("error", out JsonElement error))
            {
                if (error.ValueKind == JsonValueKind.String)
                    return error.GetString() ?? "unknown error";
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out JsonElement msg))
                    return msg.GetString() ?? "unknown error";
            }
        }
        catch { }
        return responseBody;
    }

    private static async Task AnswerAsync(
        string body, HttpResponse response, LocalApiServerService localApi, bool generate, CancellationToken ct,
        OllamaRequestDuration duration)
    {
        string logicalModel;
        bool stream;
        bool includeThinking;
        bool includeLogprobs;
        bool requiresManagedReasoningReplay;
        bool observedUserInput;
        int? requestedTopLogprobs;
        OllamaStructuredFormat requestedFormat;
        string openAiRequest;
        HashSet<string>? offeredTools = null;
        try
        {
            JsonObject request = ReadCompletionRequest(body);
            // The native receipt carries the logical selector sent to the router,
            // not the provider's private physical model or a pre-normalized echo.
            logicalModel = NormalizeCompletionSelector(ReadOptionalString(request, "model"));
            stream = ReadCompletionFlag(request, "stream", defaultValue: true);
            openAiRequest = TranslateCompletionRequest(request, logicalModel, generate,
                allowManagedReasoningReplay: !generate, out requiresManagedReasoningReplay, out observedUserInput);
            requestedFormat = OllamaStructuredCompletion.ForRequest(request["format"]);
            includeThinking = ReadCompletionFlag(request, "think", defaultValue: false);
            includeLogprobs = ReadCompletionFlag(request, "logprobs", defaultValue: false);
            requestedTopLogprobs = request["top_logprobs"] is JsonValue top && top.TryGetValue(out int count) ? count : null;
            offeredTools = stream
                ? ReadOfferedStreamTools(openAiRequest, request, includeLogprobs)
                : ReadOfferedBufferedTools(request);
        }
        catch (OllamaCompatibilityException ex)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            await response.WriteAsJsonAsync(new
            {
                error = ex.Message,
                parux_ollama_compatibility = CompatibilitySchemaVersion
            }, cancellationToken: ct);
            return;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // JsonNode can parse an escaped string lazily and throw InvalidOperationException
            // when translation reads an invalid Unicode escape. Keep this handler scoped to
            // request preparation: provider or transport failures are not malformed input.
            response.StatusCode = StatusCodes.Status400BadRequest;
            await response.WriteAsJsonAsync(new { error = "invalid request body" }, cancellationToken: ct);
            return;
        }

        if (!stream)
        {
            LocalApiCompletionResult buffered = requiresManagedReasoningReplay
                ? await localApi.CompleteOllamaReasoningReplayAsync(openAiRequest, ct)
                : await localApi.CompleteAsync(openAiRequest, ct);
            if (buffered.StatusCode >= 400)
            {
                response.StatusCode = ClientFacingStatus(buffered.StatusCode, buffered.Body);
                response.ContentType = "application/json";
                await response.WriteAsync(OllamaErrorJson(buffered.Body), ct);
                return;
            }

            string frame;
            try { frame = FrameWithStructuredFormat(logicalModel, DateTime.UtcNow.ToString("o"), buffered.Body, generate, includeThinking, includeLogprobs, requestedTopLogprobs, offeredTools, requestedFormat, observedUserInput, duration); }
            catch (OllamaCompatibilityException ex)
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
                await response.WriteAsJsonAsync(new { error = ex.Message }, cancellationToken: ct);
                return;
            }

            response.ContentType = "application/json";
            await response.WriteAsync(frame, ct);
            return;
        }

        response.ContentType = "application/x-ndjson";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        var translator = new OllamaStreamTranslator(response.Body, logicalModel, generate, includeThinking, includeLogprobs,
            requestedTopLogprobs, offeredTools, requestedFormat, observedUserInput, duration);
        string streamingRequest = WithStreaming(openAiRequest);
        LocalApiCompletionResult streamed = requiresManagedReasoningReplay
            ? await localApi.StreamOllamaReasoningReplayAsync(streamingRequest, translator, ct)
            : await localApi.StreamOllamaAsync(streamingRequest, translator, ct);

        if (streamed.StatusCode >= 400 && !translator.WroteAnyContent)
        {
            response.StatusCode = ClientFacingStatus(streamed.StatusCode, streamed.Body);
            response.ContentType = "application/json";
            await response.WriteAsync(OllamaErrorJson(streamed.Body), ct);
            return;
        }

        if (streamed.StatusCode >= 400 && translator.WroteAnyContent)
        {
            await translator.WriteErrorAsync(ExtractErrorMessage(streamed.Body), ct);
            return;
        }

        if (includeLogprobs && !translator.HasLogprobs)
        {
            if (translator.WroteAnyContent)
                await translator.WriteErrorAsync(OllamaLogprobs.Unavailable, ct);
            else
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
                await response.WriteAsJsonAsync(new { error = OllamaLogprobs.Unavailable }, cancellationToken: ct);
            }
            return;
        }

        if (!translator.StructuredOutputIsComplete)
        {
            if (translator.WroteAnyContent)
                await translator.WriteErrorAsync(OllamaStructuredCompletion.InvalidResult, ct);
            else
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
                response.ContentType = "application/json";
                await response.WriteAsJsonAsync(new { error = OllamaStructuredCompletion.InvalidResult }, cancellationToken: ct);
            }
            return;
        }

        try { await translator.WriteDoneAsync(ct); }
        catch (OllamaStreamTranslator.ReplayWitnessUnavailableException) when (requiresManagedReasoningReplay)
        {
            if (translator.WroteAnyContent)
                await translator.WriteErrorAsync(OllamaStreamTranslator.ReplayWitnessUnavailableException.MessageText, ct);
            else
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
                response.ContentType = "application/json";
                await response.WriteAsJsonAsync(new { error = OllamaStreamTranslator.ReplayWitnessUnavailableException.MessageText },
                    cancellationToken: ct);
            }
        }
    }

    /// <summary>
    /// The resident provider reports "image input is not supported" as an HTTP 500 when the loaded
    /// model has no vision projector. That is a client-visible capability mismatch, not a server
    /// fault, so surface it as the same explicit 400 every other unsupported feature uses.
    /// </summary>
    internal static int ClientFacingStatus(int upstreamStatus, string upstreamBody) =>
        upstreamStatus == StatusCodes.Status500InternalServerError
        && upstreamBody.Contains("image input is not supported", StringComparison.OrdinalIgnoreCase)
            ? StatusCodes.Status400BadRequest
            : upstreamStatus;

    internal static HashSet<string>? ReadOfferedStreamTools(string openAiRequest, JsonObject nativeRequest, bool includeLogprobs)
    {
        using JsonDocument document = JsonDocument.Parse(openAiRequest);
        if (!document.RootElement.TryGetProperty("tools", out JsonElement tools) || tools.GetArrayLength() == 0) return null;
        if (nativeRequest["think"] is not JsonValue think || !think.TryGetValue(out bool enabled) || enabled || includeLogprobs)
            throw Unsupported("streaming tool calls", "set think=false without logprobs, or set stream=false");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement tool in tools.EnumerateArray())
        {
            string name = tool.GetProperty("function").GetProperty("name").GetString()!;
            if (names.Count >= OllamaStreamToolProposals.MaximumCalls
                || name.Length > OllamaStreamToolProposals.MaximumNameCharacters || !names.Add(name))
                throw Unsupported("streaming tool definitions", "use distinct bounded function names or set stream=false");
        }
        return names;
    }

    private static HashSet<string>? ReadOfferedBufferedTools(JsonObject request)
    {
        if (request["tools"] is not JsonArray { Count: > 0 } tools) return null;
        // Translation has already validated each definition and forwarded its name unchanged.
        return tools.Select(tool => tool!["function"]!["name"]!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string WithStreaming(string openAiRequest)
    {
        JsonNode? node = JsonNode.Parse(openAiRequest);
        if (node is not JsonObject rewritten) throw new JsonException("Translated request is not an object.");
        rewritten["stream"] = true;
        rewritten["stream_options"] = new JsonObject { ["include_usage"] = true };
        return rewritten.ToJsonString();
    }

    /// <summary>
    /// Translate Ollama request semantics to the OpenAI-compatible contract already served by
    /// PaRuX/llama-server. Non-null unknown fields and unsupported options fail closed.
    /// </summary>
    internal static string ToOpenAiRequest(string body, string model, bool generate) =>
        TranslateCompletionRequest(ReadCompletionRequest(body), NormalizeCompletionSelector(model), generate,
            allowManagedReasoningReplay: false, out _);

    private static string NormalizeCompletionSelector(string? model) =>
        string.IsNullOrWhiteSpace(model) ? "local-default" : model.Trim();

    private static JsonObject ReadCompletionRequest(string body)
    {
        JsonNode? parsed = JsonNode.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body,
            documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        return parsed as JsonObject
            ?? throw new OllamaCompatibilityException("request body must be a JSON object");
    }

    private static bool ReadCompletionFlag(JsonObject root, string name, bool defaultValue) =>
        root[name] is JsonValue value && value.TryGetValue(out bool flag) ? flag : defaultValue;

    internal static string TranslateCompletionRequest(JsonObject root, string model, bool generate,
        bool allowManagedReasoningReplay, out bool requiresManagedReasoningReplay) =>
        TranslateCompletionRequest(root, model, generate, allowManagedReasoningReplay,
            out requiresManagedReasoningReplay, out _);

    internal static string TranslateCompletionRequest(JsonObject root, string model, bool generate,
        bool allowManagedReasoningReplay, out bool requiresManagedReasoningReplay, out bool observedUserInput)
    {
        ValidateTopLevel(root, generate);
        requiresManagedReasoningReplay = false;
        var request = new JsonObject
        {
            ["model"] = model,
            ["stream"] = false
        };

        if (generate)
            request["messages"] = TranslateGenerateMessages(root);
        else
            request["messages"] = TranslateChatMessages(root, allowManagedReasoningReplay, out requiresManagedReasoningReplay);

        TranslateTools(root, request, generate);
        TranslateFormat(root, request);
        TranslateThinking(root, request);
        TranslateLogprobs(root, request);
        TranslateOptions(root, request);
        // An exactly empty local Ollama Generate prompt is a preload request, not a completion.
        if (generate && string.IsNullOrEmpty(ReadOptionalString(root, "prompt")))
            throw Unsupported("model preload with an empty generate prompt", "PaRuX owns model residency; supply a non-empty prompt for generation");
        observedUserInput = HasObservedUserText(request["messages"] as JsonArray);
        return request.ToJsonString();
    }

    // A nonblank literal in the final user turn is strong enough to rule out
    // a reported aggregate of zero; do not infer tokens from tool schemas,
    // pictures, role markers, whitespace or older context a runtime may trim.
    private static bool HasObservedUserText(JsonArray? messages)
    {
        if (messages is not { Count: > 0 } || messages[^1] is not JsonObject last
            || last["role"] is not JsonValue role || !role.TryGetValue<string>(out var value) || value != "user")
            return false;
        JsonNode? content = last["content"];
        return IsNonblank(content) || content is JsonArray parts && parts.Any(part =>
            part is JsonObject item && item["type"] is JsonValue kind
            && kind.TryGetValue<string>(out var type) && type == "text" && IsNonblank(item["text"]));

        static bool IsNonblank(JsonNode? node) => node is JsonValue literal && literal.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text);
    }

    private static void ValidateTopLevel(JsonObject root, bool generate)
    {
        HashSet<string> allowed = generate
            ? new(StringComparer.Ordinal)
            {
                "model", "prompt", "system", "images", "format", "stream", "think", "raw",
                "suffix", "template", "keep_alive", "options", "logprobs", "top_logprobs"
            }
            : new(StringComparer.Ordinal)
            {
                "model", "messages", "tools", "format", "stream", "think", "keep_alive",
                "options", "logprobs", "top_logprobs"
            };

        foreach ((string name, JsonNode? value) in root)
        {
            if (allowed.Contains(name) || value == null) continue;
            throw Unsupported("request field '" + name + "'");
        }

        if (root["model"] != null) _ = ReadOptionalString(root, "model");
        if (root["stream"] != null && (root["stream"] is not JsonValue streamValue
            || !streamValue.TryGetValue(out bool _)))
            throw new OllamaCompatibilityException("'stream' must be a boolean");

        if (root["keep_alive"] != null)
            throw Unsupported("keep_alive", "PaRuX owns model residency and does not silently unload/reload a resident per Ollama request");

        if (generate)
        {
            // The official Go GenerateRequest serializes the zero-value template
            // as an empty string. Only that inert value is equivalent to omission.
            if (!string.IsNullOrEmpty(ReadOptionalString(root, "template")))
                throw Unsupported("generate template override", "PaRuX keeps its local provider chat-template boundary authoritative");
            if (root["suffix"] != null)
            {
                string? suffix = ReadOptionalString(root, "suffix");
                if (!string.IsNullOrEmpty(suffix)) throw Unsupported("generate suffix/FIM");
            }
            if (root["raw"] != null)
            {
                if (root["raw"] is not JsonValue rawValue || !rawValue.TryGetValue(out bool raw))
                    throw new OllamaCompatibilityException("'raw' must be a boolean");
                if (raw) throw Unsupported("raw prompt mode", "PaRuX keeps its local provider chat-template boundary authoritative");
            }
        }
    }

    private static void ValidateSupportedFields(JsonObject value, HashSet<string> supported, string scope)
    {
        foreach ((string name, JsonNode? child) in value)
        {
            if (!supported.Contains(name) && child != null)
                throw Unsupported(scope + " field '" + name + "'");
        }
    }

    private static JsonArray TranslateGenerateMessages(JsonObject root)
    {
        var messages = new JsonArray();
        if (root["system"] != null) _ = ReadOptionalString(root, "system");
        string prompt = ReadOptionalString(root, "prompt") ?? string.Empty;
        if (root["images"] != null && root["images"] is not JsonArray)
            throw new OllamaCompatibilityException("'images' must be an array of base64 strings");
        if (root["system"] is JsonValue systemValue && systemValue.TryGetValue(out string? system)
            && !string.IsNullOrEmpty(system))
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = system });
        }

        var user = new JsonObject { ["role"] = "user" };
        user["content"] = BuildContent(prompt, root["images"] as JsonArray, "generate.images");
        messages.Add(user);
        return messages;
    }

    private static JsonArray TranslateChatMessages(JsonObject root, bool allowManagedReasoningReplay,
        out bool requiresManagedReasoningReplay)
    {
        requiresManagedReasoningReplay = false;
        if (root["messages"] is not JsonArray source || source.Count == 0)
            throw new OllamaCompatibilityException("'messages' must be a non-empty array");

        var output = new JsonArray();
        var pendingToolIds = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
        var pendingExplicitToolNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var completedToolIds = new HashSet<string>(StringComparer.Ordinal);
        var usedToolIds = new HashSet<string>(StringComparer.Ordinal);
        int generatedToolId = 0;
        int remainingReasoningCharacters = MaximumReasoningHistoryCharacters;
        bool ordinaryTextHistory = root["tools"] is null or JsonArray { Count: 0 };

        foreach (JsonNode? node in source)
        {
            if (node is not JsonObject message)
                throw new OllamaCompatibilityException("each Ollama message must be a JSON object");
            string role = RequireString(message, "role").ToLowerInvariant();
            ValidateMessageFields(message, role);
            if (role is not ("system" or "user" or "assistant" or "tool"))
                throw new OllamaCompatibilityException("unsupported Ollama message role '" + role + "'");

            if (role == "tool")
            {
                ordinaryTextHistory = false;
                string? explicitId = message.ContainsKey("tool_call_id") ? RequireString(message, "tool_call_id") : null;
                string id;
                if (explicitId is not null)
                {
                    string? toolName = ReadOptionalString(message, "tool_name");
                    if (explicitId.Length > 256
                        || !pendingExplicitToolNames.TryGetValue(explicitId, out string? expectedName)
                        || (toolName is not null && !string.Equals(toolName, expectedName, StringComparison.Ordinal))
                        || completedToolIds.Contains(explicitId))
                        throw new OllamaCompatibilityException("tool result does not match an unused preceding assistant tool_call_id");
                    id = explicitId;
                }
                else
                {
                    string toolName = RequireString(message, "tool_name");
                    if (!pendingToolIds.TryGetValue(toolName, out Queue<string>? queue))
                        throw new OllamaCompatibilityException("tool result has no preceding matching assistant tool call");
                    // Results matched by ID can arrive out of order. An older
                    // name-only result must consume the next still unused call.
                    while (queue.Count > 0 && completedToolIds.Contains(queue.Peek()))
                        queue.Dequeue();
                    if (queue.Count == 0)
                        throw new OllamaCompatibilityException("tool result has no preceding matching assistant tool call");
                    id = queue.Dequeue();
                }
                completedToolIds.Add(id);
                output.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = id,
                    ["content"] = ReadOptionalString(message, "content") ?? string.Empty
                });
                continue;
            }

            if (message["images"] != null && message["images"] is not JsonArray)
                throw new OllamaCompatibilityException("message.images must be an array of base64 strings");
            if (message["tool_calls"] != null && message["tool_calls"] is not JsonArray)
                throw new OllamaCompatibilityException("message.tool_calls must be an array");

            JsonArray? images = message["images"] as JsonArray;
            if (images is { Count: > 0 } || message["tool_calls"] is JsonArray { Count: > 0 })
                ordinaryTextHistory = false;
            string content = ReadOptionalString(message, "content") ?? string.Empty;
            var translated = new JsonObject
            {
                ["role"] = role,
                ["content"] = BuildContent(content, images, "messages.images")
            };

            string? thinking = ReadOptionalString(message, "thinking");
            if (!string.IsNullOrEmpty(thinking))
            {
                if (!allowManagedReasoningReplay)
                    throw Unsupported("assistant thinking history", "use native text Chat on a verified managed reasoning-preserve runtime");
                if (role != "assistant" || thinking.Length > remainingReasoningCharacters)
                    throw new OllamaCompatibilityException("assistant thinking history exceeds the bounded replay limit or has an invalid role");
                remainingReasoningCharacters -= thinking.Length;
                requiresManagedReasoningReplay = true;
                translated["reasoning_content"] = thinking;
            }

            if (message["tool_calls"] is JsonArray calls && calls.Count > 0)
            {
                if (role != "assistant")
                    throw new OllamaCompatibilityException("tool_calls are valid only on assistant messages");
                JsonArray translatedCalls = TranslateAssistantToolCalls(calls, pendingToolIds, pendingExplicitToolNames, usedToolIds, ref generatedToolId);
                translated["tool_calls"] = translatedCalls;
                if (content.Length == 0 && images == null) translated["content"] = null;
            }

            output.Add(translated);
        }

        if (requiresManagedReasoningReplay && !ordinaryTextHistory)
            throw Unsupported("assistant thinking history", "reasoning replay is limited to text Chat without tools or images");
        return output;
    }

    private static void ValidateMessageFields(JsonObject message, string role)
    {
        HashSet<string> allowed = role == "tool"
            ? new(StringComparer.Ordinal) { "role", "content", "tool_name", "tool_call_id" }
            : role == "assistant"
                ? new(StringComparer.Ordinal) { "role", "content", "images", "tool_calls", "thinking" }
                : new(StringComparer.Ordinal) { "role", "content", "images" };
        foreach ((string name, JsonNode? value) in message)
        {
            if (!allowed.Contains(name) && value != null)
                throw Unsupported("message field '" + name + "'");
        }
    }

    private static JsonArray TranslateAssistantToolCalls(
        JsonArray calls,
        Dictionary<string, Queue<string>> pendingToolIds,
        Dictionary<string, string> pendingExplicitToolNames,
        HashSet<string> usedToolIds,
        ref int generatedToolId)
    {
        var result = new JsonArray();
        foreach (JsonNode? callNode in calls)
        {
            if (callNode is not JsonObject call || call["function"] is not JsonObject function)
                throw new OllamaCompatibilityException("each tool_call must contain a function object");
            ValidateSupportedFields(call, new HashSet<string>(StringComparer.Ordinal) { "id", "type", "function" }, "tool_call");
            string? type = ReadOptionalString(call, "type");
            if (type != null && !string.Equals(type, "function", StringComparison.Ordinal))
                throw Unsupported("tool_call type '" + type + "'");
            ValidateSupportedFields(function, new HashSet<string>(StringComparer.Ordinal) { "name", "arguments", "index" }, "tool_call.function");
            // The buffered Ollama response includes this positional index. Native clients
            // can replay it unchanged, but it must not reorder or rebind a tool call.
            if (function["index"] is JsonNode index
                && (index is not JsonValue indexValue || !indexValue.TryGetValue(out int position) || position != result.Count))
                throw new OllamaCompatibilityException("tool_call.function.index must match the zero-based tool position");
            string name = RequireString(function, "name");
            JsonNode? argumentsNode = function["arguments"];
            string arguments = argumentsNode switch
            {
                JsonObject or JsonArray => argumentsNode.ToJsonString(),
                JsonValue value when value.TryGetValue(out string? text) => text ?? "{}",
                null => "{}",
                _ => throw new OllamaCompatibilityException("tool-call arguments must be a JSON object/array or JSON string")
            };

            // Preserve valid client IDs, while keeping generated IDs collision-free across the
            // complete translated transcript (including calls whose tool result already arrived).
            string? suppliedId = ReadOptionalString(call, "id");
            if (call["id"] != null && string.IsNullOrWhiteSpace(suppliedId))
                throw new OllamaCompatibilityException("tool_call id must be a non-empty string when supplied");
            if (suppliedId != null && suppliedId.Length > 256)
                throw new OllamaCompatibilityException("tool_call id must be at most 256 characters");

            string id;
            if (suppliedId != null)
            {
                id = suppliedId;
                if (!usedToolIds.Add(id))
                    throw new OllamaCompatibilityException("tool_call id '" + id + "' is duplicated in the Ollama transcript");
                pendingExplicitToolNames.Add(id, name);
            }
            else
            {
                do
                {
                    id = "call_ollama_" + (++generatedToolId).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                while (!usedToolIds.Add(id));
            }
            if (!pendingToolIds.TryGetValue(name, out Queue<string>? queue))
            {
                queue = new Queue<string>();
                pendingToolIds[name] = queue;
            }
            queue.Enqueue(id);

            result.Add(new JsonObject
            {
                ["id"] = id,
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = name,
                    ["arguments"] = arguments
                }
            });
        }
        return result;
    }

    private static JsonNode BuildContent(string text, JsonArray? images, string field)
    {
        if (images == null || images.Count == 0) return JsonValue.Create(text)!;
        if (images.Count > MaximumImagesPerMessage)
            throw new OllamaCompatibilityException(field + " supports at most " + MaximumImagesPerMessage + " images per message");

        var parts = new JsonArray();
        if (!string.IsNullOrEmpty(text))
            parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });

        foreach (JsonNode? imageNode in images)
        {
            if (imageNode is not JsonValue imageValue || !imageValue.TryGetValue(out string? base64)
                || string.IsNullOrWhiteSpace(base64))
                throw new OllamaCompatibilityException(field + " must contain non-empty base64 strings");
            if (base64.Length > MaximumImageBase64Characters)
                throw new OllamaCompatibilityException(field + " image exceeds the bounded PaRuX compatibility payload limit");

            byte[] bytes;
            try { bytes = Convert.FromBase64String(base64); }
            catch (FormatException) { throw new OllamaCompatibilityException(field + " contains invalid base64 image data"); }
            string mediaType = DetectImageMediaType(bytes)
                ?? throw new OllamaCompatibilityException(field + " supports PNG, JPEG, GIF or WebP image data");

            parts.Add(new JsonObject
            {
                ["type"] = "image_url",
                // Forward the bytes we validated, not the caller's possibly
                // line-wrapped base64 text inside a data URI.
                ["image_url"] = new JsonObject { ["url"] = "data:" + mediaType + ";base64," + Convert.ToBase64String(bytes) }
            });
        }
        return parts;
    }

    private static string? DetectImageMediaType(ReadOnlySpan<byte> bytes)
    {
        // This is a media-type check, not an image decoder. Require the full
        // fixed signatures instead of labelling incomplete near-matches as images.
        ReadOnlySpan<byte> png = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
        if (bytes.StartsWith(png))
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff)
            return "image/jpeg";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))
            return "image/gif";
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        return null;
    }

    private static void TranslateTools(JsonObject root, JsonObject request, bool generate)
    {
        if (root["tools"] == null) return;
        if (generate) throw Unsupported("tools on /api/generate");
        if (root["tools"] is not JsonArray tools) throw new OllamaCompatibilityException("'tools' must be an array");

        // An empty Ollama tool list requests ordinary chat. Do not send tool
        // metadata to the provider unless the client offered a function.
        if (tools.Count == 0) return;

        var translated = new JsonArray();
        foreach (JsonNode? node in tools)
        {
            if (node is not JsonObject tool || tool["function"] is not JsonObject function)
                throw new OllamaCompatibilityException("each tool must contain a function object");
            ValidateSupportedFields(tool, new HashSet<string>(StringComparer.Ordinal) { "type", "function" }, "tool");
            ValidateSupportedFields(function, new HashSet<string>(StringComparer.Ordinal)
                { "name", "description", "parameters" }, "tool.function");
            string type = ReadOptionalString(tool, "type") ?? "function";
            if (!string.Equals(type, "function", StringComparison.Ordinal))
                throw Unsupported("tool type '" + type + "'");
            string name = RequireString(function, "name");
            var openAiFunction = new JsonObject { ["name"] = name };
            string? description = ReadOptionalString(function, "description");
            if (!string.IsNullOrWhiteSpace(description)) openAiFunction["description"] = description;
            if (function["parameters"] is JsonNode parameters)
            {
                if (parameters is not JsonObject)
                    throw new OllamaCompatibilityException("tool.function.parameters must be a JSON Schema object");
                openAiFunction["parameters"] = parameters.DeepClone();
            }
            translated.Add(new JsonObject { ["type"] = "function", ["function"] = openAiFunction });
        }
        request["tools"] = translated;
    }

    private static void TranslateFormat(JsonObject root, JsonObject request)
    {
        JsonNode? format = root["format"];
        if (format == null) return;
        if (format is JsonValue value && value.TryGetValue(out string? text))
        {
            // Ollama treats an explicit empty format as unset. Preserve plain
            // completion when an SDK serializes that default instead of omitting it.
            if (text is "") return;
            if (!string.Equals(text, "json", StringComparison.OrdinalIgnoreCase))
                throw Unsupported("format '" + text + "'", "use 'json' or a JSON Schema object");
            request["response_format"] = new JsonObject { ["type"] = "json_object" };
            return;
        }
        if (format is JsonObject schema)
        {
            var structured = new LocalStructuredOutputRequest("ollama_response", schema.ToJsonString(), Strict: true);
            try { request["response_format"] = StructuredOutputJson.BuildOpenAiResponseFormat(structured); }
            catch (InvalidDataException ex) { throw new OllamaCompatibilityException("invalid Ollama JSON Schema format: " + ex.Message); }
            return;
        }
        throw new OllamaCompatibilityException("'format' must be 'json' or a JSON Schema object");
    }

    private static void TranslateThinking(JsonObject root, JsonObject request)
    {
        JsonNode? think = root["think"];
        if (think == null) return;
        if (think is JsonValue value && value.TryGetValue(out bool enabled))
        {
            request["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = enabled };
            return;
        }
        if (think is JsonValue stringValue && stringValue.TryGetValue(out string? level))
            throw Unsupported("think level '" + level + "'", "boolean think=true/false is supported; PaRuX does not invent a mapping for model-specific Ollama effort levels");
        throw new OllamaCompatibilityException("'think' must be a boolean on this PaRuX compatibility version");
    }

    private static void TranslateLogprobs(JsonObject root, JsonObject request)
    {
        if (root["logprobs"] is JsonNode logprobs)
        {
            if (logprobs is not JsonValue logValue || !logValue.TryGetValue(out bool enabled))
                throw new OllamaCompatibilityException("'logprobs' must be a boolean");
            request["logprobs"] = enabled;
        }
        if (root["top_logprobs"] is JsonNode top)
        {
            if (top is not JsonValue topValue || !topValue.TryGetValue(out int count) || count is < 0 or > 20)
                throw new OllamaCompatibilityException("'top_logprobs' must be an integer from 0 to 20");
            // Zero is the native default and carries no request when log probabilities
            // are disabled. Some OpenAI-compatible providers reject the field even at zero.
            if (request["logprobs"]?.GetValue<bool>() != true)
            {
                if (count > 0)
                    throw new OllamaCompatibilityException("'top_logprobs' requires logprobs=true");
                return;
            }
            request["top_logprobs"] = count;
        }
    }

    private static void TranslateOptions(JsonObject root, JsonObject request)
    {
        if (root["options"] == null) return;
        if (root["options"] is not JsonObject options)
            throw new OllamaCompatibilityException("'options' must be an object");

        foreach ((string name, JsonNode? value) in options)
        {
            if (value == null) continue;
            if (!SupportedSamplingOptions.Contains(name, StringComparer.Ordinal))
                throw Unsupported("option '" + name + "'");
        }

        CopyNumber(options, request, "temperature", "temperature");
        CopyProbability(options, request, "top_p");
        CopyProbability(options, request, "min_p");
        // The bundled llama-server stores typical_p as a single-precision
        // probability. Support the common nonzero probability range, with
        // one disabling the sampler; no provider defaults are injected.
        if (options["typical_p"] is JsonNode typicalNode)
        {
            if (typicalNode is not JsonValue typicalValue
                || !typicalValue.TryGetValue(out double typical)
                || !double.IsFinite(typical) || typical < float.Epsilon || typical > 1)
                throw new OllamaCompatibilityException("options.typical_p must be a representable probability above 0 and at most 1");
            request["typical_p"] = typical;
        }
        // This compatibility route forwards to PaRuX's owned llama-server.
        // Match the existing local chat sampling domain, without coercion.
        if (options["top_k"] is JsonNode topKNode)
        {
            if (topKNode is not JsonValue topKValue || !topKValue.TryGetValue(out int topK) || topK < 0)
                throw new OllamaCompatibilityException("options.top_k must be a non-negative integer no larger than 2147483647");
            request["top_k"] = topK;
        }
        CopyPenalty(options, request, "frequency_penalty");
        CopyPenalty(options, request, "presence_penalty");
        // The managed llama-server exposes the same multiplicative sampler
        // option. Keep a bounded positive range because logits may be multiplied
        // or divided by this factor. One explicitly disables the penalty.
        if (options["repeat_penalty"] is JsonNode repeatNode)
        {
            if (repeatNode is not JsonValue repeatValue || !repeatValue.TryGetValue(out double factor)
                || !double.IsFinite(factor) || factor is < 0.01 or > 100)
                throw new OllamaCompatibilityException("options.repeat_penalty must be a finite number from 0.01 to 100");
            request["repeat_penalty"] = factor;
        }
        // The bundled llama-server samplers accept only explicit nonnegative
        // windows, not Ollama's -1 (full context). Cap history allocated by
        // a request; do not silently substitute a window or change residency.
        if (options["repeat_last_n"] is JsonNode windowNode)
        {
            if (windowNode is not JsonValue windowValue || !windowValue.TryGetValue(out int window)
                || window is < 0 or > MaximumRepeatWindowTokens)
                throw new OllamaCompatibilityException("options.repeat_last_n must be an integer from 0 to 131072; the full-context sentinel (-1) is not supported");
            request["repeat_last_n"] = window;
        }
        // Ollama and llama-server both use -1 for a random seed. Keep it
        // explicit instead of relying on the provider's configured seed default.
        if (options["seed"] is JsonNode seedNode)
        {
            if (seedNode is not JsonValue seedValue || !seedValue.TryGetValue(out int seed) || seed < -1)
                throw new OllamaCompatibilityException("options.seed must be -1 or a non-negative integer");
            request["seed"] = seed;
        }
        CopyPositiveInteger(options, request, "num_predict", "max_tokens");

        if (options["stop"] is JsonNode stop)
        {
            if (stop is JsonValue stopValue && stopValue.TryGetValue(out string? stopText))
                request["stop"] = stopText;
            else if (stop is JsonArray stopArray && stopArray.All(item => item is JsonValue v && v.TryGetValue(out string? _)))
                request["stop"] = stopArray.DeepClone();
            else
                throw new OllamaCompatibilityException("options.stop must be a string or an array of strings");
        }
    }

    private static void CopyNumber(JsonObject source, JsonObject destination, string sourceName, string destinationName)
    {
        if (source[sourceName] == null) return;
        if (source[sourceName] is not JsonValue value || !value.TryGetValue(out double number) || !double.IsFinite(number))
            throw new OllamaCompatibilityException("options." + sourceName + " must be a finite number");
        destination[destinationName] = number;
    }

    private static void CopyProbability(JsonObject options, JsonObject request, string name)
    {
        if (options[name] is not JsonNode node) return;
        if (node is not JsonValue value || !value.TryGetValue(out double number)
            || !double.IsFinite(number) || number is < 0 or > 1)
            throw new OllamaCompatibilityException("options." + name + " must be a finite number from 0 to 1");
        request[name] = number;
    }

    // Keep these options in the common downstream chat-completions range.
    private static void CopyPenalty(JsonObject options, JsonObject request, string name)
    {
        if (options[name] is not JsonNode node) return;
        if (node is not JsonValue value || !value.TryGetValue(out double number)
            || !double.IsFinite(number) || number is < -2 or > 2)
            throw new OllamaCompatibilityException("options." + name + " must be a finite number from -2 to 2");
        request[name] = number;
    }

    private static void CopyPositiveInteger(JsonObject source, JsonObject destination, string sourceName, string destinationName)
    {
        if (source[sourceName] == null) return;
        if (source[sourceName] is not JsonValue value || !value.TryGetValue(out int number) || number <= 0)
            throw new OllamaCompatibilityException("options." + sourceName + " must be a positive integer");
        destination[destinationName] = number;
    }

    private static string FrameFromOpenAi(
        string model, string createdAt, string openAiBody, bool generate, bool includeThinking, bool includeLogprobs, int? requestedTopLogprobs,
        IReadOnlySet<string>? offeredTools) =>
        FrameWithStructuredFormat(model, createdAt, openAiBody, generate, includeThinking, includeLogprobs,
            requestedTopLogprobs, offeredTools, OllamaStructuredFormat.None);

    internal static string FrameWithStructuredFormat(
        string model, string createdAt, string openAiBody, bool generate, bool includeThinking, bool includeLogprobs, int? requestedTopLogprobs,
        IReadOnlySet<string>? offeredTools, OllamaStructuredFormat requestedFormat, bool observedUserInput = false,
        OllamaRequestDuration? duration = null)
    {
        using JsonDocument document = ParseBufferedReply(openAiBody);
        JsonElement root = document.RootElement;
        JsonElement error = ReadResponseProperty(root, "error", canonicalOnly: true);
        if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new OllamaCompatibilityException("local model returned an error instead of a buffered completion");

        JsonElement choices = ReadResponseProperty(root, "choices", canonicalOnly: true);
        if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
            || choices[0].ValueKind != JsonValueKind.Object)
            throw new OllamaCompatibilityException("local model returned an unexpected OpenAI response shape");

        JsonElement choice = choices[0];
        // The native response can represent the buffered assistant message only.
        // Do not discard another output channel and then report native success.
        JsonElement legacyText = ReadResponseProperty(choice, "text", canonicalOnly: true);
        JsonElement streamedDelta = ReadResponseProperty(choice, "delta", canonicalOnly: true);
        if (streamedDelta.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || (legacyText.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                && !(legacyText.ValueKind == JsonValueKind.String && legacyText.GetRawText().Length == 2)))
            throw new OllamaCompatibilityException("local model returned a buffered choice with an unrepresentable output channel");

        JsonElement message = ReadResponseProperty(choice, "message", canonicalOnly: true);
        JsonElement role = ReadResponseProperty(message, "role", canonicalOnly: true);
        JsonElement text = ReadResponseProperty(message, "content", canonicalOnly: true);
        if (message.ValueKind != JsonValueKind.Object
            || role.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String)
            || text.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
            throw new OllamaCompatibilityException("local model returned a malformed buffered assistant message");

        if (OllamaStreamTranslator.HasUnrelayedAssistantOutput(
            ReadResponseProperty(message, "refusal", canonicalOnly: true),
            ReadResponseProperty(message, "audio", canonicalOnly: true)))
            throw new OllamaCompatibilityException("local model returned assistant output that cannot be represented by the native Ollama response");

        string content;
        string? thinking;
        try
        {
            if (role.ValueKind == JsonValueKind.String && role.GetString() != "assistant")
                throw new OllamaCompatibilityException("local model returned a non-assistant buffered message");
            content = text.ValueKind == JsonValueKind.String ? text.GetString()! : string.Empty;
            thinking = includeThinking ? ReadReasoning(message) : null;
        }
        catch (InvalidOperationException)
        {
            throw new OllamaCompatibilityException("local model returned unreadable buffered assistant text");
        }

        // The native buffered reply is a success only if any supplied terminal field is
        // readable and unambiguous. A genuinely omitted/null field remains compatible.
        var (doneReason, invalidFinish) = OllamaStreamTranslator.ReadFinishReason(choice);
        if (invalidFinish)
            throw new OllamaCompatibilityException("local model returned a malformed buffered finish reason");
        if (OllamaStreamTranslator.IsExplicitFailureReason(doneReason))
            throw new OllamaCompatibilityException("local model did not complete the buffered response");

        // Legacy OpenAI function_call has no native proposal mapping here.
        // Do not let accompanying text turn a dropped proposal into success.
        JsonElement legacyFunctionCall = ReadResponseProperty(message, "function_call", canonicalOnly: true);
        if (doneReason == "function_call"
            || legacyFunctionCall.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new OllamaCompatibilityException("local model returned a legacy function call that cannot be represented by the native Ollama response");

        JsonElement toolCalls = ReadResponseProperty(message, "tool_calls", canonicalOnly: true);
        bool hasToolCalls = toolCalls.ValueKind == JsonValueKind.Array && toolCalls.GetArrayLength() > 0;
        if (toolCalls.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array)
            || (doneReason == "tool_calls" && !hasToolCalls))
            throw new OllamaCompatibilityException("local model returned incomplete or malformed tool calls");
        if (doneReason == "length" && hasToolCalls)
            throw new OllamaCompatibilityException("local model reached the token limit without confirming its tool calls");
        if (generate && hasToolCalls)
            throw new OllamaCompatibilityException("local model returned tool calls that cannot be represented by /api/generate");
        // An explicit empty text is valid (for example an immediate stop). Missing
        // text without requested thinking or supported tool calls is not a reply.
        if (text.ValueKind != JsonValueKind.String && string.IsNullOrEmpty(thinking) && !hasToolCalls)
            throw new OllamaCompatibilityException("local model did not return usable buffered assistant content");

        if (!OllamaStructuredCompletion.IsValid(requestedFormat, content, hasToolCalls))
            throw new OllamaCompatibilityException(OllamaStructuredCompletion.InvalidResult);

        var payload = new JsonObject
        {
            ["model"] = model,
            ["created_at"] = createdAt,
            ["done"] = true
        };
        if (!string.IsNullOrWhiteSpace(doneReason)) payload["done_reason"] = doneReason;

        if (generate)
        {
            payload["response"] = content;
            if (!string.IsNullOrEmpty(thinking)) payload["thinking"] = thinking;
        }
        else
        {
            var ollamaMessage = new JsonObject { ["role"] = "assistant", ["content"] = content };
            if (!string.IsNullOrEmpty(thinking)) ollamaMessage["thinking"] = thinking;
            if (hasToolCalls)
            {
                if (offeredTools is null)
                    throw new OllamaCompatibilityException("local model returned tool calls without an offered tool");
                JsonArray translatedCalls = TranslateOpenAiToolCalls(toolCalls);
                if (translatedCalls.Any(call => !offeredTools.Contains(call!["function"]!["name"]!.GetValue<string>())))
                    throw new OllamaCompatibilityException("local model returned a tool call that was not offered");
                ollamaMessage["tool_calls"] = translatedCalls;
            }
            payload["message"] = ollamaMessage;
        }

        if (includeLogprobs)
        {
            JsonArray? logprobs = OllamaLogprobs.Read(choice, requestedTopLogprobs);
            if (logprobs is not { Count: > 0 })
                throw new OllamaCompatibilityException(OllamaLogprobs.Unavailable);
            payload["logprobs"] = logprobs;
        }

        if (!OllamaReportedTokenUsage.HasAmbiguousChoice(choices))
        {
            CopyUsage(root, payload, message, content.Length > 0 || hasToolCalls || includeLogprobs, observedUserInput);
            if (doneReason == "stop" && !hasToolCalls)
                OllamaProviderDurations.Read(root)?.Write(payload);
            bool terminal = hasToolCalls ? doneReason is "stop" or "tool_calls" : doneReason is "stop" or "length";
            if (terminal && duration?.ReadNanoseconds() is long elapsed)
                payload["total_duration"] = elapsed;
        }
        return payload.ToJsonString();
    }

    internal static JsonArray TranslateOpenAiToolCalls(JsonElement calls)
    {
        var result = new JsonArray();
        int index = 0;
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (JsonElement call in calls.EnumerateArray())
            {
                JsonElement function = ReadResponseProperty(call, "function", canonicalOnly: true);
                JsonElement type = ReadResponseProperty(call, "type", canonicalOnly: true);
                string? name = ReadResponseString(function, "name");
                if (function.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(name)
                    || (type.ValueKind != JsonValueKind.Undefined &&
                        (type.ValueKind != JsonValueKind.String || type.GetString() != "function")))
                    throw new OllamaCompatibilityException("local model returned a malformed tool call");

                JsonElement identifier = ReadResponseProperty(call, "id", canonicalOnly: true);
                string? id = null;
                if (identifier.ValueKind != JsonValueKind.Undefined)
                {
                    if (identifier.ValueKind != JsonValueKind.String
                        || identifier.GetString() is not { } text || !IsPortableProviderToolId(text)
                        || !usedIds.Add(text))
                        throw new OllamaCompatibilityException("local model returned an invalid or duplicate tool call ID");
                    id = text;
                }

                JsonElement reported = ReadResponseProperty(function, "arguments", canonicalOnly: true);
                if (reported.ValueKind != JsonValueKind.String)
                    throw new OllamaCompatibilityException("local model returned malformed tool-call arguments");
                string argumentText = reported.GetString()!;
                using JsonDocument argumentDocument = JsonDocument.Parse(argumentText,
                    new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
                if (argumentDocument.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                    throw new OllamaCompatibilityException("local model returned malformed tool-call arguments");
                ValidateToolArgumentStrings(argumentDocument.RootElement);
                JsonNode? arguments = JsonNode.Parse(argumentText);

                var translated = new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["index"] = index++,
                        ["name"] = name,
                        ["arguments"] = arguments
                    }
                };
                if (id is not null) translated["id"] = id;
                result.Add(translated);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // Decoding an encoded JSON string may fail even after the document parses.
            throw new OllamaCompatibilityException("local model returned malformed tool-call data");
        }
        return result;
    }

    // This is opaque transcript identity, not a tool authorization, model
    // identity, or a place to relay arbitrary provider text.
    internal static bool IsPortableProviderToolId(string id) =>
        id.Length is >= 1 and <= 128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');

    private static void ValidateToolArgumentStrings(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                _ = value.GetString();
                break;
            case JsonValueKind.Object:
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    _ = property.Name;
                    ValidateToolArgumentStrings(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in value.EnumerateArray())
                    ValidateToolArgumentStrings(item);
                break;
        }
    }

    private static JsonDocument ParseBufferedReply(string body)
    {
        try { return JsonDocument.Parse(body); }
        catch (JsonException) { throw new OllamaCompatibilityException("local model returned unparseable OpenAI response JSON"); }
    }

    private static JsonElement ReadResponseProperty(JsonElement obj, string name, bool canonicalOnly = false)
    {
        JsonElement result = default;
        if (obj.ValueKind != JsonValueKind.Object) return result;
        foreach (JsonProperty property in obj.EnumerateObject())
        {
            if (!property.NameEquals(name))
            {
                if (canonicalOnly)
                {
                    string decodedName;
                    try { decodedName = property.Name; }
                    catch (InvalidOperationException)
                    {
                        throw new OllamaCompatibilityException("local model returned an unreadable OpenAI response field");
                    }
                    if (string.Equals(decodedName, name, StringComparison.OrdinalIgnoreCase))
                        throw new OllamaCompatibilityException("local model returned an ambiguous OpenAI response field");
                }
                continue;
            }
            if (result.ValueKind != JsonValueKind.Undefined)
                throw new OllamaCompatibilityException("local model returned an ambiguous OpenAI response field");
            result = property.Value;
        }
        return result;
    }

    private static string? ReadResponseString(JsonElement obj, string name) =>
        ReadResponseProperty(obj, name, canonicalOnly: true) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string? ReadReasoning(JsonElement message)
    {
        // A native client has one thinking field. Treat alternate provider spellings
        // as aliases, not as permission to discard a conflicting requested trace.
        string? thinking = null;
        foreach (string key in new[] { "reasoning_content", "reasoning", "thinking" })
        {
            JsonElement value = ReadResponseProperty(message, key, canonicalOnly: true);
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
            if (value.ValueKind != JsonValueKind.String)
                throw new OllamaCompatibilityException("local model returned malformed buffered thinking");
            string? text = value.GetString();
            if (string.IsNullOrEmpty(text)) continue;
            if (thinking is not null && !string.Equals(thinking, text, StringComparison.Ordinal))
                throw new OllamaCompatibilityException("local model returned conflicting buffered thinking");
            thinking = text;
        }
        return thinking;
    }

    private static void CopyUsage(JsonElement root, JsonObject payload, JsonElement message, bool observedOutput, bool observedUserInput)
    {
        OllamaReportedTokenUsage usage = OllamaReportedTokenUsage.Read(root);
        if (usage.Conflict) return;
        if (usage.PromptForObservedInput(observedUserInput) is int prompt)
        {
            payload["prompt_eval_count"] = prompt;
            if (usage.CachedPrompt is int cached) payload["prompt_eval_cached_count"] = cached;
        }
        // A think=false caller still received provider-side accounting for any
        // reasoning. Inspect only known string fields, without decoding or relaying them.
        if (!observedOutput && usage.Completion == 0)
            observedOutput = message.EnumerateObject().Any(field =>
                (field.NameEquals("reasoning_content") || field.NameEquals("reasoning") || field.NameEquals("thinking"))
                && field.Value.ValueKind == JsonValueKind.String && field.Value.GetRawText().Length > 2);
        if (usage.CompletionForObservedOutput(observedOutput) is int completion) payload["eval_count"] = completion;
    }

    internal static string ExtractAnswer(string openAiResponseBody)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(openAiResponseBody);
            if (!document.RootElement.TryGetProperty("choices", out JsonElement choices)
                || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return string.Empty;
            JsonElement first = choices[0];
            if (first.TryGetProperty("message", out JsonElement message)
                && message.TryGetProperty("content", out JsonElement content)
                && content.ValueKind == JsonValueKind.String)
                return content.GetString() ?? string.Empty;
            if (first.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
                return text.GetString() ?? string.Empty;
            return string.Empty;
        }
        catch (JsonException) { return string.Empty; }
    }

    internal static IReadOnlyDictionary<string, object> DescribeRunningModel(string alias, string modelPath, int? contextLength = null)
    {
        // The catalog selects a route, not a content hash, expiration lease or measured
        // per-model VRAM value. Ollama clients can represent those optional fields as unknown.
        var metadata = new Dictionary<string, object>
        {
            ["name"] = alias,
            // Report the same reusable public model ID as /api/tags, not its private local filename.
            ["model"] = alias,
            ["details"] = OllamaShowDetails.ForConfiguredRoute(modelPath, usesOnnxEmbedding: false).ToSparseListDetails()
        };
        if (contextLength is > 0) metadata["context_length"] = contextLength.Value;
        try { metadata["size"] = new FileInfo(modelPath).Length; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        return metadata;
    }

    internal static object BuildTags(IReadOnlyList<LocalApiServerService.LocalApiModel> catalog) =>
        new
        {
            models = catalog.Select(entry =>
            {
                var route = OllamaShowDetails.ForConfiguredRoute(entry.ModelPath,
                    string.Equals(entry.id, LocalApiEmbeddingsService.ModelId, StringComparison.Ordinal));
                // Match /api/show for configured containers, without exposing the physical
                // filename or implying that an alias resolves to installed bytes.
                return new { name = entry.id, model = entry.id, details = route.ToSparseListDetails() };
            }).ToArray()
        };

    private static string ParuxVersion() =>
        typeof(OllamaCompatibilityEndpoints).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private static Task<string?> ReadBodyAsync(HttpRequest request, HttpResponse response, CancellationToken ct) =>
        CompatRequestBody.ReadAsync(request, async (status, message) =>
        {
            response.StatusCode = status;
            await response.WriteAsJsonAsync(new { error = message, parux_ollama_compatibility = CompatibilitySchemaVersion }, cancellationToken: ct);
        }, ct);

    /// <summary>Ollama's own error shape is {"error":"message"}; the provider's OpenAI-shaped body is reduced to its message.</summary>
    private static string OllamaErrorJson(string upstreamBody) =>
        new JsonObject { ["error"] = ExtractErrorMessage(upstreamBody) }.ToJsonString();

    private static bool TryReadShowModel(string body, out string model, out string? optionError)
    {
        model = string.Empty;
        optionError = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            string? current = null, legacy = null;
            HashSet<string>? seenOptions = null;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Name is not ("model" or "name"))
                {
                    if (CanonicalShowOption(property.Name) is { } optionName)
                    {
                        if (!(seenOptions ??= new(StringComparer.Ordinal)).Add(optionName))
                        {
                            optionError = "duplicate Ollama show option";
                            return false;
                        }
                        if (!IsDefaultShowOption(optionName, property.Value))
                        {
                            // Field names are known constants here. Never echo the option value.
                            optionError = "unsupported Ollama show option: " + optionName;
                            return false;
                        }
                    }
                    continue;
                }
                if (property.Value.ValueKind != JsonValueKind.String
                    || property.Value.GetString() is not { Length: <= 256 } value
                    || (value.Length > 0 && string.IsNullOrWhiteSpace(value))
                    || !string.Equals(value, value.Trim(), StringComparison.Ordinal)
                    || value.Any(char.IsControl))
                    return false;
                if (property.Name == "model")
                {
                    if (current != null) return false;
                    current = value;
                }
                else
                {
                    if (legacy != null) return false;
                    legacy = value;
                }
            }
            // The official Go ShowRequest emits both strings even when one
            // selector is unset. Remember its occurrence above to reject duplicates.
            bool hasCurrent = !string.IsNullOrEmpty(current);
            bool hasLegacy = !string.IsNullOrEmpty(legacy);
            if ((!hasCurrent && !hasLegacy)
                || (hasCurrent && hasLegacy && !string.Equals(current, legacy, StringComparison.OrdinalIgnoreCase)))
                return false;
            model = (hasCurrent ? current : legacy)!;
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return false; }
    }

    private static string? CanonicalShowOption(string name) => name.ToLowerInvariant() switch
    {
        "system" => "system",
        "template" => "template",
        "verbose" => "verbose",
        "options" => "options",
        "runner" => "runner",
        "all_manifests" => "all_manifests",
        _ => null
    };

    // Go SDK emits empty strings, false and null for a plain ShowRequest. An
    // empty options object likewise changes nothing. Non-default fields would
    // imply metadata (or a manifest) we cannot prove for a configured alias.
    private static bool IsDefaultShowOption(string name, JsonElement value) =>
        value.ValueKind == JsonValueKind.Null || name switch
        {
            "system" or "template" or "runner" => value.ValueKind == JsonValueKind.String
                && value.GetString() == string.Empty,
            "verbose" or "all_manifests" => value.ValueKind == JsonValueKind.False,
            "options" => value.ValueKind == JsonValueKind.Object
                && !value.EnumerateObject().MoveNext(),
            _ => false
        };

    private static bool IsJsonObject(string body)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    private static string RequireString(JsonObject obj, string name)
    {
        string? value = ReadOptionalString(obj, name);
        if (string.IsNullOrWhiteSpace(value)) throw new OllamaCompatibilityException("'" + name + "' must be a non-empty string");
        return value;
    }

    private static string? ReadOptionalString(JsonObject obj, string name)
    {
        if (obj[name] == null) return null;
        if (obj[name] is JsonValue value && value.TryGetValue(out string? text)) return text;
        throw new OllamaCompatibilityException("'" + name + "' must be a string");
    }

    private static OllamaCompatibilityException Unsupported(string feature, string? guidance = null) =>
        new("unsupported Ollama feature: " + feature + (string.IsNullOrWhiteSpace(guidance) ? string.Empty : "; " + guidance));

    internal sealed class OllamaCompatibilityException : Exception
    {
        internal OllamaCompatibilityException(string message) : base(message) { }
    }
}
