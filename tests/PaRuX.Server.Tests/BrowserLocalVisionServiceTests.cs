using System.Buffers.Binary;
using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BrowserLocalVisionServiceTests
{
    private const string OnePixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGOQ17YGAADyAIZgDejyAAAAAElFTkSuQmCC";

    [Fact]
    public void The_private_route_accepts_a_bounded_png_and_short_inert_goal()
    {
        Assert.True(BrowserLocalVisionService.TryValidate(new(OnePixel, "Describe the visible layout.")));
    }

    [Theory]
    [InlineData("invalid-base64")]
    [InlineData("truncated")]
    [InlineData("large-width")]
    [InlineData("large-pixel-count")]
    [InlineData("trailing-bytes")]
    [InlineData("missing-image-chunk")]
    public void Fixed_input_bounds_refuse_unsupported_page_payloads(string defect)
    {
        byte[] bytes = Convert.FromBase64String(OnePixel);
        string png = defect switch
        {
            "invalid-base64" => OnePixel[..^1] + "!",
            "truncated" => Convert.ToBase64String(bytes[..^8]),
            "large-width" => SetDimensions(bytes, uint.MaxValue, 1),
            "large-pixel-count" => SetDimensions(bytes, 4097, 4097),
            "trailing-bytes" => Convert.ToBase64String([.. bytes, 0]),
            "missing-image-chunk" => Convert.ToBase64String([.. bytes[..33], .. bytes[^12..]]),
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.False(BrowserLocalVisionService.TryValidate(new(png, "Describe the visible layout.")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("Control\u0000")]
    public void Absent_or_unusable_goals_cannot_start_local_inspection(string? goal) =>
        Assert.False(BrowserLocalVisionService.TryValidate(new(OnePixel, goal)));

    [Fact]
    public void Only_one_plain_bounded_observation_can_be_returned()
    {
        using JsonDocument valid = JsonDocument.Parse("""{"choices":[{"message":{"content":" A local page. "}}]}""");
        using JsonDocument ambiguous = JsonDocument.Parse("""{"choices":[{"message":{"content":"A"}},{"message":{"content":"B"}}]}""");
        using JsonDocument nonText = JsonDocument.Parse("""{"choices":[{"message":{"content":{"text":"A"}}}]}""");
        using JsonDocument oversized = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = new string('x', BrowserLocalVisionLimits.MaximumObservationCharacters + 1) } } }
        }));
        Assert.Equal("A local page.", BrowserLocalVisionService.ReadObservation(valid.RootElement));
        Assert.Null(BrowserLocalVisionService.ReadObservation(ambiguous.RootElement));
        Assert.Null(BrowserLocalVisionService.ReadObservation(nonText.RootElement));
        Assert.Null(BrowserLocalVisionService.ReadObservation(oversized.RootElement));
    }

    private static string SetDimensions(byte[] png, uint width, uint height)
    {
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), height);
        return Convert.ToBase64String(png);
    }
}
