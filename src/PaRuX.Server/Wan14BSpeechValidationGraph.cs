using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>One fixed, offline sound-to-video validation graph; not a production route,
/// compatibility verdict, recommended model, downloader, or runtime launcher.</summary>
internal static class Wan14BSpeechValidationGraph
{
    internal const string Publisher = "Comfy-Org/Wan-2.2";
    internal const string Revision = "5df3a4a3ed0628002308022198249dbbbd045d09";
    internal const string Model = "wan2.2_s2v_14B_fp8_scaled.safetensors";
    internal const string AudioEncoder = "wav2vec2_large_english_fp16.safetensors";
    internal const int AudioRate = 16_000;
    internal const int AudioBytes = AudioRate * sizeof(short);
    internal const int NativeFps = 16;
    internal const int PlannedFrames = NativeFps;
    internal const int SampledFrames = PlannedFrames + 1;

    // Fixed publisher identities for reproducible validation only. The total on
    // disk does not estimate runtime VRAM or certify a reference GPU can fit.
    internal static IReadOnlyList<Wan14BImageValidationGraph.Asset> ExpectedAssets { get; } =
        Array.AsReadOnly(new[]
        {
            new Wan14BImageValidationGraph.Asset("diffusion_models", Model, 16_394_832_474,
                "140e75af5534ac3d91e710d9df756f7032addd64b341ba2c1c70e3e6da9aa216"),
            new Wan14BImageValidationGraph.Asset("audio_encoders", AudioEncoder, 630_997_322,
                "f0017a43ea57ef6b3d4866be607844bbd8cada6d30966f7d70044ed0d63d3f9e"),
            new Wan14BImageValidationGraph.Asset("text_encoders", Wan14BImageValidationGraph.TextEncoder, 6_735_906_897,
                "c3355d30191f1f066b26d93fba017ae9809dce6c627dda5f6a66eaa651204f68"),
            new Wan14BImageValidationGraph.Asset("vae", Wan14BImageValidationGraph.DecodeVae, 253_815_318,
                "2fc39d31359a4b0a64f55876d8ff7fa8d780956ae2cb13463b0223e15148976b")
        });

    internal static JsonObject PrepareValidationRun(string? validationId, string? image, string? audio) =>
        Prepare(validationId, image, audio, "A fictional illustrated presenter speaking, with a steady camera.", 7);

