using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class IncognitoChatEndpointTests
{
    private const string Valid = """
        {"incognito":true,"includeConversationHistory":false,"messages":[
          {"role":"user","content":"The lighthouse is red."},
          {"role":"assistant","content":"Understood."},
          {"role":"user","content":"Which color?"}]}
        """;

    [Theory]
    [InlineData("desktop")]
    [InlineData("device:test")]
    public async Task Private_turn_forwards_only_its_client_memory_to_the_selected_local_model(string owner)
    {
        DefaultHttpContext context = Make(owner, Valid);
        int forwarded = 0;
        await IncognitoChatEndpoint.HandleAsync(context, (request, _) =>
        {
            forwarded++;
            JsonObject payload = IncognitoChatEndpoint.BuildLocalPayload(request, "local-selected");
            Assert.Equal("local-selected", payload["model"]!.GetValue<string>());
            Assert.Equal("The lighthouse is red.", payload["messages"]![0]!["content"]!.GetValue<string>());
            Assert.Equal("Which color?", payload["messages"]![2]!["content"]!.GetValue<string>());
            Assert.False(payload["cache_prompt"]!.GetValue<bool>());
            Assert.Equal(0, payload["n_cache_reuse"]!.GetValue<int>());
            Assert.False(payload.ContainsKey("conversationId"));
            Assert.False(payload.ContainsKey("tools"));
            return Task.CompletedTask;
        });
        Assert.Equal(1, forwarded);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
    }

    [Theory]
    [InlineData(null, 403)]
    [InlineData("apikey:test", 403)]
    [InlineData("web:test", 403)]
    [InlineData("device:", 403)]
    public async Task Private_route_does_not_confer_new_ownership(string? owner, int status)
    {
        DefaultHttpContext context = Make(owner, Valid);
        await IncognitoChatEndpoint.HandleAsync(context, (_, _) => throw new InvalidOperationException("Unexpected dispatch."));
        Assert.Equal(status, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("\"conversationId\":\"saved-chat\"")]
    [InlineData("\"documents\":{\"enabled\":true}")]
    [InlineData("\"skillId\":\"writer\"")]
    [InlineData("\"skillParameters\":{\"__parux_project_scope\":\"test\"}")]
    [InlineData("\"computerUseConsent\":true")]
    [InlineData("\"forcedModelRoute\":{}")]
    [InlineData("\"projectId\":\"test\"")]
    [InlineData("\"tools\":[]")]
    [InlineData("\"incognito\":false")]
    [InlineData("\"includeConversationHistory\":true")]
    public async Task Shared_context_tool_metadata_and_ambiguous_intent_do_not_reach_inference(string field)
    {
        DefaultHttpContext context = Make("device:test", Valid.Insert(1, field + ","));
        await IncognitoChatEndpoint.HandleAsync(context, (_, _) => throw new InvalidOperationException("Unexpected dispatch."));
        Assert.Equal(400, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("\"Incognito\":false,")]
    [InlineData("\"IncludeConversationHistory\":true,")]
    [InlineData("\"ConversationId\":\"saved-chat\",\"conversationId\":null,")]
    [InlineData("\"FORCEDMODELROUTE\":{},\"forcedModelRoute\":null,")]
    [InlineData("\"STREAM\":true,")]
    [InlineData("\"Max_Tokens\":16,")]
    public async Task Case_aliases_cannot_admit_an_ambiguous_private_turn(string fields)
    {
        var context = Make("device:test", Valid.Insert(1, fields));
        int forwarded = 0;
        await IncognitoChatEndpoint.HandleAsync(context, (_, _) =>
        {
            forwarded++;
            return Task.CompletedTask;
        });
        Assert.Equal(0, forwarded);
        Assert.Equal(400, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
    }

    [Theory]
    [InlineData("\"Role\":\"assistant\",")]
    [InlineData("\"Content\":\"different\",")]
    [InlineData("\"Images\":[],")]
    public async Task A_private_message_requires_canonical_nested_fields(string fields)
    {
        var context = Make("device:test", Valid.Replace(
            "{\"role\":\"user\",\"content\":\"Which color?\"}", "{" + fields + "\"role\":\"user\",\"content\":\"Which color?\"}"));
        await IncognitoChatEndpoint.HandleAsync(context, (_, _) => throw new InvalidOperationException("Unexpected dispatch."));
        Assert.Equal(400, context.Response.StatusCode);
    }

    [Fact]
    public async Task Canonical_sampling_and_empty_optional_attachments_remain_compatible()
    {
        string body = Valid.Insert(1, "\"max_tokens\":16,").Replace(
            "\"content\":\"Which color?\"", "\"content\":\"Which color?\",\"images\":[],\"audio\":[]");
        var context = Make("device:test", body);
        int forwarded = 0;
        await IncognitoChatEndpoint.HandleAsync(context, (request, _) =>
        {
            forwarded++;
            Assert.Equal(16, IncognitoChatEndpoint.BuildLocalPayload(request, "local-selected")["max_tokens"]!.GetValue<int>());
            return Task.CompletedTask;
        });
        Assert.Equal(1, forwarded);
    }

    [Theory]
    [InlineData("\"images\":[{\"base64Data\":\"fixture\"}]")]
    [InlineData("\"audio\":[{\"base64Data\":\"fixture\"}]")]
    public async Task Non_text_attachments_are_refused_before_any_worker(string field)
    {
        var context = Make("device:test", Valid.Replace("\"content\":\"Which color?\"", field + ",\"content\":\"Which color?\""));
        await IncognitoChatEndpoint.HandleAsync(context, (_, _) => throw new InvalidOperationException("Unexpected dispatch."));
        Assert.Equal(400, context.Response.StatusCode);
    }

    [Fact]
    public async Task Private_turns_with_unbounded_or_non_json_body_are_refused()
    {
        var oversized = Make("device:test", new string('x', 256 * 1024 + 1));
        await IncognitoChatEndpoint.HandleAsync(oversized, (_, _) => throw new InvalidOperationException("Unexpected dispatch."));
        Assert.Equal(413, oversized.Response.StatusCode);
        var wrongType = Make("device:test", Valid);
        wrongType.Request.ContentType = "text/plain";
        await IncognitoChatEndpoint.HandleAsync(wrongType, (_, _) => throw new InvalidOperationException("Unexpected dispatch."));
        Assert.Equal(415, wrongType.Response.StatusCode);
    }

    [Fact]
    public async Task Private_raw_request_copy_is_cleared_before_inference_begins()
    {
        var context = Make("device:test", Valid);
        using var input = new ObservedRequestBody(Valid);
        context.Request.Body = input;
        int forwarded = 0;
        await IncognitoChatEndpoint.HandleAsync(context, (request, _) =>
        {
            forwarded++;
            Assert.True(input.HasClearedPrefix, "Raw private bytes were still present as inference began.");
            Assert.Equal("Which color?", request.Messages[^1].Content);
            return Task.CompletedTask;
        });
        Assert.Equal(1, forwarded);
    }

    [Fact]
    public async Task Invalid_private_raw_request_copy_is_cleared_before_error_response_starts()
    {
        const string invalid = "{\"incognito\":true,\"messages\":[\"transient private form\"]}";
        var context = Make("device:test", invalid);
        using var input = new ObservedRequestBody(invalid);
        using var output = new ObservedResponseBody(() =>
            Assert.True(input.HasClearedPrefix, "Raw private bytes were still present as rejection began."));
        context.Request.Body = input;
        context.Response.Body = output;
        await IncognitoChatEndpoint.HandleAsync(context, (_, _) =>
            throw new InvalidOperationException("Unexpected dispatch."));
        Assert.Equal(400, context.Response.StatusCode);
        Assert.True(output.Wrote);
    }

    private sealed class ObservedRequestBody(string text) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        private Memory<byte> _firstRead;
        private int _firstReadLength;

        // Test the actual request buffer supplied by ReadAtLeastAsync while the response is in progress.
        internal bool HasClearedPrefix => _firstReadLength > 0
            && _firstRead.Span[.._firstReadLength].IndexOfAnyExcept((byte)0) == -1;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            if (_firstReadLength == 0 && read > 0)
            {
                _firstRead = buffer;
                _firstReadLength = read;
            }
            return read;
        }
    }

    private sealed class ObservedResponseBody(Action observe) : MemoryStream
    {
        internal bool Wrote { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            observe();
            Wrote = true;
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private static DefaultHttpContext Make(string? owner, string body)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        if (owner is not null) context.Items["PaRuXOwner"] = owner;
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Response.Body = new MemoryStream();
        return context;
    }
}
