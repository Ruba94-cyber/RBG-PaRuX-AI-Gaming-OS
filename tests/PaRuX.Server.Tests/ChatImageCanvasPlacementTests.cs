using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCanvasPlacementTests
{
    [Theory]
    [InlineData("Top", 6, 0)]
    [InlineData("Bottom", 6, 4)]
    [InlineData("Left", 0, 2)]
    [InlineData("Right", 13, 2)]
    public void Edge_placement_preserves_every_source_pixel_at_the_exact_reviewed_offset(string edge, int left, int top)
    {
        const int sw = 3, sh = 5, tw = 16, th = 9;
        var source = Enumerable.Range(0, sw * sh).SelectMany(i => new byte[] { (byte)(2 * i), 70, 127, 255 }).ToArray();
        byte[] before = source.ToArray();
        var layout = Plan(edge);
        Assert.Equal(new ChatImageCanvasFit.Layout(tw, th, left, top), layout);
        foreach (var background in new[] { ChatImageCanvasFit.Background.Transparent, ChatImageCanvasFit.Background.White })
        {
            byte[] output = ChatImageCanvasFit.CopyBgra(source, sw, sh, layout!.Value, default, background);
            var preview = ChatImageCanvasFit.Preview(source, sw, sh, layout.Value, default, background);
            Assert.Equal((tw, th), (preview.Width, preview.Height));
            Assert.Equal(output, preview.Pixels);
            for (int y = 0; y < th; y++)
            for (int x = 0; x < tw; x++)
            {
                int sx = x - left, sy = y - top;
                byte[] expected = (uint)sx < sw && (uint)sy < sh
                    ? source.AsSpan((sy * sw + sx) * 4, 4).ToArray()
                    : background == ChatImageCanvasFit.Background.Transparent ? [0, 0, 0, 0] : [255, 255, 255, 255];
                Assert.Equal(expected, output.AsSpan((y * tw + x) * 4, 4).ToArray());
            }
        }
        Assert.Equal(before, source);
    }

    [Fact]
    public void Edge_validation_does_not_authorize_an_arbitrary_offset_or_enlarge_budget()
    {
        Assert.Null(ChatImageCanvasFit.Plan(3840, 2160, 9, 16, placement: ChatImageCanvasFit.Placement.Bottom));
        Assert.Null(ChatImageCanvasFit.Plan(3, 5, 16, 9, placement: (ChatImageCanvasFit.Placement)999));
        Assert.Throws<InvalidDataException>(() => ChatImageCanvasFit.Preview(new byte[60], 3, 5,
            new(16, 9, 0, 0), default));
        Assert.Throws<InvalidDataException>(() => ChatImageCanvasFit.CopyBgra(new byte[60], 3, 5,
            new(16, 9, 6, 1), default));
    }

    [Fact]
    public void Changing_placement_retires_confirmed_pixels_even_when_returning_to_the_same_edge()
    {
        ChatImageCanvasFit.Choice top = new(Plan("Top")!.Value, ChatImageCanvasFit.Background.Transparent);
        ChatImageCanvasFit.Choice bottom = new(Plan("Bottom")!.Value, ChatImageCanvasFit.Background.Transparent);
        var review = new ChatImageCanvasFit.Review();
        review.MarkPreviewed(top);
        Assert.False(review.TryConfirm(bottom));
        Assert.True(review.TryConfirm(top));
        Assert.True(review.CanUse(top));
        Assert.False(review.CanUse(bottom));
        Assert.True(review.RetirePreview());
        review.MarkPreviewed(bottom);
        review.MarkPreviewed(top);
        Assert.False(review.CanUse(top));
    }

    [Fact]
    public void Contextual_control_reuses_existing_review_and_save_gate()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageCanvasFit.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        Assert.Contains("Chat_ImageFitCanvas_Placement", view);
        Assert.Contains("placement.SelectionChanged += (_, _) => RefreshPreview()", view);
        Assert.Contains("review.CanUse(CurrentChoice())", view);
        Assert.Contains("review.TryConfirm(CurrentChoice())", view);
        Assert.Contains("if (StillReviewed() && !await session.SavePaddedImageCopyAsync", view);
    }

    private static ChatImageCanvasFit.Layout? Plan(string edge) => ChatImageCanvasFit.Plan(3, 5, 16, 9,
        placement: Enum.Parse<ChatImageCanvasFit.Placement>(edge));
}
