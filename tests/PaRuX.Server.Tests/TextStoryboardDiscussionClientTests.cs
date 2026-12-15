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
