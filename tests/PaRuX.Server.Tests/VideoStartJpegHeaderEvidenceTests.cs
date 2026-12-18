using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoStartJpegHeaderEvidenceTests
{
    [Theory]
    [InlineData("FFD8FFC00000080168028001011100FFD9")] // no declared frame payload
    [InlineData("FFD8FFC000FF080168028001011100FFD9")] // segment exceeds observed bytes
    [InlineData("FFD8FFC0000B080168028003011100FFD9")] // three components declared, only one table entry
    [InlineData("FFD8FFC0000B080168028000011100FFD9")] // no components declared
    [InlineData("FFD8FFC0000B0801680280010111")] // frame table is one byte short
    [InlineData("FFD8FFDA0002FFC0000B080168028001011100FFD9")] // scan appears before the frame
    public void Incomplete_or_contradictory_frame_cannot_provide_dimensions(string header)
    {
        byte[] bytes = Convert.FromHexString(header);
        Assert.Null(VideoStartImageHeader.TryReadInfo(bytes));
        Assert.Throws<InvalidDataException>(() => VideoStartImageHeader.Inspect(bytes));
    }

    [Theory]
    [InlineData("FFD8FFC0000B080168028001011100FFD9")] // baseline grayscale
    [InlineData("FFD8FFE00002FFC20011080168028003012200021101031101FFD9")] // progressive color with a preceding marker
    public void Complete_frame_provides_header_dimensions_without_decoding_pixels(string header)
    {
        var info = VideoStartImageHeader.Inspect(Convert.FromHexString(header));
        Assert.Equal((640, 360, "jpeg", ".jpg"), (info.Width, info.Height, info.Format, info.Extension));
    }
}
