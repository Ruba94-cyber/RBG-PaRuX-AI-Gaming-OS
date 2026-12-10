using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageQuarterTurnTests
{
    [Theory]
    [InlineData(0, 3, 2, "123456")]
    [InlineData(1, 2, 3, "415263")]
    [InlineData(2, 3, 2, "654321")]
    [InlineData(3, 2, 3, "362514")]
    public void Pixels_and_alpha_keep_their_exact_bytes_in_the_rotated_position(
        int turns, int width, int height, string order)
    {
        byte[] source = Pixels("123456");
        var rotated = ChatImageQuarterTurn.CopyBgra(source, 3, 2, turns);
        Assert.Equal(width, rotated.Width);
        Assert.Equal(height, rotated.Height);
        Assert.Equal(Pixels(order), rotated.Pixels);
        Assert.Equal(Pixels("123456"), source);
        Assert.NotSame(source, rotated.Pixels);
    }

    [Theory]
    [InlineData(0, 3, 2, "321654")]
    [InlineData(1, 2, 3, "142536")]
    [InlineData(2, 3, 2, "456123")]
    [InlineData(3, 2, 3, "635241")]
    public void Mirroring_is_horizontal_in_the_rotated_frame(
        int turns, int width, int height, string order)
    {
        byte[] source = Pixels("123456");
        var mirrored = ChatImageQuarterTurn.CopyBgra(source, 3, 2, turns, mirrorHorizontally: true);
        Assert.Equal(width, mirrored.Width);
        Assert.Equal(height, mirrored.Height);
        Assert.Equal(Pixels(order), mirrored.Pixels);
        Assert.Equal(Pixels("123456"), source);
        Assert.NotSame(source, mirrored.Pixels);

        var restored = ChatImageQuarterTurn.CopyBgra(mirrored.Pixels, width, height, 0, mirrorHorizontally: true);
        Assert.Equal(ChatImageQuarterTurn.CopyBgra(source, 3, 2, turns).Pixels, restored.Pixels);
    }

    [Fact]
    public void Invalid_and_precancelled_requests_do_not_allocate_a_rotated_copy()
    {
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.CopyBgra(new byte[7], 2, 2, 1));
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.CopyBgra(new byte[16], 2, 2, 4));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ChatImageQuarterTurn.CopyBgra(new byte[16], 2, 2, 1, new CancellationToken(canceled: true), mirrorHorizontally: true));
    }

    private static byte[] Pixels(string order) => order.SelectMany(s =>
        new byte[] { (byte)s, (byte)(s + 11), (byte)(s + 22), (byte)(s + 33) }).ToArray();
}
