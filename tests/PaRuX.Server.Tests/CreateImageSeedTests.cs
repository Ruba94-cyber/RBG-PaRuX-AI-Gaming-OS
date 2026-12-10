using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateImageSeedTests
{
    [Theory]
    [InlineData((string?)null)]
    [InlineData("")]
    [InlineData(" \t")]
    public void Blank_preserves_the_existing_random_request(string? text)
    {
        Assert.True(CreateImageSeed.TryRead(text, out long seed));
        Assert.Equal(new MediaJobRequest().Seed, seed);
    }

    [Theory]
    [InlineData("1", 1L)]
    [InlineData(" 4294967297 ", 4294967297L)]
    [InlineData("9007199254740993", 9007199254740993L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    public void Positive_decimal_seed_reaches_typed_JSON_exactly(string text, long expected)
    {
        Assert.True(CreateImageSeed.TryRead(text, out long seed));
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(new MediaJobRequest { Seed = seed }));
        Assert.Equal(expected, document.RootElement.GetProperty(nameof(MediaJobRequest.Seed)).GetInt64());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("1,000")]
    [InlineData("1.0")]
    [InlineData("1e2")]
    [InlineData("1 2")]
    [InlineData("１")]
    [InlineData("9223372036854775808")]
    [InlineData("912345678901234567890")]
    public void Invalid_seed_is_refused_instead_of_rounded_or_randomized(string text)
    {
        Assert.False(CreateImageSeed.TryRead(text, out _));
    }
}
