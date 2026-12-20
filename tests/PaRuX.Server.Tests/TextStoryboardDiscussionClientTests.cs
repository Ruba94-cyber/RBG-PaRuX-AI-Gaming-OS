using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TextStoryboardDiscussionClientTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string Id() => Guid.NewGuid().ToString("N");
    private static StoryboardDiscussionRequest Request() => new(Id(), new(Id(), Id(), null, new('a',64), 2, Id(), Id()),
        "Saved scene", "Lamp at a window", "Slow pan", "What could the next scene add?");
    private static HttpResponseMessage Body(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Accepts_only_the_exact_request_digest_identity_and_reviewed_resident_model()
    {
        var request = Request();
        var exact = new StoryboardDiscussionResponse(request.RequestId, request.Identity, request.RequestSha256(),
            "The next scene could contrast the quiet opening.", "reviewed.gguf", "text-cuda", "reviewed_resident_standard");
        using var response = Body(JsonSerializer.Serialize(exact, Json));
        Assert.Equal(exact, await TextStoryboardDiscussionClient.ReadExactReplyAsync(response, request, default));
        foreach (var changed in new[]
        {
            exact with { RequestSha256 = (request with { Motion = "Other" }).RequestSha256() },
            exact with { Identity = exact.Identity with { SceneRevision = Id() } },
            exact with { RequestId = Id() },
            exact with { TextSelection = "automatic" },
            exact with { RuntimeBackend = "cloud" },
            exact with { ModelFile = "folder/reviewed.gguf" },
            exact with { Reply = "[open](https://example.invalid)" },
            exact with { Reply = new string('x', 1601) }
        })
        {
            using var body = Body(JsonSerializer.Serialize(changed, Json));
            Assert.Null(await TextStoryboardDiscussionClient.ReadExactReplyAsync(body, request, default));
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.PreconditionFailed)]
    [InlineData(HttpStatusCode.Created)]
    public async Task Unsupported_refused_and_other_success_status_are_not_treated_as_an_answer(HttpStatusCode code)
    {
        using var response = Body("{}", code);
        Assert.Null(await TextStoryboardDiscussionClient.ReadExactReplyAsync(response, Request(), default));
    }

    [Theory]
    [InlineData("content range", false)]
    [InlineData("malformed range", false)]
    [InlineData("short declared length", false)]
    [InlineData("long declared length", false)]
    [InlineData("multiple lengths", false)]
    [InlineData("invalid length", false)]
    [InlineData("matching length", true)]
    [InlineData("absent length", true)]
    public async Task Exact_scene_reply_requires_a_whole_body(string framing, bool accepted)
    {
        var request = Request();
        var exact = new StoryboardDiscussionResponse(request.RequestId, request.Identity, request.RequestSha256(),
            "Use the same lamp again.", "reviewed.gguf", "text-cuda", "reviewed_resident_standard");
        string body = JsonSerializer.Serialize(exact, Json);
        using HttpResponseMessage response = framing == "absent length"
            ? new(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body))) }
            : Body(body);
        response.Content.Headers.ContentType = new("application/json");
        var headers = response.Content.Headers;
        int bytes = Encoding.UTF8.GetByteCount(body);
        switch (framing)
        {
            case "content range": Assert.True(headers.TryAddWithoutValidation("Content-Range", "bytes 0-127/128")); break;
            case "malformed range": Assert.True(headers.TryAddWithoutValidation("Content-Range", "invalid")); break;
            case "short declared length": headers.ContentLength = bytes - 1; break;
            case "long declared length": headers.ContentLength = bytes + 1; break;
            case "multiple lengths":
                Assert.True(headers.TryAddWithoutValidation("Content-Length", new[] { bytes.ToString(), bytes.ToString() })); break;
            case "invalid length": Assert.True(headers.TryAddWithoutValidation("Content-Length", "invalid")); break;
            case "matching length": headers.ContentLength = bytes; break;
        }

        Assert.Equal(accepted ? exact : null, await TextStoryboardDiscussionClient.ReadExactReplyAsync(response, request, default));
    }

    [Fact]
    public async Task Duplicate_alias_and_extra_proof_properties_are_refused()
    {
        var request = Request();
        var exact = new StoryboardDiscussionResponse(request.RequestId, request.Identity, request.RequestSha256(),
            "Plain reply", "reviewed.gguf", "text-vulkan", "reviewed_resident_standard");
        string payload = JsonSerializer.Serialize(exact, Json);
        foreach (string extra in new[] { "\"reply\":\"shadow\"", "\"Reply\":\"shadow\"", "\"tool\":true" })
        {
            using var response = Body(payload[..^1] + "," + extra + "}");
            Assert.Null(await TextStoryboardDiscussionClient.ReadExactReplyAsync(response, request, default));
        }
    }
}
