using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TypeScriptSyntaxSessionTests
{
    private static string Success(int id, string source) => JsonSerializer.Serialize(new
    {
        schema = 2,
        id,
        status = "ok",
        sourceSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source))),
        declarations = Array.Empty<object>()
    });

    [Fact]
    public async Task A_single_channel_reads_buffered_replies_in_order_and_preserves_input()
    {
        const string first = "export type Alpha = number;";
        const string second = "export interface Beta {}";
        using var requests = new MemoryStream();
        using var responses = new MemoryStream(Encoding.UTF8.GetBytes(Success(1, first) + "\n" + Success(2, second) + "\n"));
        var client = new TypeScriptSyntaxSession(requests, responses);

        Assert.Equal("ok", (await client.ReadDeclarationsAsync(".mts", first, default)).Status);
        Assert.Equal("ok", (await client.ReadDeclarationsAsync(".cts", second, default)).Status);
        string[] lines = Encoding.UTF8.GetString(requests.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var one = JsonDocument.Parse(lines[0]);
        using var two = JsonDocument.Parse(lines[1]);
        Assert.Equal(1, one.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(first, one.RootElement.GetProperty("source").GetString());
        Assert.Equal(2, two.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(second, two.RootElement.GetProperty("source").GetString());
    }

    [Fact]
    public async Task A_fragmented_frame_keeps_its_delimiter_and_next_request()
    {
        const string first = "export type Foo = number;";
        const string second = "export type Bar = string;";
        using var output = new ChunkedSyntaxMemoryStream(
            Encoding.UTF8.GetBytes(Success(1, first) + "\n" + Success(2, second) + "\n"), 7);
        var client = new TypeScriptSyntaxSession(Stream.Null, output);
        Assert.Equal("ok", (await client.ReadDeclarationsAsync(".ts", first, default)).Status);
        Assert.Equal("ok", (await client.ReadDeclarationsAsync(".ts", second, default)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wrong_id_or_truncated_frame_retires_the_channel_without_another_request(bool truncated)
    {
        const string source = "let value: string;";
        using var requests = new MemoryStream();
        using var responses = new MemoryStream(Encoding.UTF8.GetBytes(truncated ? Success(1, source) : Success(2, source) + "\n"));
        var client = new TypeScriptSyntaxSession(requests, responses);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadDeclarationsAsync(".ts", source, default));
        long written = requests.Length;
        Assert.True(written > 0);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadDeclarationsAsync(".ts", source, default));
        Assert.Equal(written, requests.Length);
    }

    [Fact]
    public async Task Cancelling_after_the_write_retires_the_channel_without_consuming_a_later_reply()
    {
        const string source = "export type Pending = never;";
        using var requests = new MemoryStream();
        using var responses = new WaitingResponse();
        using var cancellation = new CancellationTokenSource();
        var client = new TypeScriptSyntaxSession(requests, responses);

        Task<TypeScriptSyntaxProtocol.Reply> pending = client.ReadDeclarationsAsync(".ts", source, cancellation.Token);
        await responses.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        long written = requests.Length;
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ReadDeclarationsAsync(".ts", source, default));
        Assert.Equal(written, requests.Length);
    }

    private sealed class WaitingResponse : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
