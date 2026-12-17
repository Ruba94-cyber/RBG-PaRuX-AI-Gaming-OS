using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OpenAiVideoCompatibilityTests
{
    [Fact]
    public void Create_defaults_map_to_a_real_local_video_job_shape()
    {
        (OpenAiVideoCompatibilityEndpoints.NormalizedVideoCreate? request, string? error) =
            OpenAiVideoCompatibilityEndpoints.NormalizeCreateFields(
                "a local cinematic test", model: null, seconds: null, size: null, inputReference: null);

        Assert.Null(error);
        Assert.NotNull(request);
        Assert.Equal(OpenAiVideoCompatibilityEndpoints.LocalModelId, request!.Model);
        Assert.Equal(720, request.Width);
        Assert.Equal(1280, request.Height);
        Assert.Equal(4, request.Seconds);
        Assert.Equal("720x1280", request.Size);
    }

    [Theory]
    [InlineData("sora-2")]
    [InlineData("sora-2-pro")]
    [InlineData("remote-video-model")]
    public void Proprietary_or_unknown_model_is_rejected_instead_of_impersonated(string model)
    {
        var result = OpenAiVideoCompatibilityEndpoints.NormalizeCreateFields(
            "prompt", model, "4", "1280x720", inputReference: null);

        Assert.Null(result.Request);
        Assert.Contains("local-only", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Input_reference_with_the_requested_aspect_becomes_the_start_image()
    {
        byte[] reference = StartImageFixtures.Png(1280, 720);

        var result = OpenAiVideoCompatibilityEndpoints.NormalizeCreateFields(
            "prompt", "parux-video", "4", "1280x720", inputReference: reference);

        Assert.Null(result.Error);
        Assert.NotNull(result.Request);
        Assert.Same(reference, result.Request!.StartImage);
    }

    [Fact]
    public void Input_reference_with_a_different_aspect_is_refused_instead_of_stretched()
    {
        var result = OpenAiVideoCompatibilityEndpoints.NormalizeCreateFields(
            "prompt", "parux-video", "4", "1280x720", inputReference: StartImageFixtures.Png(1024, 1024));

        Assert.Null(result.Request);
        Assert.Contains("aspect ratio", result.Error!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("escaped-duplicate")]
    [InlineData("sole-alias")]
    [InlineData("alias-before-canonical")]
    [InlineData("explicit-empty")]
    [InlineData("wrong-type")]
    public async Task Json_does_not_dispatch_ambiguous_or_malformed_image_references(string scenario)
    {
        string encoded = Convert.ToBase64String(StartImageFixtures.Png(1280, 720));
        string image = "\"" + encoded + "\"";
        string additions = scenario switch
        {
            "duplicate" => "\"input_reference\":" + image + ",\"input_reference\":null",
            "escaped-duplicate" => "\"input_reference\":null,\"input\\u005freference\":" + image,
            "sole-alias" => "\"INPUT_REFERENCE\":" + image,
            "alias-before-canonical" => "\"Input_Reference\":" + image + ",\"input_reference\":null",
            "explicit-empty" => "\"input_reference\":\"\"",
            _ => "\"input_reference\":{}"
        };
        var result = await ParseJsonAsync("{\"prompt\":\"fixture\",\"size\":\"1280x720\"," + additions + "}");
        Assert.Null(result.Request);
        Assert.Equal(400, result.StatusCode);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Json_accepts_exact_image_and_preserves_explicit_absence()
    {
        byte[] image = StartImageFixtures.Png(1280, 720);
        string encoded = Convert.ToBase64String(image);
        const string fields = "{\"prompt\":\"fixture\",\"size\":\"1280x720\"";
        var exact = await ParseJsonAsync(fields + ",\"input_reference\":\"data:image/png;base64," + encoded + "\"}");
        Assert.Equal(200, exact.StatusCode);
        Assert.Equal(image, exact.Request!.StartImage);
        foreach (string absent in new[] { fields + "}", fields + ",\"input_reference\":null}" })
        {
            var text = await ParseJsonAsync(absent);
            Assert.Equal(200, text.StatusCode);
            Assert.Null(text.Request!.StartImage);
        }
    }

    [Theory]
    [InlineData("multiple-files", 400)]
    [InlineData("file-and-text", 400)]
    [InlineData("multiple-text", 400)]
    [InlineData("alias-file", 400)]
    [InlineData("alias-text", 400)]
    [InlineData("empty-text", 400)]
    [InlineData("single-file", 200)]
    [InlineData("single-text", 200)]
    [InlineData("no-reference", 200)]
    public async Task Multipart_admits_exactly_the_one_reviewed_image_or_no_reference(string scenario, int statusCode)
    {
        byte[] image = StartImageFixtures.Png(1280, 720);
        string encoded = Convert.ToBase64String(image);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("fixture"), "prompt");
        form.Add(new StringContent("1280x720"), "size");
        if (scenario is "multiple-files" or "file-and-text" or "single-file")
            form.Add(new ByteArrayContent(image), "input_reference", "one.png");
        if (scenario == "multiple-files")
            form.Add(new ByteArrayContent(image), "input_reference", "two.png");
        if (scenario is "file-and-text" or "multiple-text" or "single-text")
            form.Add(new StringContent(encoded), "input_reference");
        if (scenario == "multiple-text")
            form.Add(new StringContent(encoded), "input_reference");
        if (scenario == "alias-file")
            form.Add(new ByteArrayContent(image), "INPUT_REFERENCE", "one.png");
        if (scenario == "alias-text")
            form.Add(new StringContent(encoded), "INPUT_REFERENCE");
        if (scenario == "empty-text")
            form.Add(new StringContent(""), "input_reference");

        using Stream body = await form.ReadAsStreamAsync();
        var context = new DefaultHttpContext();
        context.Request.ContentType = form.Headers.ContentType!.ToString();
        context.Request.Body = body;
        var result = await OpenAiVideoCompatibilityEndpoints.ParseCreateRequestAsync(context.Request, default);
        Assert.Equal(statusCode, result.StatusCode);
        if (statusCode == 400)
        {
            Assert.Null(result.Request);
            Assert.NotNull(result.Error);
        }
        else if (scenario == "no-reference")
            Assert.Null(result.Request!.StartImage);
        else
            Assert.Equal(image, result.Request!.StartImage);
    }

    private static async Task<(OpenAiVideoCompatibilityEndpoints.NormalizedVideoCreate? Request, string? Error, int StatusCode)>
        ParseJsonAsync(string json)
    {
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = body;
        return await OpenAiVideoCompatibilityEndpoints.ParseCreateRequestAsync(context.Request, default);
    }

    [Theory]
    [InlineData("3")]
    [InlineData("5")]
    [InlineData("20")]
    public void Unsupported_duration_fails_closed(string seconds)
    {
        var result = OpenAiVideoCompatibilityEndpoints.NormalizeCreateFields(
            "prompt", "parux-video", seconds, "1280x720", inputReference: null);
        Assert.Null(result.Request);
    }

    [Fact]
    public void Native_job_status_maps_to_openai_video_status_without_payload_embedding()
    {
        DateTime created = new(2026, 9, 6, 18, 0, 0, DateTimeKind.Utc);
        var job = new MediaJobStatus
        {
            Id = "abc123",
            Type = "video",
            Status = "running",
            ProgressPercent = 47,
            CreatedUtc = created,
            UpdatedUtc = created.AddSeconds(12),
            Asset = new MediaAsset { Base64Data = new string('x', 1_000_000) }
        };

        JsonObject payload = OpenAiVideoCompatibilityEndpoints.BuildVideoPayloadForTests(
            job, "prompt", "1280x720", 8);

        Assert.Equal("video_abc123", payload["id"]!.GetValue<string>());
        Assert.Equal("video", payload["object"]!.GetValue<string>());
        Assert.Equal("parux-video", payload["model"]!.GetValue<string>());
        Assert.Equal("in_progress", payload["status"]!.GetValue<string>());
        Assert.Equal(47, payload["progress"]!.GetValue<int>());
        Assert.Equal("8", payload["seconds"]!.GetValue<string>());
        Assert.Equal("1280x720", payload["size"]!.GetValue<string>());
        Assert.DoesNotContain("Base64Data", payload.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(new string('x', 100), payload.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Cancelled_native_job_is_exposed_as_failed_with_explicit_reason()
    {
        var job = new MediaJobStatus
        {
            Id = "cancelled",
            Type = "video",
            Status = "cancelled",
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };

        JsonObject payload = OpenAiVideoCompatibilityEndpoints.BuildVideoPayloadForTests(
            job, "prompt", "720x1280", 4);

        Assert.Equal("failed", payload["status"]!.GetValue<string>());
        Assert.Equal("cancelled", payload["error"]!["code"]!.GetValue<string>());
    }
}
