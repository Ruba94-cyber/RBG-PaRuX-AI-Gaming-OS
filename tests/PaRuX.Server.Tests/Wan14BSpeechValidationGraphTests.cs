using System.Buffers.Binary;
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
