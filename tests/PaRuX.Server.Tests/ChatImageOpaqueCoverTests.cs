using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageOpaqueCoverTests
{
    [Fact]
    public void Cover_overwrites_all_color_and_alpha_in_the_exact_half_open_rectangle()
    {
        const int width = 5, height = 4;
        byte[] source = Enumerable.Range(0, width * height * 4).Select(x => (byte)(x + 1)).ToArray();
        byte[] original = source.ToArray();
        var area = new ChatImageCropBounds(1, 1, 3, 2);
        byte[] copy = ChatImageOpaqueCover.CopyCoveredBgra(source, width, height, area);
        Assert.NotSame(copy, source);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = 4 * (y * width + x);
                if (x is >= 1 and < 4 && y is >= 1 and < 3)
                    Assert.Equal(new byte[] { 0, 0, 0, 255 }, copy.AsSpan(i, 4).ToArray());
                else
                    Assert.Equal(original.AsSpan(i, 4).ToArray(), copy.AsSpan(i, 4).ToArray());
            }
        Assert.Equal(original, source);
        Assert.True(ChatImageOpaqueCover.HasExactOpaqueCover(copy, width, height, area));
    }

    [Fact]
    public void Cover_removes_decodable_pixels_even_when_the_original_has_transparent_color()
    {
        byte[] input = [1, 200, 255, 0, 0, 0, 0, 0];
        var whole = new ChatImageCropBounds(0, 0, 2, 1);
        byte[] saved = ChatImageOpaqueCover.CopyCoveredBgra(input, 2, 1, whole);
        Assert.Equal(new byte[] { 0, 0, 0, 255, 0, 0, 0, 255 }, saved);
        Assert.Equal(new byte[] { 1, 200, 255, 0, 0, 0, 0, 0 }, input);
        Assert.True(ChatImageOpaqueCover.HasExactOpaqueCover(saved, 2, 1, whole));
        Assert.False(ChatImageOpaqueCover.HasExactOpaqueCover(input, 2, 1, whole));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 254)]
    public void Color_residue_or_nonopaque_alpha_cannot_pass_the_output_check(int channel, int value)
    {
        var whole = new ChatImageCropBounds(0, 0, 2, 1);
        byte[] covered = [0, 0, 0, 255, 0, 0, 0, 255];
        covered[4 + channel] = (byte)value;
        Assert.False(ChatImageOpaqueCover.HasExactOpaqueCover(covered, 2, 1, whole));
    }

    [Fact]
    public void Covers_and_verification_refuse_bad_bounds_buffers_and_precancellation()
    {
        byte[] source = new byte[12];
        Assert.True(ChatImageOpaqueCover.SupportsSize(3840, 2160));
        Assert.False(ChatImageOpaqueCover.SupportsSize(4000, 3000));
        Assert.Throws<ArgumentException>(() => ChatImageOpaqueCover.CopyCoveredBgra(
            source, 3, 1, new ChatImageCropBounds(2, 0, 2, 1)));
        Assert.False(ChatImageOpaqueCover.HasExactOpaqueCover(source, 2, 2, new ChatImageCropBounds(0, 0, 2, 2)));
        var ct = new CancellationToken(canceled: true);
        Assert.Throws<OperationCanceledException>(() => ChatImageOpaqueCover.CopyCoveredBgra(
            source, 3, 1, new ChatImageCropBounds(0, 0, 3, 1), ct));
        Assert.Throws<OperationCanceledException>(() => ChatImageOpaqueCover.HasExactOpaqueCover(
            source, 3, 1, new ChatImageCropBounds(0, 0, 3, 1), ct));
    }
    [Fact]
    public void Desktop_cover_owns_original_selection_and_readback_before_publishing_without_an_ai_branch()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln")))
            root = root.Parent;
        Assert.NotNull(root);
        var app = Path.Combine(root.FullName, "src", "PaRuX.App");
        string view = File.ReadAllText(Path.Combine(app, "Views", "ChatView.ImageCrop.cs"));
        int scope = view.IndexOf("new ImageTransformScope(this, root, session, owner, source, selectedPath)", StringComparison.Ordinal);
        int read = view.IndexOf("BitmapDecoder.CreateAsync(stream)", StringComparison.Ordinal);
        Assert.True(scope >= 0 && read > scope);
        Assert.Contains("dialog.IsSecondaryButtonEnabled = !opaqueCover", view);
        int cover = view.IndexOf("await SaveCoveredCopyAsync(scope, session, owner", StringComparison.Ordinal);
        int oldAi = view.IndexOf("await EditChatImageRegionAsync", StringComparison.Ordinal);
        Assert.True(cover >= 0 && oldAi > cover && view[cover..oldAi].Contains("return;", StringComparison.Ordinal));
        int verify = view.IndexOf("HasExactOpaqueCover(decoded, width, height, area, ct)", StringComparison.Ordinal);
        int save = view.IndexOf("session.SaveOpaqueCoveredImageCopyAsync", StringComparison.Ordinal);
        Assert.True(verify >= 0 && save > verify);
        Assert.Contains("if (!scope.IsCurrent()) return;", view[verify..save]);
        string service = File.ReadAllText(Path.Combine(app, "Services", "ChatSession.ImageCrop.cs"));
        Assert.Contains("png, \"covered-\"", service);
        Assert.Contains("requireGamingIdle: true, ct: ct", service);
        Assert.Contains("DocumentFileIntake.OpenWindowsStage(path)", service);
        Assert.Contains("HistoryStore.SaveReviewedChatImageCopy(owner, checkpoint", service);
    }

}
