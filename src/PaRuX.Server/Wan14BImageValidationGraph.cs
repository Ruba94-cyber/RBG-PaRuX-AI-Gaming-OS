using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PaRuX.Server;

/// <summary>Data-only, single-clip image-conditioned A14B validation graph. Deliberately
/// not registered for normal media routing or execution: the exact assets and native
/// hardware still have to be admitted on Windows before it is offered to users.</summary>
internal static class Wan14BImageValidationGraph
{
    internal const string Publisher = "Comfy-Org/Wan_2.2_ComfyUI_Repackaged";
    internal const string Revision = "ee6f4a40737a995bf5818954cfce6d59443b0f04";
    internal const int Pixels = 640 * 352;
    internal const int MaximumFrames = 17;
    internal const int NativeFps = 16;
    internal const long ExpectedAssetBytes = 35_579_207_879L;
    internal const string High = "wan2.2_i2v_high_noise_14B_fp8_scaled.safetensors";
    internal const string Low = "wan2.2_i2v_low_noise_14B_fp8_scaled.safetensors";
    internal const string TextEncoder = "umt5_xxl_fp8_e4m3fn_scaled.safetensors";
    internal const string DecodeVae = "wan_2.1_vae.safetensors";

    internal sealed record Asset(string Folder, string File, long Bytes, string Sha256);

    // From the immutable publisher listing. These are expected identities, not local attestations.
    internal static IReadOnlyList<Asset> ExpectedAssets { get; } = Array.AsReadOnly(new[]
    {
        new Asset("diffusion_models", High, 14294742832, "6122e79d55e0f235698d11d657f3b196c5273c830da00b2b013c5a048d5e6a42"),
        new Asset("diffusion_models", Low, 14294742832, "5471a457b6ac404202a5fbe6c11595a3d5641fc766b00f38763f72303fffc21e"),
        new Asset("text_encoders", TextEncoder, 6735906897, "c3355d30191f1f066b26d93fba017ae9809dce6c627dda5f6a66eaa651204f68"),
        new Asset("vae", DecodeVae, 253815318, "2fc39d31359a4b0a64f55876d8ff7fa8d780956ae2cb13463b0223e15148976b")
    });

    internal static JsonObject Prepare(string? validationId, string? startImage, string? prompt, int width, int height,
        int frames, long seed)
    {
        if (validationId is not { Length: >= 1 and <= 48 } || !validationId.All(IsFileStem) ||
            !AdmittedInput(startImage) || string.IsNullOrWhiteSpace(prompt) || prompt.Length > 4000 || seed < 0 ||
            width is < 64 or > 640 || height is < 64 or > 640 || width % 16 != 0 || height % 16 != 0 ||
            (long)width * height > Pixels || frames is < 5 or > MaximumFrames || (frames - 1) % 4 != 0)
            throw new InvalidDataException("Invalid bounded A14B image-validation graph input.");

        // The published native I2V graph uses conditioning outputs 0/1 and latent
        // output 2. Passing empty T2V latents here does not condition on the image.
        var nodes = new JsonObject
        {
            ["1"] = Node("UNETLoader", new() { ["unet_name"] = High, ["weight_dtype"] = "default" }),
            ["2"] = Node("CLIPLoader", new() { ["clip_name"] = TextEncoder, ["type"] = "wan", ["device"] = "default" }),
            ["3"] = Node("VAELoader", new() { ["vae_name"] = DecodeVae }),
            ["4"] = Node("CLIPTextEncode", new() { ["text"] = prompt, ["clip"] = Edge("2") }),
            ["5"] = Node("CLIPTextEncode", new() { ["text"] = "distorted shapes, unstable motion, flicker", ["clip"] = Edge("2") }),
            ["6"] = Node("WanImageToVideo", new()
            {
                ["positive"] = Edge("4"), ["negative"] = Edge("5"), ["vae"] = Edge("3"), ["start_image"] = Edge("15"),
                ["width"] = width, ["height"] = height, ["length"] = frames, ["batch_size"] = 1
            }),
            ["7"] = Node("ModelSamplingSD3", new() { ["model"] = Edge("1"), ["shift"] = 5.0 }),
            ["8"] = Sampler("7", Edge("6", 2), true, seed, 0, 10),
            ["9"] = Node("VAEDecode", new() { ["samples"] = Edge("14"), ["vae"] = Edge("3") }),
            ["10"] = Node("CreateVideo", new() { ["images"] = Edge("9"), ["fps"] = (double)NativeFps }),
            ["11"] = Node("SaveVideo", new()
            {
                ["video"] = Edge("10"), ["filename_prefix"] = "LocalAI_videos/PaRuX_I2V_validation_" + validationId,
                ["format"] = "auto", ["codec"] = "auto"
            }),
            ["12"] = Node("UNETLoader", new() { ["unet_name"] = Low, ["weight_dtype"] = "default" }),
            ["13"] = Node("ModelSamplingSD3", new() { ["model"] = Edge("12"), ["shift"] = 5.0 }),
            ["14"] = Sampler("13", Edge("8"), false, seed, 10, 20),
            ["15"] = Node("LoadImage", new() { ["image"] = startImage })
        };
        return new JsonObject { ["prompt"] = nodes };
    }

