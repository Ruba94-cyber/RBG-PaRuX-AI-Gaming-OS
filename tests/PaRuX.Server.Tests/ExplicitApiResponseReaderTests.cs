using System.Net;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExplicitApiResponseReaderTests
{
    [Fact]
    public async Task ReadsOpenAiCompatibleText()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Hello!\"}}]}",
                Encoding.UTF8, "application/json")
        };
        Assert.Equal("Hello!", await ExplicitApiResponseReader.ReadTextAsync(
            response, CancellationToken.None));
    }

    [Theory]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2}")]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2,\"total_tokens\":6}")]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2,\"total_tokens\":6,\"details\":{\"prompt_tokens\":9}}")]
    public async Task ExactReportKeepsTextAndCounts(string usageMember)
    {
        var completion = await ParseCompletionAsync(usageMember);
        Assert.Equal("retained", completion.Text);
        Assert.Equal(new ExplicitApiResponseReader.Usage(4, 2), completion.Usage);
    }

    [Theory]
    [InlineData("\"usage\":null,\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2}")]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2},\"\\u0075sage\":{\"prompt_tokens\":4,\"completion_tokens\":2}")]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"prompt_tokens\":4,\"completion_tokens\":2}")]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":1,\"completion_tokens\":2}")]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2,\"total_tokens\":6,\"total_tokens\":6}")]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2,\"total_tokens\":5}")]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2,\"total_tokens\":null}")]
    [InlineData("\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2,\"total_tokens\":6.0}")]
    [InlineData("\"usage\":{\"prompt_tokens\":9223372036854775807,\"completion_tokens\":1,\"total_tokens\":9223372036854775807}")]
    public async Task AmbiguousReportKeepsTextButWithholdsCounts(string usageMember)
    {
        var completion = await ParseCompletionAsync(usageMember);
        Assert.Equal("retained", completion.Text);
        Assert.Null(completion.Usage);
    }

    [Theory]
    [InlineData("retained", false)]
    [InlineData(" \t", false)]
    [InlineData("", true)]
    public async Task ZeroCompletionCountIsExactOnlyForEmptyText(string text, bool admitsUsage)
    {
        var completion = await ParseCompletionAsync(
            "\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":0,\"total_tokens\":4}", text);
        Assert.Equal(text, completion.Text);
        Assert.Equal(admitsUsage ? new ExplicitApiResponseReader.Usage(4, 0) : null, completion.Usage);
    }

    private static async Task<ExplicitApiResponseReader.Completion> ParseCompletionAsync(string usageMember, string text = "retained")
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[{\"message\":{\"content\":"
                + System.Text.Json.JsonSerializer.Serialize(text) + "}}]," + usageMember + "}")
        };
        return await ExplicitApiResponseReader.ReadCompletionAsync(response, CancellationToken.None);
    }

    [Theory]
    [InlineData("""{"message":{"content":"other"},"message":{"content":"retained"}}""", false)]
    [InlineData("""{"Message":{"content":"other"},"message":{"content":"retained"}}""", false)]
    [InlineData("""{"message":{"content":"other","content":"retained"}}""", false)]
    [InlineData("""{"message":{"Content":"other","content":"retained"}}""", false)]
    [InlineData("""{"message":{"content":"retained","extra":{"Content":"other"}}}""", true)]
    public async Task ExactPaidUsageRequiresUnambiguousOutputMembers(string choice, bool exact)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"model\":\"fixture\",\"choices\":[" + choice
                + "],\"usage\":{\"prompt_tokens\":4,\"completion_tokens\":2}}")
        };
        var completion = await ExplicitApiResponseReader.ReadCompletionAsync(response, CancellationToken.None, "fixture");
        Assert.Equal("retained", completion.Text);
        Assert.Equal(exact ? new ExplicitApiResponseReader.Usage(4, 2) : null, completion.Usage);
    }

    [Fact]
    public async Task RejectsMissingTextCompletion()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[]}")
        };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ExplicitApiResponseReader.ReadTextAsync(response, CancellationToken.None));
    }

    [Fact]
    public async Task MalformedJsonIsRejectedWithoutEchoingResponse()
    {
        const string sensitive = "private-prompt-data";
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{not-json " + sensitive)
        };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ExplicitApiResponseReader.ReadTextAsync(response, CancellationToken.None));
        Assert.DoesNotContain(sensitive, error.Message);
    }

    [Fact]
    public async Task SuccessfulHttpWithProviderErrorIsRejected()
    {
        const string sensitive = "private-provider-error";
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"error\":{\"message\":\"" + sensitive + "\"}}",
                Encoding.UTF8, "application/json")
        };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ExplicitApiResponseReader.ReadTextAsync(response, CancellationToken.None));
        Assert.DoesNotContain(sensitive, error.Message);
    }

    [Fact]
    public async Task MissingResponseBodyIsRejected()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ExplicitApiResponseReader.ReadTextAsync(response, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsOversizedResponseBeforeParsing()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[ExplicitApiResponseReader.MaxResponseBytes + 1])
        };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ExplicitApiResponseReader.ReadTextAsync(response, CancellationToken.None));
    }
}
