using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageDownsizeTests
{
    [Theory]
    [InlineData(7, 3, "4", 4, 2)]
    [InlineData(3, 7, "4", 2, 4)]
    [InlineData(1, 80, "20", 1, 20)]
    [InlineData(4, 3, "2", 2, 2)]
    public void Keeps_direction_and_rounds_the_other_edge_to_the_nearest_pixel(
        int width, int height, string longest, int expectedWidth, int expectedHeight) =>
        Assert.Equal(new ChatImageDownsize.Layout(expectedWidth, expectedHeight), ChatImageDownsize.Plan(width, height, longest));

    [Theory]
    [InlineData("0")]
    [InlineData("4")]
    [InlineData("5")]
    [InlineData("-1")]
    [InlineData("2.0")]
    [InlineData("２")]
    [InlineData("1000000000000")]
    public void Refuses_an_invalid_or_non_reducing_size(string longest) =>
        Assert.Null(ChatImageDownsize.Plan(4, 3, longest));

    [Fact]
    public void Area_weights_respect_alpha_and_do_not_inherit_hidden_source_colors()
    {
        byte[] source = [0, 0, 255, 255, 0, 0, 255, 255, 255, 0, 0, 128, 0, 255, 0, 0];
        byte[] original = source.ToArray();
        var plan = ChatImageDownsize.Plan(2, 2, "1")!.Value;
        byte[] copy = ChatImageDownsize.CopyBgra(source, 2, 2, plan, default);
        Assert.Equal(new byte[] { 124, 0, 231, 160 }, copy);
        Assert.Equal(original, source);
        var preview = ChatImageDownsize.Preview(copy, plan, default);
        Assert.Equal(new byte[] { 78, 0, 145, 160 }, preview.Pixels);
        Assert.Equal(new byte[] { 124, 0, 231, 160 }, copy);

        byte[] transparent = [250, 10, 80, 0, 0, 200, 40, 0, 9, 7, 3, 0, 2, 51, 74, 0];
        Assert.Equal(new byte[4], ChatImageDownsize.CopyBgra(transparent, 2, 2, plan, default));
    }

    [Fact]
    public void Fractional_source_footprints_are_averaged_instead_of_using_nearest_neighbor()
    {
        byte[] row = [0, 0, 0, 255, 90, 90, 90, 255, 240, 240, 240, 255];
        byte[] source = [.. row, .. row];
        var plan = ChatImageDownsize.Plan(3, 2, "2")!.Value;
        Assert.Equal(new byte[] { 52, 52, 52, 255, 206, 206, 206, 255 },
            ChatImageDownsize.CopyBgra(source, 3, 2, plan, default));
    }

    [Fact]
    public void Equal_opaque_black_and_white_average_to_srgb_188_without_changing_the_source()
    {
        byte[] source = [0, 0, 0, 255, 255, 255, 255, 255];
        byte[] original = source.ToArray();
        var plan = ChatImageDownsize.Plan(2, 1, "1")!.Value;
        Assert.Equal(new byte[] { 188, 188, 188, 255 }, ChatImageDownsize.CopyBgra(source, 2, 1, plan, default));
        Assert.Equal(original, source);
    }

    [Fact]
    public void Every_flat_color_byte_round_trips_even_when_alpha_varies_and_hidden_pixels_differ()
    {
        var plan = ChatImageDownsize.Plan(3, 1, "1")!.Value;
        for (int code = 0; code <= byte.MaxValue; code++)
        {
            byte blue = (byte)code, green = (byte)(255 - code), red = (byte)((code + 91) % 256);
            byte[] source = [blue, green, red, 16, blue, green, red, 207, 255, 0, 255, 0];
            Assert.Equal(new byte[] { blue, green, red, 74 }, ChatImageDownsize.CopyBgra(source, 3, 1, plan, default));
        }
    }

    [Fact]
    public void Refuses_stale_dimensions_bad_pixels_oversized_images_and_cancellation()
    {
        var plan = ChatImageDownsize.Plan(4, 3, "2")!.Value;
        Assert.Throws<InvalidDataException>(() => ChatImageDownsize.CopyBgra(new byte[47], 4, 3, plan, default));
        Assert.Throws<InvalidDataException>(() => ChatImageDownsize.CopyBgra(new byte[48], 4, 3, new(2, 1), default));
        Assert.Null(ChatImageDownsize.Plan(8192, 8192, "20"));
        Assert.Throws<OperationCanceledException>(() => ChatImageDownsize.CopyBgra(new byte[48], 4, 3, plan, new(true)));
    }

    [Fact]
    public void Resize_copy_holds_the_same_chat_source_and_checks_the_exact_reviewed_png()
    {
        const string path = "src/PaRuX.App/Views/ChatView.ImageDownsize.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, path));
        Assert.Contains("FileMode.Open, FileAccess.Read, FileShare.Read", view);
        Assert.Contains("new ImageTransformScope(this, root, session, owner, source, selectedPath)", view);
        Assert.Contains("revision != inputRevision", view);
        Assert.Contains("pendingPreview?.Cancel()", view);
        Assert.Contains("decision != ContentDialogResult.Primary", view);
        Assert.Contains("savedPixels.AsSpan().SequenceEqual(chosen.Pixels)", view);
        Assert.Contains("session.SaveResizedImageCopyAsync(owner, source, selectedPath", view);
        Assert.DoesNotContain("File.Write", view);
    }
}
