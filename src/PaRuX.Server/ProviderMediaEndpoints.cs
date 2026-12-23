using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// OpenAI-shaped (and, for rerank, Jina/Cohere-shaped) provider routes over PaRuX's existing local
/// reranker, speech and image services. Nothing here installs or downloads anything: an engine that is
/// not already set up is reported as unavailable. Parameters PaRuX cannot honour are refused, not ignored,
/// except where the documentation says so.
/// </summary>
internal static class ProviderMediaEndpoints
{
    internal const int MaximumRerankDocuments = 128;
    internal const int MaximumRerankQueryCharacters = 8 * 1024;
    internal const int MaximumRerankTextCharacters = 1024 * 1024;
    internal const int MaximumSpeechCharacters = 4096;
    internal const int MaximumImagePromptCharacters = 8 * 1024;
    // The audio limit plus room for the multipart boundaries and the small text fields.
    internal const long MaximumTranscriptionBodyBytes = LocalTranscriptionUpload.MaximumBytes + 64 * 1024;

    // Immediate refusal rather than an unbounded queue of buffered request payloads.
    private static readonly SemaphoreSlim RerankGate = new(2, 2);
    private static readonly SemaphoreSlim TranscriptionGate = new(2, 2);
    private static readonly SemaphoreSlim SpeechGate = new(4, 4);
    private static readonly SemaphoreSlim ImageGate = new(1, 1);