    internal sealed record ValidationProfile(int Width, int Height, int Frames)
    {
        private const string Prompt = "A blue ceramic mug on a white table, camera slowly moves to the right.";

        internal static ValidationProfile Parse(string width, string height, string frames) =>
            new(ParseDimension(width), ParseDimension(height), ParseDimension(frames));

        private static int ParseDimension(string value)
        {
            if (value.Length is < 1 or > 3 || (value.Length > 1 && value[0] == '0') ||
                !value.All(char.IsAsciiDigit) ||
                !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int result))
                throw new InvalidDataException("A plain decimal image validation dimension is required.");
            return result;
        }

        internal JsonObject PrepareGraph(string validationId, string startImage) =>
            Prepare(validationId, startImage, Prompt, Width, Height, Frames, 7);

        internal string MakeReceipt(Stream startImage, string imageExtension, ReadOnlySpan<byte> graph) =>
            MakeReceipt(startImage, imageExtension, graph, includePublisherPins: true);

        private string MakeReceipt(Stream startImage, string imageExtension, ReadOnlySpan<byte> graph,
            bool includePublisherPins)
        {
            if (graph.Length is < 1 or > 64 * 1024)
                throw new InvalidDataException("A bounded graph is required.");
            byte[] image = ReadExactBounded(startImage, 16, 16 * 1024 * 1024);
            if (!HasSupportedImageHeader(image, imageExtension))
                throw new InvalidDataException("A bounded supported start-image header is required.");

            var fields = new Dictionary<string, object>
            {
                ["schemaVersion"] = includePublisherPins ? 2 : 1,
                ["scope"] = "Isolated image-to-video profile and input bytes only",
                ["nativeExecution"] = "NOT RUN",
                ["modelAssetVerification"] = "NOT RUN",
                ["width"] = Width,
                ["height"] = Height,
                ["frames"] = Frames,
                ["fps"] = NativeFps,
                ["graph"] = Identify(graph),
                ["image"] = Identify(image)
            };
            if (includePublisherPins)
            {
                // Commit to the current immutable publisher pins without opening
                // a model or claiming any of those expected bytes already exist.
                fields["publisher"] = Publisher;
                fields["publisherRevision"] = Revision;
                fields["expectedAssets"] = ExpectedAssets;
            }
            return JsonSerializer.Serialize(fields, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }

        /// <summary>Recheck exact graph, saved receipt and image bytes; no model, decoder or native execution proof.</summary>
        internal void VerifyReceipt(string validationId, string imageName, Stream image, Stream graph, Stream receipt) =>
            VerifyPreparedProfile(validationId, imageName, image, graph, receipt, requirePublisherPins: false);

        /// <summary>Explicit byte-only recheck. Held Windows input/model handles belong to the separate lab CLI.</summary>
        internal string VerifyStagedPackage(string validationId, string imageName, Stream image, Stream graph,
            Stream receipt, Func<Asset, Stream> openAsset)
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            JsonElement verified = VerifyPreparedProfile(validationId, imageName, image, graph, receipt, requirePublisherPins: true);
            return Wan14BSpeechValidationGraph.VerifyAssetRoster(ExpectedAssets, openAsset,
                () => elapsed.Elapsed < TimeSpan.FromMinutes(30),
                (count, bytes) => JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    scope = "Isolated image-to-video staged package byte recheck",
                    status = "PASS",
                    modelAssetVerification = "VERIFIED",
                    nativeExecution = "NOT RUN",
                    renderer = "NOT RUN",
                    publisher = Publisher,
                    publisherRevision = Revision,
                    modelFiles = count,
                    modelBytes = bytes,
                    width = Width,
                    height = Height,
                    frames = Frames,
                    fps = NativeFps,
                    graph = verified.GetProperty("graph"),
                    image = verified.GetProperty("image")
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), maximumTotalBytes: ExpectedAssetBytes);
        }

        private JsonElement VerifyPreparedProfile(string validationId, string imageName, Stream image,
            Stream graph, Stream receipt, bool requirePublisherPins)
        {
            byte[] canonical = JsonSerializer.SerializeToUtf8Bytes(PrepareGraph(validationId, imageName),
                new JsonSerializerOptions { WriteIndented = true });
            byte[] observed = ReadExactBounded(graph, 1, 64 * 1024);
            if (!observed.AsSpan().SequenceEqual(canonical))
                throw new InvalidDataException("The graph does not match the exact prepared image profile.");

            byte[] saved = ReadExactBounded(receipt, 1, 4096);
            try
            {
                using JsonDocument reported = JsonDocument.Parse(saved, new JsonDocumentOptions
                {
                    MaxDepth = 4,
                    AllowDuplicateProperties = false
                });
                var root = reported.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("schemaVersion", out JsonElement schema)
                    || schema.ValueKind != JsonValueKind.Number
                    || !schema.TryGetInt32(out int version)
                    || version is not (1 or 2) || requirePublisherPins && version != 2)
                    throw new InvalidDataException("The image profile receipt does not contain the required evidence version.");
                using JsonDocument actual = JsonDocument.Parse(MakeReceipt(image, Path.GetExtension(imageName), observed,
                    includePublisherPins: version == 2));
                if (!JsonElement.DeepEquals(root, actual.RootElement))
                    throw new InvalidDataException("The saved image profile receipt does not match the current graph, input or pinned roster.");
                return actual.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new InvalidDataException("The saved image profile receipt is not a supported bounded JSON receipt.");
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

        private static object Identify(ReadOnlySpan<byte> bytes) =>
            new { sizeBytes = bytes.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
    }

    private static JsonObject Sampler(string model, JsonArray latent, bool high, long seed, int start, int end)
        => Node("KSamplerAdvanced", new()
        {
            ["model"] = Edge(model), ["add_noise"] = high ? "enable" : "disable",
            ["noise_seed"] = seed, ["steps"] = 20, ["cfg"] = 3.5,
            ["sampler_name"] = "euler", ["scheduler"] = "simple",
            ["positive"] = Edge("6", 0), ["negative"] = Edge("6", 1), ["latent_image"] = latent,
            ["start_at_step"] = start, ["end_at_step"] = end,
            ["return_with_leftover_noise"] = high ? "enable" : "disable"
        });

    private static JsonObject Node(string type, JsonObject inputs) => new() { ["class_type"] = type, ["inputs"] = inputs };
    private static JsonArray Edge(string node, int slot = 0) => new(JsonValue.Create(node), JsonValue.Create(slot));
    internal static bool IsFileStem(char ch) => ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_';

    internal static bool HasSupportedImageHeader(ReadOnlySpan<byte> header, string extension)
    {
        if (header.Length < 16) return false;
        return extension switch
        {
            ".png" => header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            ".jpg" or ".jpeg" => header[0] == 255 && header[1] == 216 && header[2] == 255,
            ".webp" => header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8),
            _ => false
        };
    }

    internal static bool AdmittedInput(string? name)
    {
        if (name is not { Length: > 4 and <= 128 }) return false;
        int dot = name.IndexOf('.');
        if (dot <= 0 || name[dot..] is not (".png" or ".jpg" or ".jpeg" or ".webp")) return false;
        foreach (char ch in name.AsSpan(0, dot))
            if (!IsFileStem(ch)) return false;
        return true;
    }
}
