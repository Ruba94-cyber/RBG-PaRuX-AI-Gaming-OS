using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class Wan14BSpeechValidationGraphTests
{
    [Fact]
    public void The_same_audio_is_used_for_motion_conditioning_and_final_mux()
    {
        JsonObject nodes = Wan14BSpeechValidationGraph.Prepare("synthetic-v1", "reference.png", "sample.wav",
            "A fictional illustrated presenter speaking.", 17)["prompt"]!.AsObject();
        Assert.Equal(16, nodes.Count);
        Assert.Equal("WanSoundImageToVideo", nodes["10"]!["class_type"]!.GetValue<string>());
        Assert.Equal("640", nodes["10"]!["inputs"]!["width"]!.ToJsonString());
        Assert.Equal("352", nodes["10"]!["inputs"]!["height"]!.ToJsonString());
        Assert.Equal("17", nodes["10"]!["inputs"]!["length"]!.ToJsonString());
        Assert.Equal("16", nodes["14"]!["inputs"]!["length"]!.ToJsonString());
        Assert.Equal(16.0, nodes["15"]!["inputs"]!["fps"]!.GetValue<double>());
        Assert.Equal("sample.wav", nodes["7"]!["inputs"]!["audio"]!.GetValue<string>());
        Assert.Equal("reference.png", nodes["6"]!["inputs"]!["image"]!.GetValue<string>());
        Assert.Equal("wav2vec2_large_english_fp16.safetensors",
            nodes["8"]!["inputs"]!["audio_encoder_name"]!.GetValue<string>());
        Assert.Equal("""["7",0]""", nodes["9"]!["inputs"]!["audio"]!.ToJsonString());
        Assert.Equal("""["8",0]""", nodes["9"]!["inputs"]!["audio_encoder"]!.ToJsonString());
        Assert.Equal("""["9",0]""", nodes["10"]!["inputs"]!["audio_encoder_output"]!.ToJsonString());
        Assert.Equal("""["6",0]""", nodes["10"]!["inputs"]!["ref_image"]!.ToJsonString());
        Assert.Equal("""["10",2]""", nodes["12"]!["inputs"]!["latent_image"]!.ToJsonString());
        Assert.Equal("""["7",0]""", nodes["15"]!["inputs"]!["audio"]!.ToJsonString());
        Assert.DoesNotContain("http", nodes.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../bad", "reference.png", "sample.wav", 0)]
    [InlineData("synthetic", "../reference.png", "sample.wav", 0)]
    [InlineData("synthetic", "reference.png", "outside/sample.wav", 0)]
    [InlineData("synthetic", "reference.png", "sample.mp3", 0)]
    [InlineData("synthetic", "reference.png", "sample.inline.wav", 0)]
    [InlineData("synthetic", "reference.png", "sample.wav", -1)]
    public void Ambiguous_locations_or_parameters_cannot_be_put_into_the_graph(string id, string image, string audio, long seed)
    {
        Assert.Throws<InvalidDataException>(() =>
            Wan14BSpeechValidationGraph.Prepare(id, image, audio, "Synthetic request", seed));
    }

    [Fact]
    public void Four_assets_bind_the_reviewed_publisher_layout_including_the_audio_encoder()
    {
        var assets = Wan14BSpeechValidationGraph.ExpectedAssets;
        Assert.Equal("Comfy-Org/Wan-2.2", Wan14BSpeechValidationGraph.Publisher);
        Assert.Matches("^[a-f0-9]{40}$", Wan14BSpeechValidationGraph.Revision);
        Assert.Equal(4, assets.Select(a => a.Folder).Distinct(StringComparer.Ordinal).Count());
        Assert.All(assets, a => Assert.Matches("^[a-f0-9]{64}$", a.Sha256));
        Assert.Equal(24_015_552_011L, assets.Sum(a => a.Bytes));
        Assert.Equal(Wan14BSpeechValidationGraph.AudioEncoder,
            Assert.Single(assets, a => a.Folder == "audio_encoders").File);
    }

    [Fact]
    public void A_canonical_wav_is_admitted_without_a_decoder()
    {
        using var stream = new MemoryStream(OneSecondWav(), writable: false);
        Assert.True(Wan14BSpeechValidationGraph.IsCanonicalSpeechWav(stream));
        Assert.Equal(44, stream.Position);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(22)]
    [InlineData(24)]
    [InlineData(28)]
    [InlineData(32)]
    [InlineData(34)]
    [InlineData(36)]
    [InlineData(40)]
    public void Wrong_wav_layout_or_lengths_are_not_admitted(int changedByte)
    {
        byte[] bytes = OneSecondWav();
        bytes[changedByte] ^= 0x4;
        using var stream = new MemoryStream(bytes, writable: false);
        Assert.False(Wan14BSpeechValidationGraph.IsCanonicalSpeechWav(stream));
    }

    [Fact]
    public void Truncated_appended_or_already_positioned_wav_is_refused()
    {
        byte[] bytes = OneSecondWav();
        using var shortStream = new MemoryStream(bytes[..^1], writable: false);
        using var tailStream = new MemoryStream([.. bytes, 0x01], writable: false);
        using var positioned = new MemoryStream(bytes, writable: false) { Position = 1 };
        Assert.False(Wan14BSpeechValidationGraph.IsCanonicalSpeechWav(shortStream));
        Assert.False(Wan14BSpeechValidationGraph.IsCanonicalSpeechWav(tailStream));
        Assert.False(Wan14BSpeechValidationGraph.IsCanonicalSpeechWav(positioned));
    }

    [Fact]
    public void Input_receipt_binds_exact_graph_image_and_pcm_bytes_without_names_or_native_claims()
    {
        byte[] image = InertPngHeader();
        byte[] speech = OneSecondWav();
        speech[^1] = 0x11;
        byte[] graph = JsonSerializer.SerializeToUtf8Bytes(
            Wan14BSpeechValidationGraph.Prepare("synthetic-v1", "reference.png", "sample.wav", "Synthetic", 17),
            new JsonSerializerOptions { WriteIndented = true });
        using var visual = new MemoryStream(image, writable: false);
        using var audio = new MemoryStream(speech, writable: false);
        var inputs = Wan14BSpeechValidationGraph.ObserveInputs(visual, ".png", audio);

        string json = Wan14BSpeechValidationGraph.InputReceipt(inputs, graph);
        using var receipt = JsonDocument.Parse(json);
        Assert.Equal(1, receipt.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("NOT RUN", receipt.RootElement.GetProperty("nativeExecution").GetString());
        Assert.DoesNotContain("reference.png", json);
        Assert.DoesNotContain("sample.wav", json);
        AssertIdentity("image", image);
        AssertIdentity("speechWav", speech);
        AssertIdentity("graph", graph);

        void AssertIdentity(string field, byte[] bytes)
        {
            var identity = receipt.RootElement.GetProperty(field);
            Assert.Equal(bytes.Length, identity.GetProperty("sizeBytes").GetInt32());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), identity.GetProperty("sha256").GetString());
        }
    }

    [Fact]
    public void Same_size_input_changes_replace_only_the_changed_digest()
    {
        byte[] image = InertPngHeader();
        byte[] speech = OneSecondWav();
        var original = Observe(image, speech);
        image[^1] ^= 0x11;
        var changedImage = Observe(image, speech);
        Assert.Equal(original.Image.SizeBytes, changedImage.Image.SizeBytes);
        Assert.NotEqual(original.Image.Sha256, changedImage.Image.Sha256);
        Assert.Equal(original.Speech, changedImage.Speech);

        speech[^1] ^= 0x11;
        var changedSpeech = Observe(image, speech);
        Assert.Equal(changedImage.Image, changedSpeech.Image);
        Assert.Equal(original.Speech.SizeBytes, changedSpeech.Speech.SizeBytes);
        Assert.NotEqual(original.Speech.Sha256, changedSpeech.Speech.Sha256);
    }

    [Fact]
    public void Input_receipt_refuses_short_wrong_type_or_noncanonical_bytes()
    {
        byte[] speech = OneSecondWav();
        Assert.Throws<InvalidDataException>(() => Observe(InertPngHeader()[..15], speech));
        Assert.Throws<InvalidDataException>(() => Observe(new byte[16], speech));
        Assert.Throws<InvalidDataException>(() => Observe(InertPngHeader(), [.. speech, 0x55]));
        speech[20] = 2;
        Assert.Throws<InvalidDataException>(() => Observe(InertPngHeader(), speech));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("image")]
    [InlineData("audio")]
    [InlineData("graph")]
    [InlineData("graph with rewritten receipt")]
    [InlineData("wrong input names")]
    public void Recheck_accepts_only_the_same_media_and_exact_prepared_graph(string changed)
    {
        byte[] visual = InertPngHeader();
        byte[] speech = OneSecondWav();
        JsonObject graph = Wan14BSpeechValidationGraph.PrepareValidationRun("synthetic-v1", "reference.png", "sample.wav");
        byte[] files = JsonSerializer.SerializeToUtf8Bytes(graph, new JsonSerializerOptions { WriteIndented = true });
        var original = Observe(visual, speech);
        string reference = "reference.png";
        byte[] receipt = System.Text.Encoding.UTF8.GetBytes(Wan14BSpeechValidationGraph.InputReceipt(original, files));
        switch (changed)
        {
            case "image": visual[^1] ^= 0x11; break;
            case "audio": speech[^1] ^= 0x11; break;
            case "graph":
            case "graph with rewritten receipt":
                // Same length, still parseable, but not the exact generated graph.
                Assert.Equal((byte)'}', files[^1]);
                int at = Array.IndexOf(files, (byte)'S');
                Assert.True(at >= 0);
                files[at] = (byte)'s';
                if (changed == "graph with rewritten receipt")
                    receipt = System.Text.Encoding.UTF8.GetBytes(Wan14BSpeechValidationGraph.InputReceipt(original, files));
                break;
            case "wrong input names":
                reference = "different.png";
                break;
        }

        using var graphStream = new MemoryStream(files, writable: false);
        using var receiptStream = new MemoryStream(receipt, writable: false);
        void Recheck() => Wan14BSpeechValidationGraph.VerifyInputReceipt(
            Observe(visual, speech), "synthetic-v1", reference, "sample.wav", graphStream, receiptStream);

        if (changed == "none") Recheck();
        else Assert.Throws<InvalidDataException>(Recheck);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    [InlineData("extra")]
    [InlineData("wrong claim")]
    [InlineData("reformatted")]
    public void Recheck_requires_the_same_bounded_path_free_receipt_contract(string changed)
    {
        JsonObject graph = Wan14BSpeechValidationGraph.PrepareValidationRun("synthetic-v1", "reference.png", "sample.wav");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(graph, new JsonSerializerOptions { WriteIndented = true });
        var inputs = Observe(InertPngHeader(), OneSecondWav());
        string prior = Wan14BSpeechValidationGraph.InputReceipt(inputs, bytes);
        string receipt = changed switch
        {
            "duplicate" => prior.Replace("{\"schemaVersion\":1,", "{\"schemaVersion\":1,\"schemaVersion\":1,", StringComparison.Ordinal),
            "oversized" => prior + new string(' ', 4096),
            "extra" => prior[..^1] + ",\"extra\":\"ignored?\"}",
            "wrong claim" => prior.Replace("NOT RUN", "PASS", StringComparison.Ordinal),
            "reformatted" => JsonNode.Parse(prior)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
            _ => throw new InvalidOperationException()
        };
        using var graphStream = new MemoryStream(bytes, writable: false);
        using var receiptStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(receipt), writable: false);
        void Recheck() => Wan14BSpeechValidationGraph.VerifyInputReceipt(inputs, "synthetic-v1", "reference.png", "sample.wav", graphStream, receiptStream);

        if (changed == "reformatted") Recheck();
        else Assert.Throws<InvalidDataException>(Recheck);
    }

    private static Wan14BSpeechValidationGraph.ObservedInputs Observe(byte[] image, byte[] speech)
    {
        using var visual = new MemoryStream(image, writable: false);
        using var audio = new MemoryStream(speech, writable: false);
        return Wan14BSpeechValidationGraph.ObserveInputs(visual, ".png", audio);
    }

    private static byte[] InertPngHeader() => [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0, 0, 0, 0, 0];

    private static byte[] OneSecondWav()
    {
        var bytes = new byte[32_044];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 32_036);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), 16_000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 32_000);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), 32_000);
        return bytes;
    }
}
