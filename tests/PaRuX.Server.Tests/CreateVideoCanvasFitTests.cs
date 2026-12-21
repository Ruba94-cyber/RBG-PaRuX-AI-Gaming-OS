using System.Buffers.Binary;
using System.IO.Compression;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateVideoCanvasFitTests
{
    [Theory]
    [InlineData(256, 281, "png", true)]
    [InlineData(256, 256, "png", false)] // Crop would be required.
    [InlineData(256, 601, "png", false)] // Already within the requested aspect tolerance.
    [InlineData(256.5, 281, "png", false)]
    [InlineData(3840, 3840, "png", false)] // Outside the existing pixel budget.
    [InlineData(256, 281, "webp", false)]
    [InlineData(256, 281, "jpeg", false)]
    public void The_original_must_fit_an_explicit_supported_requested_canvas(double width, double height,
        string format, bool eligible)
    {
        var header = new VideoStartImageHeader.ImageInfo(115, 270, format, "." + format);
        var plan = CreateVideoCanvasFit.Plan(header, width, height);
        Assert.Equal(eligible, plan.HasValue);
        if (eligible) Assert.Equal(new ChatImageCanvasFit.Layout(256, 281, 70, 5), plan);
    }

    [Fact]
    public void Review_binds_visit_selection_model_dimensions_and_both_exact_PNG_encodings()
    {
        byte[] source = MakeSolidPng(115, 270, red: 80);
        byte[] fit = MakeSolidPng(256, 281, red: 70);
        var sourcePin = new VideoStartImageUpload.ReviewedBytes(source);
        var output = new CreateVideoCanvasFit.Prepared(10, 11, 12, 13, sourcePin, new(256, 281, 70, 5), fit);
        Assert.True(output.Owns(10, 11, 12, 13, sourcePin, 256, 281));
        Assert.False(output.Owns(14, 11, 12, 13, sourcePin, 256, 281));
        Assert.False(output.Owns(10, 14, 12, 13, sourcePin, 256, 281));
        Assert.False(output.Owns(10, 11, null, 13, sourcePin, 256, 281));
        Assert.False(output.Owns(10, 11, 14, 13, sourcePin, 256, 281));
        Assert.False(output.Owns(10, 11, 12, 14, sourcePin, 256, 281));
        Assert.False(output.Owns(10, 11, 12, 13, new(source), 256, 281));
        Assert.False(output.Owns(10, 11, 12, 13, sourcePin, 256, 282));
        byte[] upload = output.ForUpload(source);
        Assert.Equal(fit, upload);
        upload[42] ^= 1;
        Assert.Equal(fit, output.ForUpload(source));
        Assert.Throws<InvalidDataException>(() => output.ForUpload(MakeSolidPng(115, 270, red: 81)));
        fit[42] ^= 1;
        Assert.Throws<InvalidDataException>(() => output.ForUpload(source));
    }

    [Fact]
    public void Preview_is_cancel_first_and_only_the_existing_generate_path_can_take_the_derived_bytes()
    {
        string directory = "src/PaRuX.App/Views";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, directory))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, directory, "CreateWorkspaceView.cs"));
        Assert.Contains("panel.Children.Add(BuildPickedVideoCanvasActions());", view);
        string canvas = File.ReadAllText(Path.Combine(root.FullName, directory, "CreateWorkspaceView.VideoCanvas.cs"));
        Assert.Contains("DefaultButton = ContentDialogButton.Close", canvas);
        Assert.Contains("dialog.PrimaryButtonClick += (_, args) => args.Cancel = !Current();", canvas);
        CheckOrder(canvas, "await dialog.ShowAsync() != ContentDialogResult.Primary || !Current()",
            "await VideoStartImageUpload.ReadPickedFileAsync(path, CancellationToken.None);\n            if (!Current()) return;",
            "_preparedVideoCanvas = new(");
        Assert.DoesNotContain("GenerateMediaAsync(", canvas);
        Assert.DoesNotContain("SaveMediaAssetAsync(", canvas);
        Assert.DoesNotContain("FileMode.Create", canvas);
        CheckOrder(view, "var videoCanvas = type == \"video\" ? _preparedVideoCanvas : null;",
            "if (!OwnsCanvas())", "continueVideo = OwnsVideo;", "pickedReview?.Matches(reviewedVideoReference)",
            "videoCanvas.ForUpload(reviewedVideoReference)", "continueVideo?.Invoke() != true",
            "Convert.ToBase64String(reviewedVideoReference)", "await RunWithCompanionConsentAsync");
    }

    private static void CheckOrder(string s, params string[] values)
    {
        int position = 0;
        foreach (var value in values)
        {
            int occurrence = s.IndexOf(value, position, StringComparison.Ordinal);
            Assert.True(occurrence >= position, value);
            position = occurrence + value.Length;
        }
    }

    private static byte[] MakeSolidPng(int width, int height, byte red)
    {
        using var buffer = new MemoryStream();
        buffer.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8; header[9] = 6;
        Chunk("IHDR"u8, header);
        using var compressed = new MemoryStream();
        var row = new byte[width * 4 + 1];
        for (int i = 1; i < row.Length; i += 4) { row[i] = red; row[i + 3] = 127; }
        using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, true))
            for (int y = 0; y < height; y++) z.Write(row);
        Chunk("IDAT"u8, compressed.ToArray()); Chunk("IEND"u8, []);
        return buffer.ToArray();

        void Chunk(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> bytes)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            buffer.Write(length); buffer.Write(tag); buffer.Write(bytes);
            uint crc = ~0u;
            foreach (byte value in tag) crc = UpdateCrc(crc, value);
            foreach (byte value in bytes) crc = UpdateCrc(crc, value);
            BinaryPrimitives.WriteUInt32BigEndian(length, ~crc);
            buffer.Write(length);
        }

        static uint UpdateCrc(uint crc, byte value)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
            return crc;
        }
    }
}
