using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WindowsMlGenerationDisposalTests
{
    [Theory]
    [InlineData("current", "cancelled", true)]
    [InlineData("current", "done", true)]
    [InlineData("older", "cancelled", false)]
    [InlineData("current", "prompt_count", false)]
    [InlineData("current", null, false)]
    public async Task Early_disposal_cancels_the_exact_flushed_generation_and_requires_its_terminal(
        string terminalId, string? terminalType, bool warm)
    {
        await using var fixture = new Fixture();
        fixture.Add("current", "delta", "visible");
        await using (var stream = fixture.Read().GetAsyncEnumerator())
        {
            Assert.True(await stream.MoveNextAsync());
            Assert.Equal("visible", stream.Current.Content);
            fixture.Add("current", "delta", "must not replay");
            if (terminalType is not null) fixture.Add(terminalId, terminalType);
            else fixture.Events.Writer.Complete();
        }

        Assert.Equal(warm ? new[] { true } : Array.Empty<bool>(), fixture.Synchronizations);
        Assert.Equal(warm ? 0 : 1, fixture.Errors.Count);
        fixture.AssertOnlyCancelCommand();
    }

    [Theory]
    [InlineData("delta")]
    [InlineData("error")]
    [InlineData("cancelled")]
    [InlineData("done")]
    public async Task Cancellation_before_the_next_read_exposes_none_of_the_pending_frames(string queuedType)
    {
        using var caller = new CancellationTokenSource();
        await using var fixture = new Fixture();
        fixture.Add("current", "delta", "visible");
        await using var stream = fixture.Read(caller.Token).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        fixture.Add("current", queuedType, "must not replay");
        if (queuedType == "delta") fixture.Add("current", "cancelled");

        caller.Cancel();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.MoveNextAsync());
        Assert.Equal(caller.Token, failure.CancellationToken);
        Assert.True(Assert.Single(fixture.Synchronizations));
        Assert.Empty(fixture.Errors);
        fixture.AssertOnlyCancelCommand();
    }

    [Fact]
    public async Task An_exact_abandoned_terminal_leaves_the_same_transport_ready_for_a_distinct_request()
    {
        await using var fixture = new Fixture();
        fixture.Add("current", "delta", "visible");
        await using (var stream = fixture.Read().GetAsyncEnumerator())
        {
            Assert.True(await stream.MoveNextAsync());
            fixture.Add("current", "delta", "never replay");
            fixture.Add("current", "cancelled");
        }
        Assert.True(Assert.Single(fixture.Synchronizations));
        Assert.False(fixture.Events.Reader.TryRead(out _));

        fixture.Add("next", "delta", "new answer");
        fixture.Add("next", "done");
        await using var next = fixture.Read(requestId: "next").GetAsyncEnumerator();
        Assert.True(await next.MoveNextAsync());
        Assert.Equal("new answer", next.Current.Content);
        Assert.True(await next.MoveNextAsync());
        Assert.True(next.Current.Completed);
        Assert.False(await next.MoveNextAsync());

        Assert.Equal(new[] { true, false }, fixture.Synchronizations);
        Assert.Empty(fixture.Errors);
        fixture.AssertOnlyCancelCommand();
    }

    [Fact]
    public async Task Failed_cancel_write_does_not_authorize_reuse_even_with_a_queued_terminal()
    {
        await using var fixture = new Fixture(failWrites: true);
        fixture.Add("current", "delta", "visible");
        await using (var stream = fixture.Read().GetAsyncEnumerator())
        {
            Assert.True(await stream.MoveNextAsync());
            fixture.Add("current", "cancelled");
        }

        Assert.Empty(fixture.Synchronizations);
        Assert.Single(fixture.Errors);
        Assert.Empty(fixture.Output.ToArray());
    }

    [Fact]
    public async Task A_normal_exact_terminal_preserves_completion_and_needs_no_cancel_command()
    {
        await using var fixture = new Fixture();
        fixture.Add("current", "delta", "visible");
        fixture.Add("current", "done");
        await using var stream = fixture.Read().GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal("visible", stream.Current.Content);
        Assert.True(await stream.MoveNextAsync());
        Assert.True(stream.Current.Completed);
        Assert.NotNull(stream.Current.OwnedUsage);
        Assert.False(await stream.MoveNextAsync());

        Assert.False(Assert.Single(fixture.Synchronizations));
        Assert.Empty(fixture.Errors);
        Assert.Empty(fixture.Output.ToArray());
    }

    private sealed class Fixture : System.IAsyncDisposable
    {
        internal readonly Channel<WindowsMlGenAiWorkerEvent> Events =
            Channel.CreateUnbounded<WindowsMlGenAiWorkerEvent>();
        internal readonly MemoryStream Output = new();
        internal readonly StreamWriter Input;
        internal readonly List<bool> Synchronizations = new();
        internal readonly List<string> Errors = new();
        internal Fixture(bool failWrites = false) => Input = failWrites
            ? new FailedWriter(Output) : new StreamWriter(Output, new UTF8Encoding(false), leaveOpen: true);

        private sealed class FailedWriter(Stream output) : StreamWriter(output, new UTF8Encoding(false), leaveOpen: true)
        {
            public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) =>
                Task.FromException(new IOException("Synthetic broken writer."));
        }

        internal IAsyncEnumerable<LocalInferenceChunk> Read(CancellationToken caller = default, string requestId = "current") =>
            WindowsMlGenAiLocalInferenceEngine.ReadFlushedGenerationAsync(
                requestId, Input, Events.Reader, 128, Synchronizations.Add, Errors.Add, caller);

        internal void Add(string id, string type, string? content = null) =>
            Assert.True(Events.Writer.TryWrite(new WindowsMlGenAiWorkerEvent
            {
                ApiVersion = WindowsMlGenAiProtocol.WorkerApiVersion,
                Id = id,
                Type = type,
                Content = content,
                PromptTokens = 12,
                GeneratedTokens = 4,
                HasExactCompletionCounters = type == "done"
            }));

        internal void AssertOnlyCancelCommand()
        {
            string line = Assert.Single(Encoding.UTF8.GetString(Output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
            using JsonDocument document = JsonDocument.Parse(line);
            Assert.Equal("current", document.RootElement.GetProperty("id").GetString());
            Assert.Equal("cancel", document.RootElement.GetProperty("op").GetString());
        }

        public async ValueTask DisposeAsync()
        {
            await Input.DisposeAsync();
            Output.Dispose();
        }
    }
}