    internal static JsonObject Prepare(string? validationId, string? image, string? audio, string? prompt, long seed)
    {
        if (validationId is not { Length: >= 1 and <= 48 } || !validationId.All(Wan14BImageValidationGraph.IsFileStem)
            || !Wan14BImageValidationGraph.AdmittedInput(image) || !AdmittedAudio(audio)
            || string.IsNullOrWhiteSpace(prompt) || prompt.Length > 4000 || seed < 0)
            throw new InvalidDataException("A bounded sound-to-video validation input is required.");

        var graph = new JsonObject
        {
            ["1"] = Node("UNETLoader", new() { ["unet_name"] = Model, ["weight_dtype"] = "default" }),
            ["2"] = Node("CLIPLoader", new()
            {
                ["clip_name"] = Wan14BImageValidationGraph.TextEncoder, ["type"] = "wan", ["device"] = "default"
            }),
            ["3"] = Node("VAELoader", new() { ["vae_name"] = Wan14BImageValidationGraph.DecodeVae }),
            ["4"] = Node("CLIPTextEncode", new() { ["text"] = prompt, ["clip"] = Edge("2") }),
            ["5"] = Node("CLIPTextEncode", new() { ["text"] = "unstable motion, flicker, duplicate frames", ["clip"] = Edge("2") }),
            ["6"] = Node("LoadImage", new() { ["image"] = image }),
            ["7"] = Node("LoadAudio", new() { ["audio"] = audio }),
            ["8"] = Node("AudioEncoderLoader", new() { ["audio_encoder_name"] = AudioEncoder }),
            ["9"] = Node("AudioEncoderEncode", new() { ["audio_encoder"] = Edge("8"), ["audio"] = Edge("7") }),
            ["10"] = Node("WanSoundImageToVideo", new()
            {
                ["positive"] = Edge("4"), ["negative"] = Edge("5"), ["vae"] = Edge("3"), ["ref_image"] = Edge("6"),
                ["audio_encoder_output"] = Edge("9"), ["width"] = 640, ["height"] = 352,
                ["length"] = SampledFrames, ["batch_size"] = 1
            }),
            ["11"] = Node("ModelSamplingSD3", new() { ["model"] = Edge("1"), ["shift"] = 8.0 }),
            ["12"] = Node("KSampler", new()
            {
                ["model"] = Edge("11"), ["positive"] = Edge("10", 0), ["negative"] = Edge("10", 1),
                ["latent_image"] = Edge("10", 2), ["seed"] = seed, ["steps"] = 20, ["cfg"] = 6.0,
                ["sampler_name"] = "uni_pc", ["scheduler"] = "simple", ["denoise"] = 1.0
            }),
            ["13"] = Node("VAEDecode", new() { ["samples"] = Edge("12"), ["vae"] = Edge("3") }),
            // Request exactly one second of picture and mux the same one-second
            // WAV used for conditioning. Actual encoded timing is a separate check.
            ["14"] = Node("ImageFromBatch", new() { ["image"] = Edge("13"), ["batch_index"] = 0, ["length"] = PlannedFrames }),
            ["15"] = Node("CreateVideo", new() { ["images"] = Edge("14"), ["audio"] = Edge("7"), ["fps"] = (double)NativeFps }),
            ["16"] = Node("SaveVideo", new()
            {
                ["video"] = Edge("15"), ["filename_prefix"] = "LocalAI_videos/PaRuX_S2V_validation_" + validationId,
                ["format"] = "auto", ["codec"] = "auto"
            })
        };
        return new JsonObject { ["prompt"] = graph };
    }

    internal sealed record ObservedInputs(ByteIdentity Image, ByteIdentity Speech);
    internal sealed record ByteIdentity(int SizeBytes, string Sha256);

    internal static ObservedInputs ObserveInputs(Stream image, string imageExtension, Stream speech)
    {
        // Validate and hash the same bounded byte copies while the caller owns
        // both read leases. No native image/audio decoding is performed.
        byte[] imageBytes = ReadExactBounded(image, 16, 16 * 1024 * 1024);
        if (!Wan14BImageValidationGraph.HasSupportedImageHeader(imageBytes, imageExtension))
            throw new InvalidDataException("A bounded supported start-image header is required.");
        byte[] speechBytes = ReadExactBounded(speech, 44 + AudioBytes, 44 + AudioBytes);
        using var sample = new MemoryStream(speechBytes, writable: false);
        if (!IsCanonicalSpeechWav(sample))
            throw new InvalidDataException("A canonical one-second 16 kHz mono PCM16 WAV is required.");
        return new(Identify(imageBytes), Identify(speechBytes));
    }

