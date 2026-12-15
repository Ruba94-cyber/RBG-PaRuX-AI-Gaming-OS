using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TextStoryboardDiscussionEndpointTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static string Id() => Guid.NewGuid().ToString("N");

    private static StoryboardDiscussionRequest Request() =>
        new(Id(), new(Id(), Id(), Id(), new string('a',64), 2, Id(), Id()),
            "Lighthouse", "Fog at the pier", "Pan right", "How does the pacing feel?");

    private static DefaultHttpContext Context(string body, string owner = "desktop", string remote = "127.0.0.1")
    {
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = owner;
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        return context;
    }

    private static int Code(IResult response) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode!.Value;

    [Theory]
    [InlineData("browser", "127.0.0.1")]
    [InlineData("device:fixture", "127.0.0.1")]
    [InlineData("desktop", "192.0.2.1")]
    public async Task Nonlocal_or_nonowner_requests_never_reach_the_worker(string owner, string remote)
    {
        var context = Context(JsonSerializer.Serialize(Request(), Web), owner, remote);
        var result = await TextStoryboardDiscussionEndpoint.HandleAsync(context, (_, _) => throw new Exception("must not dispatch"));
        Assert.Equal(403, Code(result));
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData(""" "incognito":true """)]
    [InlineData(""" "attachments":[] """)]
    [InlineData(""" "tools":[] """)]
    [InlineData(""" "model":"alternate" """)]
    [InlineData(""" "RequestId":"invalid" """)]
    [InlineData(""" "question":"duplicate" """)]
    public async Task Unrecognized_and_alias_fields_never_dispatch(string field)
    {
        string body = JsonSerializer.Serialize(Request(), Web);
        var result = await TextStoryboardDiscussionEndpoint.HandleAsync(Context(body[..^1] + "," + field + "}"),
            (_, _) => throw new Exception("must not dispatch"));
        Assert.Equal(400, Code(result));
    }

    [Fact]
    public async Task Exact_identity_and_payload_are_echoed_once_from_real_handler_validation()
    {
        var request = Request();
        string body = JsonSerializer.Serialize(request, Web);
        int dispatch = 0;
        Task<TextStoryboardDiscussionEndpoint.Observation?> Worker(StoryboardDiscussionRequest admitted, CancellationToken _)
        {
            dispatch++;
            Assert.Equal(request, admitted);
            return Task.FromResult<TextStoryboardDiscussionEndpoint.Observation?>(new(
                """{"reply":"The quiet opening works."}""", "reviewed.gguf", "text-cuda", false, () => true));
        }
        var first = await TextStoryboardDiscussionEndpoint.HandleAsync(Context(body), Worker);
        Assert.Equal(200, Code(first));
        var reply = Assert.IsType<StoryboardDiscussionResponse>(Assert.IsAssignableFrom<IValueHttpResult>(first).Value);
        Assert.Equal(request.Identity, reply.Identity);
        Assert.Equal(request.RequestId, reply.RequestId);
        Assert.Equal(request.RequestSha256(), reply.RequestSha256);
        Assert.NotEqual((request with { Motion = "Hold" }).RequestSha256(), reply.RequestSha256);
        Assert.Equal("reviewed_resident_standard", reply.TextSelection);
        Assert.Equal(412, Code(await TextStoryboardDiscussionEndpoint.HandleAsync(Context(body), Worker)));
        Assert.Equal(1, dispatch);
    }

    [Theory]
    [InlineData(true, true, "text-cuda", "{\"reply\":\"Valid\"}", 412)]
    [InlineData(false, false, "text-cuda", "{\"reply\":\"Valid\"}", 412)]
    [InlineData(false, true, "cloud", "{\"reply\":\"Valid\"}", 412)]
    [InlineData(false, true, "text-cuda", "{\"reply\":\"Valid\",\"action\":\"render\"}", 422)]
    [InlineData(false, true, "text-cuda", "{\"reply\":\"Valid\",\"reply\":\"Other\"}", 422)]
    public async Task Replaced_route_fallback_or_malformed_reply_is_not_published(
        bool fallback, bool current, string backend, string output, int expected)
    {
        var result = await TextStoryboardDiscussionEndpoint.HandleAsync(Context(JsonSerializer.Serialize(Request(), Web)), (_, _) =>
            Task.FromResult<TextStoryboardDiscussionEndpoint.Observation?>(new(output, "reviewed.gguf", backend, fallback, () => current)));
        Assert.Equal(expected, Code(result));
    }

    [Fact]
    public async Task Route_change_during_reply_admission_cannot_publish_result()
    {
        int observations = 0;
        var reply = await TextStoryboardDiscussionEndpoint.HandleAsync(Context(JsonSerializer.Serialize(Request(), Web)), (_, _) =>
            Task.FromResult<TextStoryboardDiscussionEndpoint.Observation?>(new(
                """{"reply":"Valid"}""", "reviewed.gguf", "text-cuda", false, () => ++observations == 1)));
        Assert.Equal(412, Code(reply));
        Assert.Equal(2, observations);
    }

    [Fact]
    public void Dedicated_worker_body_is_text_only_without_prompt_cache()
    {
        object request = Workflow.GoalResearchLocalStage.BuildBody(Workflow.GoalResearchStage.DiscussTextStoryboard,
            "reviewed", "Fixed instruction", "Bounded draft");
        using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(request));
        var root = document.RootElement;
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.False(root.GetProperty("cache_prompt").GetBoolean());
        Assert.Equal(0, root.GetProperty("n_cache_reuse").GetInt32());
        Assert.Equal(1536, root.GetProperty("max_tokens").GetInt32());
        Assert.False(root.TryGetProperty("tools", out _));
        Assert.Equal(2, root.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task Refuses_noncanonical_id_and_oversized_input_without_dispatch()
    {
        var request = Request() with { Identity = Request().Identity with { SceneNumber = 13 } };
        static Task<TextStoryboardDiscussionEndpoint.Observation?> Unexpected(StoryboardDiscussionRequest _, CancellationToken __) =>
            throw new Exception("must not dispatch");
        Assert.Equal(400, Code(await TextStoryboardDiscussionEndpoint.HandleAsync(Context(JsonSerializer.Serialize(request, Web)), Unexpected)));
        Assert.Equal(413, Code(await TextStoryboardDiscussionEndpoint.HandleAsync(Context(new string('a', 25000)), Unexpected)));
    }
}
