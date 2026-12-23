using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaImageWireTests
{
    private static string Body(bool generate, params string[] images) => generate
        ? JsonSerializer.Serialize(new { prompt = "fixture image", images })
        : JsonSerializer.Serialize(new { messages = new[] { new { role = "user", content = "fixture image", images } } });

    [Theory]
    [InlineData(false, "image/png", "89504E470D0A1A0A")]
    [InlineData(true, "image/png", "89504E470D0A1A0A")]
    [InlineData(false, "image/gif", "474946383761")]
    [InlineData(true, "image/gif", "474946383961")]
    [InlineData(false, "image/jpeg", "FFD8FF")]
    [InlineData(true, "image/webp", "524946460400000057454250")]
    public void Chat_and_generate_use_exact_decoded_base64_and_the_observed_media_type(
        bool generate, string mediaType, string signature)
    {
        // Signature-only fixture: this validates the wire, not image decoding.
        byte[] source = Convert.FromHexString(signature);
        string canonical = Convert.ToBase64String(source);
        string wrapped = " " + canonical.Insert(4, "\r\n\t") + " ";
        string json = OllamaCompatibilityEndpoints.ToOpenAiRequest(Body(generate, wrapped), "fixture", generate);
        using var request = JsonDocument.Parse(json);
        JsonElement parts = request.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("fixture image", parts[0].GetProperty("text").GetString());
        string dataUri = parts[1].GetProperty("image_url").GetProperty("url").GetString()!;
        Assert.Equal("data:" + mediaType + ";base64," + canonical, dataUri);
        Assert.Equal(source, Convert.FromBase64String(dataUri[(dataUri.IndexOf(',') + 1)..]));
    }

    [Theory]
    [InlineData(false, "89504E4700000000", null)]
    [InlineData(true, "89504E470D0A1A00", null)]
    [InlineData(false, "474946383761", "4749466E6F74")]
    [InlineData(true, "474946383961", "474946383962")]
    public async Task Signature_lookalikes_refuse_the_whole_request_before_dispatch(
        bool generate, string first, string? truncatedOrForeign)
    {
        string[] images = truncatedOrForeign is null ? [Convert.ToBase64String(Convert.FromHexString(first))]
            : [Convert.ToBase64String(Convert.FromHexString(first)), Convert.ToBase64String(Convert.FromHexString(truncatedOrForeign))];
        var handler = typeof(OllamaCompatibilityEndpoints).GetMethod("AnswerAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        using var services = new ServiceCollection().BuildServiceProvider();
        using var output = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = output;

        // A null gateway means an accidental model dispatch fails this inert test.
        await (Task)handler.Invoke(null, new object?[] { Body(generate, images), context.Response, null, generate, CancellationToken.None,
            OllamaRequestDuration.Start() })!;

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        using JsonDocument json = JsonDocument.Parse(output.ToArray());
        Assert.Contains("supports PNG, JPEG, GIF or WebP", json.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(json.RootElement.TryGetProperty("done", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Multiple_valid_images_keep_original_wire_order(bool generate)
    {
        string png = Convert.ToBase64String(Convert.FromHexString("89504E470D0A1A0A"));
        string gif = Convert.ToBase64String("GIF89a"u8);
        using var request = JsonDocument.Parse(
            OllamaCompatibilityEndpoints.ToOpenAiRequest(Body(generate, png, gif), "fixture", generate));
        var parts = request.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(3, parts.GetArrayLength());
        Assert.Equal("data:image/png;base64," + png, parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("data:image/gif;base64," + gif, parts[2].GetProperty("image_url").GetProperty("url").GetString());
    }
}