    /// <summary>A path-free observation of the exact graph and staged input bytes, not runtime proof.</summary>
    internal static string InputReceipt(ObservedInputs inputs, ReadOnlySpan<byte> graph, bool inputsOnly = false)
    {
        if (graph.Length is < 1 or > 64 * 1024)
            throw new InvalidDataException("A bounded serialized validation graph is required.");
        if (inputsOnly)
            return JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                scope = "Isolated sound-to-video input-only preflight",
                nativeExecution = "NOT RUN",
                modelAssetVerification = "NOT RUN",
                graph = Identify(graph),
                image = inputs.Image,
                speechWav = inputs.Speech
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            scope = "Isolated sound-to-video validation input bytes only",
            nativeExecution = "NOT RUN",
            graph = Identify(graph),
            image = inputs.Image,
            speechWav = inputs.Speech
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    /// <summary>Compares a previously saved receipt against the current bounded
    /// observations and only the exact serialized graph from this validation builder.
    /// No runtime, asset pins, signature, or later submission is attested.</summary>
    internal static void VerifyInputReceipt(ObservedInputs inputs, string validationId, string image, string audio,
        Stream observedGraph, Stream savedReceipt, bool inputsOnly = false) =>
        _ = VerifyAndIdentifyGraph(inputs, validationId, image, audio, observedGraph, savedReceipt, inputsOnly);

    private static ByteIdentity VerifyAndIdentifyGraph(ObservedInputs inputs, string validationId, string image, string audio,
        Stream observedGraph, Stream savedReceipt, bool inputsOnly)
    {
        byte[] actual = ReadExactBounded(observedGraph, 1, 64 * 1024);
        byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(PrepareValidationRun(validationId, image, audio),
            new JsonSerializerOptions { WriteIndented = true });
        if (!actual.AsSpan().SequenceEqual(canonical))
            throw new InvalidDataException("The graph does not match the exact prepared validation graph.");

        byte[] saved = ReadExactBounded(savedReceipt, 1, 4096);
        try
        {
            using JsonDocument reported = JsonDocument.Parse(saved, new JsonDocumentOptions
            {
                MaxDepth = 4,
                AllowDuplicateProperties = false
            });
            using JsonDocument observed = JsonDocument.Parse(InputReceipt(inputs, actual, inputsOnly));
            if (!JsonElement.DeepEquals(reported.RootElement, observed.RootElement))
                throw new InvalidDataException("The saved validation receipt does not match the current graph and input bytes.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The saved validation receipt is not a supported bounded JSON receipt.");
        }
        return Identify(actual);
    }

    /// <summary>Read-only held recheck of all inputs used to prepare the existing
    /// speech graph. It cannot say which files a later process opened.</summary>
    internal static string VerifyStagedPackage(ObservedInputs inputs, string validationId, string image, string audio,
        Stream observedGraph, Stream savedReceipt, Func<Wan14BImageValidationGraph.Asset, Stream> openAsset)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var graph = VerifyAndIdentifyGraph(inputs, validationId, image, audio, observedGraph, savedReceipt, inputsOnly: false);
        return VerifyAssetRoster(ExpectedAssets, openAsset, () => elapsed.Elapsed < TimeSpan.FromMinutes(30),
            (count, bytes) => JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                scope = "Isolated sound-to-video staged package byte recheck",
                status = "PASS",
                modelAssetVerification = "VERIFIED",
                nativeExecution = "NOT RUN",
                renderer = "NOT RUN",
                publisher = Publisher,
                publisherRevision = Revision,
                modelFiles = count,
                modelBytes = bytes,
                graph,
                image = inputs.Image,
                speechWav = inputs.Speech
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    // The lab package callers supply their exact compile-time four-file pins.
    // Isolate bounded stream custody for small deterministic validation fixtures.
    internal static T VerifyAssetRoster<T>(IReadOnlyList<Wan14BImageValidationGraph.Asset> expectedAssets,
        Func<Wan14BImageValidationGraph.Asset, Stream> openAsset, Func<bool> withinBudget, Func<int,long,T> report,
        long maximumTotalBytes = 24_015_552_011L)
    {
        if (maximumTotalBytes is not (24_015_552_011L or Wan14BImageValidationGraph.ExpectedAssetBytes)
            || expectedAssets.Count != 4 || expectedAssets.Select(asset => (asset.Folder, asset.File)).Distinct().Count() != 4
            || expectedAssets.Any(asset => asset.Bytes is <= 0 or > 17_000_000_000L
                || asset.Sha256.Length != 64 || !asset.Sha256.All(char.IsAsciiHexDigit))
            || expectedAssets.Sum(asset => asset.Bytes) > maximumTotalBytes)
            throw new InvalidDataException("A bounded four-file validation pin set is required.");

        var held = new List<(Stream File, Wan14BImageValidationGraph.Asset Pin)>(expectedAssets.Count);
        try
        {
            foreach (var asset in expectedAssets)
            {
                RequireBudget();
                var stream = openAsset(asset);
                if (held.Any(entry => ReferenceEquals(entry.File, stream)))
                    throw new InvalidDataException("One stream cannot count for multiple model assets.");
                held.Add((stream, asset));
                if (!stream.CanRead || !stream.CanSeek || stream.Position != 0 || stream.Length != asset.Bytes)
                    throw new InvalidDataException("An installed validation asset did not match its exact published length.");
            }

            // Do not open a second path or perform a second full read. Read only
            // the published length and one EOF byte through these held streams.
            var buffer = new byte[1024 * 1024];
            foreach (var (stream, asset) in held)
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long remaining = asset.Bytes;
                while (remaining > 0)
                {
                    RequireBudget();
                    int count = (int)Math.Min(remaining, buffer.Length);
                    int read = stream.Read(buffer, 0, count);
                    if (read is <= 0 || read > count) throw new InvalidDataException("A held validation asset ended unexpectedly.");
                    hash.AppendData(buffer.AsSpan(0, read));
                    remaining -= read;
                }

                RequireBudget();
                if (stream.ReadByte() != -1 || stream.Length != asset.Bytes
                    || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(asset.Sha256)))
                    throw new InvalidDataException("A held validation asset did not match its exact published bytes.");
            }

            RequireBudget();
            if (held.Any(entry => entry.File.Length != entry.Pin.Bytes))
                throw new InvalidDataException("A held validation asset changed length before the complete check.");
            return report(held.Count, expectedAssets.Sum(asset => asset.Bytes));
        }
        finally
        {
            foreach (var (stream, _) in held) stream.Dispose();
        }

        void RequireBudget()
        {
            if (!withinBudget()) throw new InvalidDataException("The read-only staged-package check exceeded its elapsed budget.");
        }
    }

