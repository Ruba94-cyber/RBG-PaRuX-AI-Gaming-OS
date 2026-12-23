using System.Buffers.Binary;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaInpaintInputAdmissionTests
{
    [Fact]
    public void Lower_resolution_matching_mask_and_exact_source_are_preserved()
    {
        byte[] source = PngHeader(1024, 512);
        byte[] mask = PngHeader(64, 32);
        var pair = Prepare(source, mask);
        Assert.Equal(source, pair.Source);
        Assert.Equal(mask, pair.Mask);
    }

    [Theory]
    [InlineData(32, 32, "proportions")]
    [InlineData(4, 2, "each side")]
    public void Wrong_mask_geometry_is_refused_before_any_worker_or_runtime(int width, int height, string reason)
    {
        var failure = Assert.Throws<InvalidDataException>(() =>
            Prepare(PngHeader(128, 64), PngHeader(width, height)));
        Assert.Contains(reason, failure.Message);
    }

    [Theory]
    [InlineData("invalid-source")]
    [InlineData("invalid-mask")]
    [InlineData("wrong-mask-type")]
    [InlineData("oversized-encoded-source")]
    [InlineData("oversized-decoded-source")]
    public void Invalid_payloads_do_not_produce_an_admission(string defect)
    {
        string source = Convert.ToBase64String(PngHeader(128, 64));
        string mask = Convert.ToBase64String(PngHeader(64, 32));
        int max = 1024;
        switch (defect)
        {
            case "invalid-source": source = "!!!!"; break;
            case "invalid-mask": mask = "!!!!"; break;
            case "wrong-mask-type": mask = "AQID"; break;
            case "oversized-encoded-source": max = 1; break;
            case "oversized-decoded-source": max = 32; break;
        }
        Assert.Throws<InvalidDataException>(() =>
            MediaInpaintMask.PreparedInput.FromRequest(source, mask, CancellationToken.None, max));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_same_shape_replacement_cannot_inherit_the_queued_input_receipt(bool changeSource)
    {
        byte[] source = PngHeader(128, 64);
        byte[] mask = PngHeader(64, 32);
        var admission = new MediaInpaintMask.Admission(Prepare(source, mask));
        admission.RequireMatch(Prepare(source, mask));
        byte[] revised = changeSource ? source : mask;
        revised[^1] ^= 1; // same dimensions and length in the checked header
        var replacement = Prepare(source, mask);
        Assert.Throws<InvalidDataException>(() => admission.RequireMatch(replacement));
    }

    [Fact]
    public void Cancellation_retires_an_inpaint_input_before_decoding()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            MediaInpaintMask.PreparedInput.FromRequest("!!!!", "!!!!", cancellation.Token));
    }

    [Fact]
    public void Invalid_mask_cannot_reach_the_scheduler_and_validated_bytes_are_uploaded_without_redecoding()
    {
        string generation = Read("MediaGenerationService.cs");
        int decode = generation.IndexOf("MediaInpaintMask.PreparedInput.FromRequest(", StringComparison.Ordinal);
        int retained = generation.IndexOf("inpaintReference.RequireMatch(inpaint!);", StringComparison.Ordinal);
        int acquire = generation.IndexOf(".AcquireAsync(\"media:\" + type, ct)", StringComparison.Ordinal);
        int runtime = generation.IndexOf("_runtime.PrepareForExclusiveMediaAsync(ct)", StringComparison.Ordinal);
        int dispatch = generation.IndexOf("\"inpaint\" => await _comfy.RunInpaintAsync(request.Prompt.Trim(), seed, inpaint!", StringComparison.Ordinal);
        Assert.True(decode >= 0 && retained > decode && acquire > retained && runtime > acquire && dispatch > runtime);
        string queue = Read("MediaJobService.cs");
        Assert.Contains("new(MediaInpaintMask.PreparedInput.FromRequest(request.SourceImageBase64, request.MaskImageBase64,", queue);
        Assert.Contains("RunAsync(entry, request, videoReference, inpaintReference, standardDesktopTextVideo)", queue);
        // The job token stays in force: since e8df7c681 it is linked with the Gaming epoch captured at queue time.
        Assert.Contains("CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token, epoch)", queue);
        Assert.Contains("runCt, videoReference,\n                    inpaintReference, standardDesktopTextVideo, queuedGamingEpoch: epoch)", queue);
        string runner = Read("ComfyWorkflowRunner.cs");
        int known = runner.IndexOf("byte[] sourceImage, string sourceFileName,\n        string maskBase64", StringComparison.Ordinal);
        int shaped = runner.IndexOf("internal async Task<MediaResult> RunInpaintAsync(", known, StringComparison.Ordinal);
        int next = runner.IndexOf("public async Task<MediaResult> RunImg2ImgAsync(", shaped, StringComparison.Ordinal);
        Assert.Contains("MediaInpaintMask.PreparedInput.FromSource(sourceImage, maskBase64, ct)", runner[known..shaped]);
        Assert.Contains("UploadImageAsync(input.Source, sourceFileName, ct)", runner[shaped..next]);
        Assert.Contains("UploadImageAsync(input.Mask, \"inpaint_mask.png\", ct)", runner[shaped..next]);
        Assert.DoesNotContain("Convert.FromBase64String", runner[shaped..next]);
    }

    private static MediaInpaintMask.PreparedInput Prepare(byte[] source, byte[] mask) =>
        MediaInpaintMask.PreparedInput.FromRequest(Convert.ToBase64String(source), Convert.ToBase64String(mask), CancellationToken.None);

    private static byte[] PngHeader(int width, int height)
    {
        var bytes = new byte[33];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 13);
        "IHDR"u8.CopyTo(bytes.AsSpan(12));
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        bytes[24] = 8;
        bytes[25] = 6;
        return bytes;
    }

    private static string Read(string name)
    {
        string relative = Path.Combine("src", "PaRuX.Server", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
