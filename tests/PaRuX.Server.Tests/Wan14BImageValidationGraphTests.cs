using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class Wan14BImageValidationGraphTests
{
    [Fact]
    public void Both_specialized_experts_receive_the_same_image_conditioning_and_distinct_latents()
    {
        JsonNode graph = Wan14BImageValidationGraph.Prepare("synthetic", "seed.png", "a blue mug on a white table",
            640, 352, 17, 7)["prompt"]!;
        Assert.Equal("WanImageToVideo", graph["6"]!["class_type"]!.GetValue<string>());
        Assert.Equal("LoadImage", graph["15"]!["class_type"]!.GetValue<string>());
        Assert.Equal("seed.png", graph["15"]!["inputs"]!["image"]!.GetValue<string>());
        AssertEdge("6", "start_image", "15", 0);
        AssertEdge("6", "positive", "4", 0);
        AssertEdge("6", "negative", "5", 0);
        AssertEdge("6", "vae", "3", 0);
        foreach (string sampler in new[] { "8", "14" })
        {
            AssertEdge(sampler, "positive", "6", 0);
            AssertEdge(sampler, "negative", "6", 1);
            Assert.Equal(7, graph[sampler]!["inputs"]!["noise_seed"]!.GetValue<long>());
        }
        AssertEdge("8", "latent_image", "6", 2);
        AssertEdge("14", "latent_image", "8", 0);
        AssertEdge("9", "samples", "14", 0);
        Assert.Equal(10, graph["8"]!["inputs"]!["end_at_step"]!.GetValue<int>());
        Assert.Equal(10, graph["14"]!["inputs"]!["start_at_step"]!.GetValue<int>());
        Assert.Equal(20, graph["14"]!["inputs"]!["end_at_step"]!.GetValue<int>());
        Assert.Equal(16d, graph["10"]!["inputs"]!["fps"]!.GetValue<double>());
        Assert.StartsWith("LocalAI_videos/PaRuX_I2V_validation_", graph["11"]!["inputs"]!["filename_prefix"]!.GetValue<string>());
        Assert.Equal(Wan14BImageValidationGraph.High, graph["1"]!["inputs"]!["unet_name"]!.GetValue<string>());
        Assert.Equal(Wan14BImageValidationGraph.Low, graph["12"]!["inputs"]!["unet_name"]!.GetValue<string>());

        void AssertEdge(string node, string input, string incoming, int output)
        {
            JsonNode link = graph[node]!["inputs"]![input]!;
            Assert.Equal(incoming, link[0]!.GetValue<string>());
            Assert.Equal(output, link[1]!.GetValue<int>());
        }
    }

    [Fact]
    public void Published_expected_identities_are_immutable_and_do_not_reuse_the_text_graph()
    {
        var assets = Wan14BImageValidationGraph.ExpectedAssets;
        Assert.Equal(4, assets.Count);
        Assert.Equal(4, assets.Select(asset => asset.Sha256).Distinct(StringComparer.Ordinal).Count());
        Assert.All(assets, asset =>
        {
            Assert.True(asset.Bytes > 0);
            Assert.Matches("^[0-9a-f]{64}$", asset.Sha256);
            Assert.DoesNotContain("t2v", asset.File, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(2, assets.Count(asset => asset.Folder == "diffusion_models"));
        Assert.Null(VideoFamilyContracts.ForFamilyId("wan2.2-i2v-14b"));
    }

    [Theory]
    [InlineData(null, "start.png", 640, 352, 17)]
    [InlineData("../scope", "start.png", 640, 352, 17)]
    [InlineData("case", null, 640, 352, 17)]
    [InlineData("case", "../start.png", 640, 352, 17)]
    [InlineData("case", "start.png [output]", 640, 352, 17)]
    [InlineData("case", "start.png", 640, 368, 17)]
    [InlineData("case", "start.png", 639, 352, 17)]
    [InlineData("case", "start.png", 640, 352, 18)]
    [InlineData("case", "start.png", 640, 352, 21)]
    public void Invalid_reference_names_and_unmeasured_sizes_are_not_emitted(string? id, string? image,
        int width, int height, int frames)
        => Assert.Throws<InvalidDataException>(() =>
            Wan14BImageValidationGraph.Prepare(id, image, "a blue mug", width, height, frames, 0));
    [Fact]
    public void Explicit_portrait_profile_binds_its_dimensions_and_exact_input_bytes_in_path_free_evidence()
    {
        var profile = Wan14BImageValidationGraph.ValidationProfile.Parse("352", "640", "9");
        JsonObject graph = profile.PrepareGraph("synthetic-profile", "local-reference.png");
        JsonNode node = graph["prompt"]!["6"]!["inputs"]!;
        Assert.Equal(352, node["width"]!.GetValue<int>());
        Assert.Equal(640, node["height"]!.GetValue<int>());
        Assert.Equal(9, node["length"]!.GetValue<int>());
        byte[] graphBytes = JsonSerializer.SerializeToUtf8Bytes(graph);
        byte[] imageBytes = { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0, 0, 0, 0, 1 };
        using var image = new MemoryStream(imageBytes);
        string receipt = profile.MakeReceipt(image, ".png", graphBytes);
        using var parsed = JsonDocument.Parse(receipt);
        JsonElement row = parsed.RootElement;
        Assert.Equal("NOT RUN", row.GetProperty("nativeExecution").GetString());
        Assert.Equal("NOT RUN", row.GetProperty("modelAssetVerification").GetString());
        Assert.Equal(352, row.GetProperty("width").GetInt32());
        Assert.Equal(640, row.GetProperty("height").GetInt32());
        Assert.Equal(9, row.GetProperty("frames").GetInt32());
        Assert.Equal(16, row.GetProperty("fps").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(imageBytes)),
            row.GetProperty("image").GetProperty("sha256").GetString());
        Assert.Equal(graphBytes.Length, row.GetProperty("graph").GetProperty("sizeBytes").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(graphBytes)),
            row.GetProperty("graph").GetProperty("sha256").GetString());
        Assert.DoesNotContain("local-reference", receipt);
    }

    [Theory]
    [InlineData(" 352", "640", "9")]
    [InlineData("+352", "640", "9")]
    [InlineData("035", "640", "9")]
    [InlineData("٣٥٢", "640", "9")]
    [InlineData("352", "641", "9")]
    [InlineData("368", "640", "9")]
    [InlineData("352", "640", "21")]
    [InlineData("352", "640", "8")]
    public void Explicit_profile_refuses_inexact_values_and_does_not_expand_validation_caps(
        string width, string height, string frames) =>
        Assert.Throws<InvalidDataException>(() =>
            Wan14BImageValidationGraph.ValidationProfile.Parse(width, height, frames).PrepareGraph("case", "seed.png"));

    [Theory]
    [InlineData("exact")]
    [InlineData("changed image")]
    [InlineData("changed graph and matching recomputed receipt")]
    [InlineData("changed profile")]
    [InlineData("changed identifier")]
    [InlineData("duplicate receipt field")]
    [InlineData("asset claim")]
    [InlineData("receipt too large")]
    public void Verify_profile_requires_canonical_graph_and_the_exact_saved_input_receipt(string change)
    {
        var profile = Wan14BImageValidationGraph.ValidationProfile.Parse("352", "640", "9");
        const string id = "exact-profile", imageName = "seed.png";
        byte[] image = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0, 0, 0, 0, 1];
        var graphNode = profile.PrepareGraph(id, imageName);
        if (change == "changed graph and matching recomputed receipt")
            graphNode["prompt"]!["6"]!["inputs"]!["width"] = 640;
        byte[] graph = JsonSerializer.SerializeToUtf8Bytes(graphNode, new JsonSerializerOptions { WriteIndented = true });
        using var original = new MemoryStream(image, writable: false);
        string receipt = profile.MakeReceipt(original, ".png", graph);
        if (change == "duplicate receipt field")
            receipt = receipt.Insert(1, "\"schemaVersion\":1,");
        if (change == "asset claim")
            receipt = receipt.Replace("\"modelAssetVerification\":\"NOT RUN\"", "\"modelAssetVerification\":\"PASS\"");
        if (change == "receipt too large")
            receipt += new string(' ', 4096);
        if (change == "changed image") image[^1] ^= 1;
        if (change == "changed profile") profile = profile with { Frames = 17 };

        using var imageRead = new MemoryStream(image, writable: false);
        using var graphRead = new MemoryStream(graph, writable: false);
        using var receiptRead = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(receipt), writable: false);
        void Verify() => profile.VerifyReceipt(change == "changed identifier" ? "other-profile" : id,
            imageName, imageRead, graphRead, receiptRead);
        if (change == "exact") Verify();
        else Assert.Throws<InvalidDataException>(Verify);
    }

    [Fact]
    public void New_profile_records_the_ordered_publisher_commitment_without_asset_or_render_pass()
    {
        var profile = new Wan14BImageValidationGraph.ValidationProfile(640, 352, 17);
        byte[] image = CreateReference();
        byte[] graph = EncodeProfile(profile);
        using var prepared = JsonDocument.Parse(profile.MakeReceipt(new MemoryStream(image), ".png", graph));
        var row = prepared.RootElement;
        Assert.Equal(2, row.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(Wan14BImageValidationGraph.Publisher, row.GetProperty("publisher").GetString());
        Assert.Equal(Wan14BImageValidationGraph.Revision, row.GetProperty("publisherRevision").GetString());
        Assert.Equal("NOT RUN", row.GetProperty("modelAssetVerification").GetString());
        Assert.Equal("NOT RUN", row.GetProperty("nativeExecution").GetString());
        var pins = row.GetProperty("expectedAssets").EnumerateArray().ToArray();
        Assert.Equal(35_579_207_879L, pins.Sum(pin => pin.GetProperty("bytes").GetInt64()));
        Assert.Equal(Wan14BImageValidationGraph.ExpectedAssets.Select(asset => (asset.Folder, asset.File, asset.Bytes, asset.Sha256)),
            pins.Select(pin => (pin.GetProperty("folder").GetString(), pin.GetProperty("file").GetString(),
                pin.GetProperty("bytes").GetInt64(), pin.GetProperty("sha256").GetString())));
    }

    [Theory]
    [InlineData("exact", 4)]
    [InlineData("first pin missing", 1)]
    [InlineData("legacy", 0)]
    [InlineData("publisher revision changed", 0)]
    [InlineData("asset digest changed", 0)]
    [InlineData("asset removed", 0)]
    [InlineData("asset order changed", 0)]
    [InlineData("audio receipt", 0)]
    [InlineData("image changed", 0)]
    [InlineData("graph changed", 0)]
    [InlineData("receipt claims assets already verified", 0)]
    public void Package_check_requires_exact_v2_media_and_pins_before_it_opens_any_asset(string change, int expectedOpens)
    {
        var profile = new Wan14BImageValidationGraph.ValidationProfile(640, 352, 17);
        byte[] image = CreateReference();
        byte[] graph = EncodeProfile(profile);
        var receipt = JsonNode.Parse(profile.MakeReceipt(new MemoryStream(image), ".png", graph))!.AsObject();
        switch (change)
        {
            case "legacy":
                receipt["schemaVersion"] = 1;
                receipt.Remove("publisher");
                receipt.Remove("publisherRevision");
                receipt.Remove("expectedAssets");
                // Legacy still provides exact graph/input-only review.
                profile.VerifyReceipt("exact-i2v", "seed.png", new MemoryStream(image), new MemoryStream(graph), EncodeReceipt(receipt));
                break;
            case "publisher revision changed": receipt["publisherRevision"] = new string('0', 40); break;
            case "asset digest changed": receipt["expectedAssets"]![1]!["sha256"] = new string('0', 64); break;
            case "asset removed": receipt["expectedAssets"]!.AsArray().RemoveAt(1); break;
            case "asset order changed":
                var pins = receipt["expectedAssets"]!.AsArray();
                var first = pins[0]!.DeepClone();
                pins.RemoveAt(0);
                pins.Add(first);
                break;
            case "audio receipt":
                // This Boolean/digest shape cannot promote a different workflow.
                receipt["scope"] = "Isolated sound-to-video staged package byte recheck";
                receipt["speechWav"] = receipt["image"]!.DeepClone();
                break;
            case "image changed": image[^1] ^= 1; break;
            case "graph changed": graph[^1] ^= 1; break;
            case "receipt claims assets already verified": receipt["modelAssetVerification"] = "VERIFIED"; break;
        }

        int opened = 0;
        var held = new List<DeclaredLengthStream>();
        var error = Record.Exception(() => profile.VerifyStagedPackage("exact-i2v", "seed.png",
            new MemoryStream(image), new MemoryStream(graph), EncodeReceipt(receipt), pin =>
            {
                Assert.Equal(Wan14BImageValidationGraph.ExpectedAssets[opened++], pin);
                if (change == "first pin missing" || held.Count == 3) throw new FileNotFoundException();
                var synthetic = new DeclaredLengthStream(pin.Bytes);
                held.Add(synthetic);
                return synthetic;
            }));
        Assert.True(error is IOException or InvalidDataException);
        Assert.Equal(expectedOpens, opened);
        Assert.All(held, stream => Assert.False(stream.CanRead));
    }

    private sealed class DeclaredLengthStream(long declared) : MemoryStream
    {
        public override long Length => declared;
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidOperationException("The missing held member must be noticed before large reads.");
    }

    private static byte[] CreateReference() => [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0, 0, 0, 0, 1];
    private static byte[] EncodeProfile(Wan14BImageValidationGraph.ValidationProfile profile) =>
        JsonSerializer.SerializeToUtf8Bytes(profile.PrepareGraph("exact-i2v", "seed.png"), new JsonSerializerOptions { WriteIndented = true });
    private static MemoryStream EncodeReceipt(JsonNode receipt) =>
        new(JsonSerializer.SerializeToUtf8Bytes(receipt));

    [Fact]
    public void Explicit_profile_refuses_mismatched_magic_without_a_receipt()
    {
        var profile = Wan14BImageValidationGraph.ValidationProfile.Parse("352", "640", "9");
        byte[] graph = JsonSerializer.SerializeToUtf8Bytes(profile.PrepareGraph("case", "seed.png"));
        using var image = new MemoryStream(new byte[16]);
        Assert.Throws<InvalidDataException>(() => profile.MakeReceipt(image, ".png", graph));
    }
}