    private static byte[] ReadExactBounded(Stream stream, int minimum, int maximum)
    {
        if (!stream.CanSeek || stream.Position != 0)
            throw new InvalidDataException("An unread, seekable validation input is required.");
        long length = stream.Length;
        if (length < minimum || length > maximum)
            throw new InvalidDataException("An input exceeded its validation byte bounds.");
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("The validation input changed while it was read.");
        return bytes;
    }

    private static ByteIdentity Identify(ReadOnlySpan<byte> bytes) =>
        new(bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));

    /// <summary>Accept only exactly one second of canonical, local-test mono 16 kHz PCM16.
    /// No liberal chunk traversal, decoder, content interpretation, or network access.</summary>
    internal static bool IsCanonicalSpeechWav(Stream stream)
    {
        if (!stream.CanSeek || stream.Position != 0 || stream.Length != 44 + AudioBytes) return false;
        Span<byte> h = stackalloc byte[44];
        try
        {
            stream.ReadExactly(h);
            return h[..4].SequenceEqual("RIFF"u8) && h[8..16].SequenceEqual("WAVEfmt "u8)
                && h[36..40].SequenceEqual("data"u8)
                && BinaryPrimitives.ReadUInt32LittleEndian(h[4..8]) == AudioBytes + 36
                && BinaryPrimitives.ReadUInt32LittleEndian(h[16..20]) == 16
                && BinaryPrimitives.ReadUInt16LittleEndian(h[20..22]) == 1
                && BinaryPrimitives.ReadUInt16LittleEndian(h[22..24]) == 1
                && BinaryPrimitives.ReadUInt32LittleEndian(h[24..28]) == AudioRate
                && BinaryPrimitives.ReadUInt32LittleEndian(h[28..32]) == AudioBytes
                && BinaryPrimitives.ReadUInt16LittleEndian(h[32..34]) == sizeof(short)
                && BinaryPrimitives.ReadUInt16LittleEndian(h[34..36]) == 16
                && BinaryPrimitives.ReadUInt32LittleEndian(h[40..44]) == AudioBytes;
        }
        catch (EndOfStreamException) { return false; }
    }

    private static bool AdmittedAudio(string? name)
    {
        if (name is not { Length: > 4 and <= 128 } || !name.EndsWith(".wav", StringComparison.Ordinal)) return false;
        foreach (char ch in name.AsSpan(0, name.Length - 4))
            if (!Wan14BImageValidationGraph.IsFileStem(ch)) return false;
        return true;
    }

    private static JsonObject Node(string type, JsonObject inputs) => new() { ["class_type"] = type, ["inputs"] = inputs };
    private static JsonArray Edge(string node, int slot = 0) => new(JsonValue.Create(node), JsonValue.Create(slot));
}
