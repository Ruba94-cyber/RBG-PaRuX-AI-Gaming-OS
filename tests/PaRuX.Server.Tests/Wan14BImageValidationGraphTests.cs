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
    public void Explicit_profile_refuses_mismatched_magic_without_a_receipt()
    {
        var profile = Wan14BImageValidationGraph.ValidationProfile.Parse("352", "640", "9");
        byte[] graph = JsonSerializer.SerializeToUtf8Bytes(profile.PrepareGraph("case", "seed.png"));
        using var image = new MemoryStream(new byte[16]);
        Assert.Throws<InvalidDataException>(() => profile.MakeReceipt(image, ".png", graph));
    }
}