    private static readonly HashSet<string> OpenAiVoiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "alloy", "ash", "ballad", "coral", "echo", "fable", "nova", "onyx", "sage", "shimmer", "verse"
    };

    internal static void MapProviderMediaEndpoints(this WebApplication app)
    {
        app.MapPost("/v1/rerank", async (HttpContext context, IRetrievalRerankerProvider reranker,
            LocalRuntimeService runtime, CancellationToken ct) =>
        {
            // The desktop rerank route is owner-only; an owner-issued provider key is the one other caller.
            if (!IsOwnerOrProviderKey(context)) return OwnerRequired();
            if (runtime.GamingMode) return GamingRefusal("Reranking");
            return await AdmitAsync(RerankGate, async () =>
            {
                (string? body, IResult? tooLarge) = await ReadJsonBodyAsync(context.Request, ct);
                if (tooLarge != null) return tooLarge;
                IResult result = HandleRerank(body!, reranker, ct);
                return runtime.GamingMode ? GamingRefusal("Reranking") : result;
            });
        });

        app.MapPost("/v1/audio/transcriptions", async (HttpContext context, SpeechService speech, CancellationToken ct) =>
            await AdmitAsync(TranscriptionGate,
                () => HandleTranscriptionAsync(context.Request, speech.TranscribeAsync, ct)));

        app.MapPost("/v1/audio/translations", () => TranslationRefusal());

        app.MapPost("/v1/audio/speech", async (HttpContext context, SpeechService speech, CancellationToken ct) =>
            await AdmitAsync(SpeechGate, async () =>
            {
                (string? body, IResult? tooLarge) = await ReadJsonBodyAsync(context.Request, ct);
                return tooLarge ?? await HandleSpeechAsync(body!, speech.SynthesizeAsync, ct);
            }));

        app.MapPost("/v1/images/generations", async (HttpContext context, MediaGenerationService generator,
            LocalRuntimeService runtime, ApiKeyService keys, CancellationToken ct) =>
        {
            if (RefuseImageCaller(context, keys.AllowsImageGeneration, CorporateMode.IsActive, runtime.GamingMode)
                is { } refused) return refused;
            return await AdmitAsync(ImageGate, async () =>
            {
                (string? body, IResult? tooLarge) = await ReadJsonBodyAsync(context.Request, ct);
                if (tooLarge != null) return tooLarge;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, runtime.GamingCancellationToken);
                return await HandleImageAsync(body!, generator.GenerateImageAsync, () => runtime.GamingMode,
                    linked.Token, ct);
            });
        });
    }

    /// <summary>The desktop itself, or a loopback caller holding a key the owner issued. Never a paired device or browser.</summary>
    internal static bool IsOwnerOrProviderKey(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } address && System.Net.IPAddress.IsLoopback(address)
        && context.Items["PaRuXOwner"] is string owner
        && (owner == "desktop" || owner.StartsWith("apikey:", StringComparison.Ordinal));

    internal static IResult? RefuseImageCaller(HttpContext context, Func<string, bool> keyMayGenerate,
        bool corporate, bool gaming)
    {
        if (!IsOwnerOrProviderKey(context)) return OwnerRequired();
        // The UI's image route is owner-only: a key reaches it only when the owner turned that on for this key.
        if (context.Items["PaRuXOwner"] is string owner && owner.StartsWith("apikey:", StringComparison.Ordinal)
            && !keyMayGenerate(owner["apikey:".Length..]))
            return Error(StatusCodes.Status403Forbidden,
                "Image generation is off for this API key. The PaRuX owner can enable it in Settings, in the API key list "
                + "(\"Allow image generation\").",
                "permission_error", "image_generation_not_enabled");
        if (corporate)
            return Error(StatusCodes.Status403Forbidden, "This feature is disabled in PaRuX Corporate Lite.",
                "permission_error", "corporate_disabled");
        return gaming ? GamingRefusal("Image generation") : null;
    }

    internal static async Task<IResult> AdmitAsync(SemaphoreSlim gate, Func<Task<IResult>> work)
    {
        if (!gate.Wait(0))
            return Error(StatusCodes.Status429TooManyRequests,
                "PaRuX is already processing the maximum number of these requests. Retry shortly.",
                "rate_limit_error", "server_busy");
        try { return await work().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    internal static IResult HandleRerank(string body, IRetrievalRerankerProvider reranker, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryParseObject(body, out JsonDocument? document)) return Invalid("The request body must be one JSON object.");
        using (document)
        {
            JsonElement root = document!.RootElement;
            string query = Text(root, "query") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(query) || query.Length > MaximumRerankQueryCharacters)
                return Invalid("query must be a non-empty string of at most " + MaximumRerankQueryCharacters + " characters.", "query");
            if (!root.TryGetProperty("documents", out JsonElement list) || list.ValueKind != JsonValueKind.Array
                || list.GetArrayLength() is < 1 or > MaximumRerankDocuments)
                return Invalid("documents must be an array of 1 to " + MaximumRerankDocuments + " entries.", "documents");

            var documents = new List<string>(list.GetArrayLength());
            long characters = 0;
            foreach (JsonElement item in list.EnumerateArray())
            {
                string? text = item.ValueKind == JsonValueKind.String ? item.GetString()
                    : item.ValueKind == JsonValueKind.Object ? Text(item, "text") : null;
                if (string.IsNullOrWhiteSpace(text))
                    return Invalid("Each document must be a non-empty string or an object with a non-empty text.", "documents");
                characters += text.Length;
                if (characters > MaximumRerankTextCharacters)
                    return Error(StatusCodes.Status413PayloadTooLarge, "documents exceed the total text limit.",
                        "invalid_request_error", "payload_too_large");
                documents.Add(text);
            }

            int topN = documents.Count;
            if (root.TryGetProperty("top_n", out JsonElement top) && top.ValueKind != JsonValueKind.Null)
            {
                if (top.ValueKind != JsonValueKind.Number || !top.TryGetInt32(out topN) || topN < 1)
                    return Invalid("top_n must be a positive integer.", "top_n");
                topN = Math.Min(topN, documents.Count);
            }
            bool returnDocuments = false;
            if (root.TryGetProperty("return_documents", out JsonElement include) && include.ValueKind != JsonValueKind.Null)
            {
                if (include.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Invalid("return_documents must be a boolean.", "return_documents");
                returnDocuments = include.GetBoolean();
            }

            if (!reranker.IsAvailable)
                return Unavailable("The local reranking engine is not installed. Install it from PaRuX first.",
                    "engine_unavailable");
            // One call for the whole set: splitting it could mix the score scales of two different engines.
            IReadOnlyList<float?> scores = reranker.TryScoreBatch(query, documents);
            ct.ThrowIfCancellationRequested();
            if (scores.Count != documents.Count || scores.Any(score => score is null || !float.IsFinite(score.Value)))
                return Unavailable("The local reranking engine could not score every document.", "engine_unavailable");

            var results = scores
                // Cross-encoder logits become the 0..1 relevance score Jina and Cohere clients expect.
                .Select((score, index) => (Index: index, Score: 1.0 / (1.0 + Math.Exp(-score!.Value))))
                .OrderByDescending(entry => entry.Score)
                .Take(topN)
                .Select(entry =>
                {
                    var row = new Dictionary<string, object>
                    {
                        ["index"] = entry.Index,
                        ["relevance_score"] = entry.Score
                    };
                    if (returnDocuments) row["document"] = new { text = documents[entry.Index] };
                    return row;
                })
                .ToArray();
            return Results.Json(new { model = reranker.Identity.ModelId, results });
        }
    }

    internal static async Task<IResult> HandleTranscriptionAsync(HttpRequest request,
        Func<TranscribeRequest, CancellationToken, Task<TranscribeResponse>> transcribe, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return Error(StatusCodes.Status415UnsupportedMediaType, "Content-Type must be multipart/form-data.",
                "invalid_request_error", "unsupported_media_type");
        IResult TooLarge() => Error(StatusCodes.Status413PayloadTooLarge,
            "The audio exceeds the " + (LocalTranscriptionUpload.MaximumBytes / (1024 * 1024)) + " MiB limit.",
            "invalid_request_error", "payload_too_large");
        if (request.ContentLength > MaximumTranscriptionBodyBytes) return TooLarge();
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaximumTranscriptionBodyBytes;
        request.HttpContext.Features.Set<IFormFeature>(new FormFeature(request,
            new FormOptions { MultipartBodyLengthLimit = LocalTranscriptionUpload.MaximumBytes }));

        IFormCollection form;
        try { form = await request.ReadFormAsync(ct).ConfigureAwait(false); }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge) { return TooLarge(); }
        catch (InvalidDataException) { return Invalid("The multipart body is malformed or exceeds the upload limit."); }

        if (form.Files.Count != 1 || form.Files[0].Name != "file" || form.Files[0].Length == 0)
            return Invalid("Send exactly one non-empty audio file in the \"file\" field.", "file");
        IFormFile file = form.Files[0];
        if (file.Length > LocalTranscriptionUpload.MaximumBytes) return TooLarge();
        string format = form["response_format"].ToString();
        if (format.Length == 0) format = "json";
        if (format is not ("json" or "text"))
            return Invalid("Only response_format json or text is supported; the local engine returns no timestamps.",
                "response_format");
        if (string.Equals(form["stream"].ToString(), "true", StringComparison.OrdinalIgnoreCase))
            return Invalid("Streaming transcription is not supported.", "stream");
        if (form["prompt"].ToString().Length != 0)
            return Invalid("A transcription prompt is not supported by the local engine.", "prompt");
        if (form.ContainsKey("timestamp_granularities[]") || form.ContainsKey("timestamp_granularities"))
            return Invalid("Timestamps are not supported.", "timestamp_granularities");

        using var audio = new MemoryStream((int)file.Length);
        await file.CopyToAsync(audio, ct).ConfigureAwait(false);
        var work = new TranscribeRequest
        {
            AudioBase64 = Convert.ToBase64String(audio.GetBuffer(), 0, (int)audio.Length),
            // Only the extension is used, to name PaRuX's own temporary file.
            FileName = Path.GetFileName(file.FileName),
            Language = form["language"].ToString()
        };
        try
        {
            TranscribeResponse result = await transcribe(work, ct).ConfigureAwait(false);
            return format == "text" ? Results.Text(result.Text, "text/plain")
                : Results.Json(new { text = result.Text });
        }
        catch (Exception ex) when (SpeechFailure(ex) is { } failure) { return failure; }
    }

    internal static IResult TranslationRefusal() => Error(StatusCodes.Status501NotImplemented,
        "PaRuX has no local speech translation engine. Use /v1/audio/transcriptions, then translate the text with a chat model.",
        "invalid_request_error", "unsupported_operation");

    internal static async Task<IResult> HandleSpeechAsync(string body,
        Func<SynthesizeRequest, CancellationToken, Task<SynthesizeResponse>> synthesize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryParseObject(body, out JsonDocument? document)) return Invalid("The request body must be one JSON object.");
        string input, voice, format;
        using (document)
        {
            JsonElement root = document!.RootElement;
            input = Text(root, "input") ?? string.Empty;
            voice = Text(root, "voice") ?? string.Empty;
            format = Text(root, "response_format") ?? "wav";
            if (string.IsNullOrWhiteSpace(input) || input.Length > MaximumSpeechCharacters)
                return Invalid("input must be a non-empty string of at most " + MaximumSpeechCharacters + " characters.", "input");
            if (format is not ("wav" or "pcm"))
                return Invalid("Only response_format wav (default) or pcm is supported.", "response_format");
            if (root.TryGetProperty("speed", out JsonElement speed) && speed.ValueKind != JsonValueKind.Null
                && (speed.ValueKind != JsonValueKind.Number || !speed.TryGetDouble(out double rate) || rate != 1.0))
                return Invalid("Only speed 1.0 is supported.", "speed");
            if (Text(root, "stream_format") is { } stream && stream != "audio")
                return Invalid("Event streaming speech is not supported.", "stream_format");
        }

        // OpenAI voice names have no local equivalent: PaRuX picks its default voice for the text's language.
        if (OpenAiVoiceNames.Contains(voice)) voice = string.Empty;
        try
        {
            SynthesizeResponse result = await synthesize(new SynthesizeRequest { Text = input, Voice = voice }, ct)
                .ConfigureAwait(false);
            byte[] wav = Convert.FromBase64String(result.Base64Data);
            if (format == "wav") return Results.Bytes(wav, "audio/wav");
            return ReadPcm16Mono24Khz(wav) is { } pcm
                ? Results.Bytes(pcm, "audio/pcm")
                : Error(StatusCodes.Status502BadGateway, "The local speech engine returned audio that is not 24 kHz PCM.",
                    "server_error", "invalid_engine_output");
        }
        catch (Exception ex) when (SpeechFailure(ex) is { } failure) { return failure; }
    }

    /// <summary>The samples of a 16-bit mono 24 kHz WAV (OpenAI's "pcm" format), or null for any other layout.</summary>
    internal static byte[]? ReadPcm16Mono24Khz(byte[] wav)
    {
        if (wav.Length < 12 || !wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !wav.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            return null;
        bool formatMatches = false;
        int offset = 12;
        while (offset <= wav.Length - 8)
        {
            ReadOnlySpan<byte> id = wav.AsSpan(offset, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(offset + 4, 4));
            if (size > (uint)(wav.Length - offset - 8)) return null;
            ReadOnlySpan<byte> chunk = wav.AsSpan(offset + 8, (int)size);
            if (id.SequenceEqual("fmt "u8))
                formatMatches = chunk.Length >= 16
                    && BinaryPrimitives.ReadUInt16LittleEndian(chunk) == 1
                    && BinaryPrimitives.ReadUInt16LittleEndian(chunk[2..]) == 1
                    && BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]) == 24000
                    && BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]) == 16;
            else if (id.SequenceEqual("data"u8))
                return formatMatches ? chunk.ToArray() : null;
            offset += 8 + (int)size + (int)(size & 1);
        }
        return null;
    }

    internal static async Task<IResult> HandleImageAsync(string body,
        Func<ImageGenerationRequest, CancellationToken, Task<ImageGenerationResponse>> generate,
        Func<bool> gamingActive, CancellationToken workToken, CancellationToken callerToken)
    {
        callerToken.ThrowIfCancellationRequested();
        if (!TryParseObject(body, out JsonDocument? document)) return Invalid("The request body must be one JSON object.");
        var work = new ImageGenerationRequest();
        using (document)
        {
            JsonElement root = document!.RootElement;
            string prompt = Text(root, "prompt") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > MaximumImagePromptCharacters)
                return Invalid("prompt must be a non-empty string of at most " + MaximumImagePromptCharacters + " characters.", "prompt");
            work.Prompt = prompt;
            if (root.TryGetProperty("n", out JsonElement count) && count.ValueKind != JsonValueKind.Null
                && (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int n) || n != 1))
                return Invalid("Only n = 1 is supported.", "n");
            string format = Text(root, "response_format") ?? "b64_json";
            if (format != "b64_json")
                return Invalid("Only response_format b64_json is supported; PaRuX does not host image URLs.", "response_format");
            string size = Text(root, "size") ?? "auto";
            if (size != "auto")
            {
                string[] parts = size.Split('x');
                if (parts.Length != 2 || !TryDimension(parts[0], out int width) || !TryDimension(parts[1], out int height))
                    return Invalid("size must be auto or WIDTHxHEIGHT, each 256 to 2048 and a multiple of 8.", "size");
                work.Width = width;
                work.Height = height;
            }
        }

        IResult Stopped() => GamingRefusal("Image generation");
        try
        {
            ImageGenerationResponse image = await generate(work, workToken).ConfigureAwait(false);
            return Results.Json(new
            {
                created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                data = new[] { new { b64_json = image.Base64Data } }
            });
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return gamingActive() ? Stopped()
                : Unavailable("Image generation was stopped before it finished.", "generation_stopped");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return gamingActive() ? Stopped() : Unavailable(ex.Message, "engine_unavailable");
        }
    }

    private static bool TryDimension(string text, out int value) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out value)
        && value is >= 256 and <= 2048 && value % 8 == 0;

    /// <summary>Maps a speech service failure to the OpenAI envelope; null leaves the exception to propagate.</summary>
    private static IResult? SpeechFailure(Exception ex) => ex switch
    {
        UnavailableDuringGamingException => GamingRefusal("Local speech"),
        InvalidDataException => Invalid(ex.Message),
        LocalSttAssetsUnavailableException => Unavailable(ex.Message, SpeechTranscriptionFailure.LocalAssetsUnavailable),
        LocalSpeechAssetsUnavailableException => Unavailable(ex.Message, SpeechSynthesisFailure.LocalAssetsUnavailable),
        // Engine stderr can carry local paths, so it stays out of the third-party reply.
        InvalidOperationException or TimeoutException => Unavailable(
            ex.Message.StartsWith("Transcription failed:", StringComparison.Ordinal)
                || ex.Message.StartsWith("Synthesis failed:", StringComparison.Ordinal)
                ? "The local speech engine could not complete the request." : ex.Message,
            "engine_unavailable"),
        _ => null
    };

    private static async Task<(string? Body, IResult? TooLarge)> ReadJsonBodyAsync(HttpRequest request, CancellationToken ct)
    {
        IResult? refused = null;
        string? body = await CompatRequestBody.ReadAsync(request, (status, message) =>
        {
            refused = Error(status, message, "invalid_request_error", "payload_too_large");
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);
        return (body, refused);
    }

    private static bool TryParseObject(string body, out JsonDocument? document)
    {
        document = null;
        try { document = JsonDocument.Parse(body); }
        catch (JsonException) { return false; }
        if (document.RootElement.ValueKind == JsonValueKind.Object) return true;
        document.Dispose();
        document = null;
        return false;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static IResult Error(int status, string message, string type, string? code, string? param = null) =>
        Results.Json(new { error = new { message, type, param, code } }, statusCode: status);

    private static IResult Invalid(string message, string? param = null) =>
        Error(StatusCodes.Status400BadRequest, message, "invalid_request_error", null, param);

    private static IResult Unavailable(string message, string code) =>
        Error(StatusCodes.Status503ServiceUnavailable, message, "server_error", code);

    private static IResult GamingRefusal(string what) =>
        Error(StatusCodes.Status409Conflict, what + " is unavailable while Gaming Mode is active.",
            "server_error", UnavailableDuringGamingException.ErrorCode);

    private static IResult OwnerRequired() =>
        Error(StatusCodes.Status403Forbidden, "This route requires the PaRuX desktop owner or a local provider API key.",
            "permission_error", "desktop_owner_required");
}
