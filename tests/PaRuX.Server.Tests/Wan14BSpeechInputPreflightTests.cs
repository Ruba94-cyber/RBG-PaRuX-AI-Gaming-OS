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
    [Theory]
    [InlineData("complete", true)]
    [InlineData("missing", false)]
    [InlineData("same-size-mutation", false)]
    [InlineData("wrong-length", false)]
    [InlineData("swapped-roles", false)]
    [InlineData("duplicate-stream", false)]
    [InlineData("budget", false)]
    public void Staged_roster_requires_each_held_publisher_file_before_reporting(string scenario, bool accept)
    {
        var root = Directory.CreateTempSubdirectory("px-speech-staged-roster-");
        var opened = new List<TrackedFile>();
        try
        {
            var pins = Enumerable.Range(0, 4).Select(index =>
            {
                string name = $"fixture-{index}.safetensors";
                byte[] bytes = [(byte)index, 0x11, 0x22, 0x33];
                File.WriteAllBytes(Path.Combine(root.FullName, name), bytes);
                return new Wan14BImageValidationGraph.Asset($"role-{index}", name, bytes.Length,
                    Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
            }).ToArray();
            if (scenario == "missing") File.Delete(Path.Combine(root.FullName, pins[2].File));
            if (scenario == "same-size-mutation") File.WriteAllBytes(Path.Combine(root.FullName, pins[2].File), [0x01, 0x99, 0x01, 0x99]);
            if (scenario == "wrong-length") File.WriteAllBytes(Path.Combine(root.FullName, pins[3].File), [0x11]);

            Stream Open(Wan14BImageValidationGraph.Asset pin)
            {
                int slot = Array.IndexOf(pins, pin);
                if (scenario == "duplicate-stream" && slot == 1) return opened[0];
                var file = new TrackedFile(Path.Combine(root.FullName, scenario == "swapped-roles" && slot == 1 ? pins[0].File : pin.File));
                opened.Add(file);
                return file;
            }

            int budgetChecks = 0, emitted = 0;
            bool Budget() => scenario != "budget" || ++budgetChecks < 6;
            string Verify() => Wan14BSpeechValidationGraph.VerifyAssetRoster(pins, Open, Budget, (count, bytes) =>
            {
                emitted++;
                Assert.Equal(4, count);
                Assert.Equal(16L, bytes);
                Assert.All(opened, file => Assert.False(file.Closed));
                Assert.Equal(new[]{4,4,4,4}, opened.Select(file => file.BytesRead));
                return "exact";
            });

            if (accept) Assert.Equal("exact", Verify());
            else
            {
                Exception? error = Record.Exception(() => Verify());
                Assert.True(error is IOException or InvalidDataException);
            }
            Assert.Equal(accept ? 1 : 0, emitted);
            Assert.All(opened, file => Assert.True(file.Closed));
        }
        finally {root.Delete(recursive: true);}
    }

    [Theory]
    [InlineData("input-only")]
    [InlineData("invalid-graph")]
    [InlineData("wrong-input")]
    [InlineData("absent-pinned-file")]
    public void The_package_command_requires_exact_preparation_before_opening_assets(string scenario)
    {
        byte[] image = Image();
        byte[] speech = Wav();
        var input = Observe(image, speech);
        byte[] graph = Graph();
        if (scenario == "invalid-graph") graph[^1] ^= 0x01;
        if (scenario == "wrong-input") speech[^1] ^= 0x01;
        string receipt = Wan14BSpeechValidationGraph.InputReceipt(input, Graph(), inputsOnly: scenario=="input-only");
        int opens = 0;
        var error = Record.Exception(() => Wan14BSpeechValidationGraph.VerifyStagedPackage(Observe(image, speech),
            "case1", "start.png", "take.wav", new MemoryStream(graph),
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(receipt)),
            pin => { opens++; Assert.Equal(Wan14BSpeechValidationGraph.ExpectedAssets[0], pin); throw new FileNotFoundException(); }));
        Assert.True(error is IOException or InvalidDataException);
        Assert.Equal(scenario=="absent-pinned-file" ? 1 : 0, opens);
    }

    private sealed class TrackedFile(string path) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
    {
        internal bool Closed { get; private set; }
        internal int BytesRead { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Closed = true;
            base.Dispose(disposing);
        }
    }
}
