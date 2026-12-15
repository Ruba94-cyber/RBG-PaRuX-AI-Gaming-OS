using System;
using System.IO;
using System.Linq;
using System.Threading;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImagePngPixelReviewTests
{
    [Fact]
    public void Each_valid_premultiplied_byte_is_roundtrippable_at_every_alpha()
    {
        var pixel = new byte[4];
        for (int a = 0; a <= 255; a++)
        for (int p = 0; p <= a; p++)
        {
            pixel[0] = pixel[1] = pixel[2] = (byte)p;
            pixel[3] = (byte)a;
            ChatImageQuarterTurn.PrepareStraightPngPixels(pixel, default);
            if ((pixel[0] * a + 127) / 255 != p || pixel[3] != a || pixel[1] != pixel[0] || pixel[2] != pixel[0])
                throw new InvalidDataException("A canonical straight-alpha byte did not round trip.");
        }
    }

    [Fact]
    public void Readback_rejects_wrong_pixel_or_alpha_even_when_shape_is_identical()
    {
        byte[] reviewed = [0,0,0,0, 55,79,33,130, 28,90,110,255];
        Assert.True(ChatImageQuarterTurn.MatchesStraightPngReadback(reviewed, reviewed.ToArray(), default));
        for (int i = 0; i < reviewed.Length; i++)
        {
            byte[] changed = reviewed.ToArray();
            changed[i] ^= 1;
            Assert.False(ChatImageQuarterTurn.MatchesStraightPngReadback(reviewed, changed, default));
        }
        Assert.False(ChatImageQuarterTurn.MatchesStraightPngReadback(reviewed, reviewed[..8], default));
    }

    [Fact]
    public void Refuses_bad_source_bytes_or_cancelled_encoding_observation()
    {
        Assert.Throws<InvalidDataException>(() => ChatImageQuarterTurn.PrepareStraightPngPixels(new byte[] { 2,0,0,1 }, default));
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.PrepareStraightPngPixels(new byte[3], default));
        var stop = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => ChatImageQuarterTurn.PrepareStraightPngPixels(new byte[4], stop));
        Assert.Throws<OperationCanceledException>(() => ChatImageQuarterTurn.MatchesStraightPngReadback(new byte[4], new byte[4], stop));
    }
}
