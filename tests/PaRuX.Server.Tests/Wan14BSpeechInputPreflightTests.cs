using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class Wan14BSpeechInputPreflightTests
{
    private static byte[] Image() => [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4, 5, 6, 7, 8];

    private static byte[] Wav()
    {
        const int audioBytes = Wan14BSpeechValidationGraph.AudioBytes;
        byte[] wav = new byte[44 + audioBytes];
        "RIFF"u8.CopyTo(wav);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), audioBytes + 36);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), Wan14BSpeechValidationGraph.AudioRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), audioBytes);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), audioBytes);
        return wav;
    }

    private static Wan14BSpeechValidationGraph.ObservedInputs Observe(byte[] image, byte[] wav) =>
        Wan14BSpeechValidationGraph.ObserveInputs(new MemoryStream(image), ".png", new MemoryStream(wav));

    private static byte[] Graph(string image = "start.png", string audio = "take.wav") =>
        JsonSerializer.SerializeToUtf8Bytes(Wan14BSpeechValidationGraph.PrepareValidationRun("case1", image, audio),
            new JsonSerializerOptions { WriteIndented = true });

    private static void Verify(Wan14BSpeechValidationGraph.ObservedInputs input, byte[] graph, string receipt,
        bool inputsOnly, string image = "start.png", string audio = "take.wav") =>
        Wan14BSpeechValidationGraph.VerifyInputReceipt(input, "case1", image, audio,
            new MemoryStream(graph), new MemoryStream(Encoding.UTF8.GetBytes(receipt)), inputsOnly);

    [Fact]
    public void Input_only_report_binds_both_exact_inputs_but_cannot_certify_asset_verification()
    {
        var approved = Observe(Image(), Wav());
        var graph = Graph();
        string report = Wan14BSpeechValidationGraph.InputReceipt(approved, graph, inputsOnly: true);
        var body = JsonDocument.Parse(report).RootElement;
        Assert.Equal("Isolated sound-to-video input-only preflight", body.GetProperty("scope").GetString());
        Assert.Equal("NOT RUN", body.GetProperty("modelAssetVerification").GetString());
        Assert.Equal("NOT RUN", body.GetProperty("nativeExecution").GetString());
        Assert.Equal(approved.Image.Sha256, body.GetProperty("image").GetProperty("sha256").GetString());
        Assert.Equal(approved.Speech.Sha256, body.GetProperty("speechWav").GetProperty("sha256").GetString());
        Verify(approved, graph, report, inputsOnly: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Input_only_and_original_receipt_cannot_be_used_interchangeably(bool initialMode)
    {
        var approved = Observe(Image(), Wav());
        var graph = Graph();
        string report = Wan14BSpeechValidationGraph.InputReceipt(approved, graph, inputsOnly: initialMode);
        Verify(approved, graph, report, inputsOnly: initialMode);
        Assert.Throws<InvalidDataException>(() => Verify(approved, graph, report, inputsOnly: !initialMode));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replacing_either_approved_input_with_new_same_length_bytes_refuses_review(bool replaceImage)
    {
        var image = Image();
        var wav = Wav();
        var graph = Graph();
        string report = Wan14BSpeechValidationGraph.InputReceipt(Observe(image, wav), graph, inputsOnly: true);
        (replaceImage ? image : wav)[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => Verify(Observe(image, wav), graph, report, inputsOnly: true));
    }

    [Theory]
    [InlineData("different.png", "take.wav")]
    [InlineData("start.png", "different.wav")]
    public void A_graph_for_different_input_names_cannot_supply_the_approved_pair(string image, string audio)
    {
        var approved = Observe(Image(), Wav());
        var graph = Graph();
        string report = Wan14BSpeechValidationGraph.InputReceipt(approved, graph, inputsOnly: true);
        Assert.Throws<InvalidDataException>(() => Verify(approved, graph, report, true, image, audio));
        Assert.Throws<InvalidDataException>(() => Verify(approved, Graph(image, audio), report, true, image, audio));
    }
}
