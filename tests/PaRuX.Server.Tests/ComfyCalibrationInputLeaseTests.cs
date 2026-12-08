using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComfyCalibrationInputLeaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-comfy-receipt-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Receipt_covers_the_entire_checkpoint_and_companions_without_recording_paths()
    {
        var target = Fixture();
        byte[] source = new byte[(1 << 20) + 32];
        source[^1] = 45;
        File.WriteAllBytes(target.MainPath, source);
        ComfyCalibrationInputReceipt before;
        await using (var verified = await ComfyCalibrationInputLease.OpenAsync(target, default))
            before = verified.Receipt;
        Assert.Equal(new[] { "checkpoint", "text_encoder", "vae" }, before.Files.Select(f => f.Role));
        Assert.Equal(source.LongLength, before.Files[0].Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(source)), before.Files[0].Sha256);
        Assert.DoesNotContain(_root, JsonSerializer.Serialize(before), StringComparison.Ordinal);

        DateTime sameTime = File.GetLastWriteTimeUtc(target.MainPath);
        source[^1] = 46;
        File.WriteAllBytes(target.MainPath, source);
        File.SetLastWriteTimeUtc(target.MainPath, sameTime);
        await using var changed = await ComfyCalibrationInputLease.OpenAsync(target, default);
        Assert.NotEqual(before.Files[0].Sha256, changed.Receipt.Files[0].Sha256);
        Assert.Equal(before.Files[1], changed.Receipt.Files[1]);
        Assert.Equal(before.GraphSha256, changed.Receipt.GraphSha256);
    }

    [Fact]
    public async Task Budget_and_cancelled_requests_do_not_return_a_receipt()
    {
        var target = Fixture();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ComfyCalibrationInputLease.OpenAsync(target, default, maximumInputBytes: 4));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ComfyCalibrationInputLease.OpenAsync(target, cts.Token));
    }

    internal static ComfyCalibrationHarness.CalibrationWorkflowTarget FixtureAt(string root)
    {
        string main = Path.Combine(root, "checkpoint.safetensors");
        string encoder = Path.Combine(root, "encoder.safetensors");
        string vae = Path.Combine(root, "vae.safetensors");
        File.WriteAllBytes(main, [1, 2, 3]);
        File.WriteAllBytes(encoder, [4, 5]);
        File.WriteAllBytes(vae, [6]);
        return new("fixture", "fixture.json", "checkpoint.safetensors", main, "CheckpointLoaderSimple",
            "ckpt_name", "checkpoint.safetensors", "encoder.safetensors", encoder, "vae.safetensors", vae,
            JsonNode.Parse("""{"prompt":{"1":{"inputs":{"ckpt_name":"checkpoint.safetensors"}}}}""")!.AsObject());
    }

    private ComfyCalibrationHarness.CalibrationWorkflowTarget Fixture() => FixtureAt(_root);
}
