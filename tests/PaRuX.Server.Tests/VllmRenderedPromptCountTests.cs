using System.Net;
using System.Net.Http;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VllmRenderedPromptCountTests
{
    [Theory]
    [InlineData(200, null, 0, 3)]
    [InlineData(206, "bytes 0-19/120", 0, null)]
    [InlineData(202, null, 0, null)]
    [InlineData(200, "bytes 0-19/120", 0, null)]
    [InlineData(200, "unparseable", 0, null)]
    [InlineData(200, null, 3, null)]
    [InlineData(200, null, -3, null)]
    public async Task Only_a_whole_HTTP_200_body_can_supply_exact_render_tokens(
        int status, string? contentRange, int lengthOffset, int? expected)
    {
        byte[] bytes = """{"token_ids":[1,2,3]}"""u8.ToArray();
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new ByteArrayContent(bytes)
        };
        response.Content.Headers.ContentLength = bytes.Length + lengthOffset;
        if (contentRange is not null)
            Assert.True(response.Content.Headers.TryAddWithoutValidation("Content-Range", contentRange));
        Assert.Equal(expected, await VllmRenderedPromptCount.TryReadResponseAsync(response, "sample", 4096, default));
    }

    [Theory]
    [InlineData("""{"token_ids":[100,200,300,0]}""", 4)]
    [InlineData("""{"token_ids":[0,0],"model":"sample","error":null}""", 2)]
    [InlineData("""{"token_ids":[22],"model":"sample","extension":{"Model":"different","Error":true}}""", 1)]
    [InlineData("""{"token_ids":[22],"model":"\uD800"}""", null)]
    [InlineData("""{"token_ids":[22],"model":"sample","Model":"different"}""", null)]
    [InlineData("""{"token_ids":[22],"Model":"sample"}""", null)]
    [InlineData("""{"token_ids":[22],"Error":{"message":"Request refused"}}""", null)]
    [InlineData("""{"token_ids":[22],"error":null,"Error":null}""", null)]
    [InlineData("""{"token_ids":[22],"Token_Ids":[11,12]}""", null)]
    [InlineData("""{"Token_Ids":[22]}""", null)]
    [InlineData("""{"token_ids":[22],"model":"SAMPLE"}""", null)]
    [InlineData("""{"token_ids":[22],"model":"different"}""", null)]
    [InlineData("""{"token_ids":[22],"model":null}""", null)]
    [InlineData("""{"token_ids":[22],"model":2}""", null)]
    [InlineData("""{"token_ids":[22],"model":"sample","model":"different"}""", null)]
    [InlineData("""{"token_ids":[22],"error":{"message":"Request refused"}}""", null)]
    [InlineData("""{"token_ids":[22],"error":false}""", null)]
    [InlineData("""{"token_ids":[22],"error":null,"error":null}""", null)]
    [InlineData("""{"token_ids":[22.0]}""", null)]
    [InlineData("""{"token_ids":[-1]}""", null)]
    [InlineData("""{"token_ids":[2147483648]}""", null)]
    [InlineData("""{"token_ids":[]}""", null)]
    [InlineData("""{"token_ids":[1],"token_ids":[2]}""", null)]
    [InlineData("""{"count":3}""", null)]
    [InlineData("""{"token_ids":[22]""", null)]
    public void Render_count_is_exact_only_for_a_successful_consistent_receipt(string body, int? expected)
    {
        Assert.Equal(expected, VllmRenderedPromptCount.TryRead(Encoding.UTF8.GetBytes(body), "sample", default));
    }

    [Fact]
    public void Oversize_token_id_array_is_not_converted_to_an_exact_count()
    {
        string body = "{\"token_ids\":[" + string.Concat(Enumerable.Repeat("0,", 131_072)) + "0]}";
        Assert.Null(VllmRenderedPromptCount.TryRead(Encoding.UTF8.GetBytes(body), "sample", default));
    }

    [Fact]
    public void Cancelled_render_parse_is_not_published_as_a_count()
    {
        Assert.Throws<OperationCanceledException>(() =>
            VllmRenderedPromptCount.TryRead("""{"token_ids":[1]}"""u8.ToArray(), "sample", new CancellationToken(true)));
    }
}
