using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WindowsMlCancellationDrainTests
{
    private static async Task<(bool Drained, string Command)> DrainAsync(
        string requestId,
        Action<Channel<WindowsMlGenAiWorkerEvent>> arrange)
    {
        Channel<WindowsMlGenAiWorkerEvent> channel = Channel.CreateUnbounded<WindowsMlGenAiWorkerEvent>();
        arrange(channel);

        await using var memory = new MemoryStream();
        await using var writer = new StreamWriter(memory, new UTF8Encoding(false), 1024, leaveOpen: true)
        {
            AutoFlush = false
        };
        MethodInfo method = typeof(WindowsMlGenAiLocalInferenceEngine).GetMethod(
            "TryCancelAndDrainAsync", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException("TryCancelAndDrainAsync");
        var task = (Task<bool>)method.Invoke(null, new object[] { requestId, writer, channel.Reader })!;
        bool drained = await task;
        await writer.FlushAsync();
        memory.Position = 0;
        using var reader = new StreamReader(memory, Encoding.UTF8, leaveOpen: true);
        return (drained, await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Cancel_command_is_request_scoped_and_pre_cancel_deltas_are_drained_not_replayed()
    {
        (bool drained, string command) = await DrainAsync("request-7", channel =>
        {
            channel.Writer.TryWrite(new WindowsMlGenAiWorkerEvent
            {
                ApiVersion = WindowsMlGenAiProtocol.WorkerApiVersion,
                Id = "request-7",
                Type = "delta",
                Content = "already-produced"
            });
            channel.Writer.TryWrite(new WindowsMlGenAiWorkerEvent
            {
                ApiVersion = WindowsMlGenAiProtocol.WorkerApiVersion,
                Id = "request-7",
                Type = "cancelled",
                PromptTokens = 50,
                GeneratedTokens = 3
            });
        });

        Assert.True(drained);
        string line = Assert.Single(command.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using JsonDocument json = JsonDocument.Parse(line);
        Assert.Equal(WindowsMlGenAiProtocol.WorkerApiVersion, json.RootElement.GetProperty("apiVersion").GetInt32());
        Assert.Equal("request-7", json.RootElement.GetProperty("id").GetString());
        Assert.Equal("cancel", json.RootElement.GetProperty("op").GetString());
        Assert.DoesNotContain("already-produced", command, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("done")]
    [InlineData("cancelled")]
    [InlineData("error")]
    public async Task Every_exact_request_terminal_restores_protocol_synchronization(string terminal)
    {
        (bool drained, _) = await DrainAsync("request-8", channel =>
        {
            channel.Writer.TryWrite(new WindowsMlGenAiWorkerEvent
            {
                ApiVersion = WindowsMlGenAiProtocol.WorkerApiVersion,
                Id = "request-8",
                Type = terminal,
                Error = terminal == "error" ? "cancel raced an upstream failure" : null
            });
        });

        Assert.True(drained);
    }

    [Fact]
    public async Task Wrong_request_terminal_is_never_accepted_as_a_successful_drain()
    {
        (bool drained, _) = await DrainAsync("request-9", channel =>
        {
            channel.Writer.TryWrite(new WindowsMlGenAiWorkerEvent
            {
                ApiVersion = WindowsMlGenAiProtocol.WorkerApiVersion,
                Id = "stale-request",
                Type = "cancelled"
            });
        });

        Assert.False(drained);
    }

    [Fact]
    public async Task Closed_event_channel_without_terminal_requires_worker_restart()
    {
        (bool drained, _) = await DrainAsync("request-10", channel => channel.Writer.TryComplete());

        Assert.False(drained);
    }

    [Theory]
    [InlineData("prompt_count", 16)]
    [InlineData("error", 0)]
    public async Task Flushed_count_cleanup_waits_for_exact_terminal_but_preserves_caller_cancellation(string type, int count)
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var events = Channel.CreateUnbounded<WindowsMlGenAiWorkerEvent>();
        var observed = new List<bool>();
        var pending = WindowsMlGenAiLocalInferenceEngine.ReadFlushedPromptCountAsync(
            "count-1", events.Reader, observed.Add, caller.Token);
        Assert.False(pending.IsCompleted);

        Assert.True(events.Writer.TryWrite(CountEvent("count-1", type, count)));
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(caller.Token, failure.CancellationToken);
        Assert.True(Assert.Single(observed));
        Assert.False(events.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData("COUNT-1", "prompt_count", 4)]
    [InlineData("count-1", "prompt_count", 0)]
    [InlineData("count-1", "prompt_count", -1)]
    [InlineData("count-1", "done", 4)]
    [InlineData("count-1", "cancelled", 4)]
    [InlineData("count-1", "delta", 4)]
    public async Task Invalid_first_count_terminal_requires_reset_even_with_valid_later_frame(string id, string type, int count)
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var events = Channel.CreateUnbounded<WindowsMlGenAiWorkerEvent>();
        Assert.True(events.Writer.TryWrite(CountEvent(id, type, count)));
        Assert.True(events.Writer.TryWrite(CountEvent("count-1", "prompt_count", 16)));
        var observed = new List<bool>();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsMlGenAiLocalInferenceEngine.ReadFlushedPromptCountAsync(
                "count-1", events.Reader, observed.Add, caller.Token));
        Assert.Equal(caller.Token, failure.CancellationToken);
        Assert.Empty(observed);
        Assert.True(events.Reader.TryRead(out var later));
        Assert.Equal(16, later.PromptTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closed_or_expired_count_cleanup_requires_reset_and_preserves_original_cancellation(bool closed)
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var events = Channel.CreateUnbounded<WindowsMlGenAiWorkerEvent>();
        if (closed) events.Writer.Complete(new IOException("fixture pipe closed"));
        var observed = new List<bool>();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsMlGenAiLocalInferenceEngine.ReadFlushedPromptCountAsync(
                "count-1", events.Reader, observed.Add, caller.Token, TimeSpan.FromMilliseconds(10)));
        Assert.Equal(caller.Token, failure.CancellationToken);
        Assert.Empty(observed);
    }

    [Fact]
    public async Task Count_cleanup_uses_the_terminal_already_consumed_when_cancellation_races_the_read()
    {
        using var caller = new CancellationTokenSource();
        var events = new CancelOnRead(CountEvent("count-1", "prompt_count", 16), caller);
        var observed = new List<bool>();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsMlGenAiLocalInferenceEngine.ReadFlushedPromptCountAsync(
                "count-1", events, observed.Add, caller.Token));
        Assert.Equal(caller.Token, failure.CancellationToken);
        Assert.True(Assert.Single(observed));
        Assert.Equal(1, events.Reads);
    }

    [Fact]
    public async Task Uncancelled_count_still_returns_the_exact_positive_result_or_declared_error()
    {
        var events = Channel.CreateUnbounded<WindowsMlGenAiWorkerEvent>();
        Assert.True(events.Writer.TryWrite(CountEvent("count-1", "prompt_count", 16)));
        Assert.True(events.Writer.TryWrite(CountEvent("count-2", "error", 0)));
        var observed = new List<bool>();

        Assert.Equal(16, await WindowsMlGenAiLocalInferenceEngine.ReadFlushedPromptCountAsync(
            "count-1", events.Reader, observed.Add, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WindowsMlGenAiLocalInferenceEngine.ReadFlushedPromptCountAsync(
                "count-2", events.Reader, observed.Add, CancellationToken.None));
        Assert.Equal(new[] { false, false }, observed);
    }

    [Theory]
    [InlineData("count-1", true)]
    [InlineData("foreign", false)]
    [InlineData("COUNT-1", false)]
    public async Task Parsed_exact_count_terminal_still_requires_the_ordinal_request_id(string wireId, bool expected)
    {
        var events = Channel.CreateUnbounded<WindowsMlGenAiWorkerEvent>();
        var observations = new List<bool>();
        WindowsMlGenAiWorkerEvent parsed = WindowsMlGenAiProtocol.ParseWorkerEvent(
            $$"""{"apiVersion":4,"id":"{{wireId}}","type":"prompt_count","promptTokens":16,"error":null}""",
            allowOptionalCompletionUsage: true);
        Assert.True(events.Writer.TryWrite(parsed));
        if (expected)
        {
            Assert.Equal(16, await WindowsMlGenAiLocalInferenceEngine.ReadFlushedPromptCountAsync(
                "count-1", events.Reader, observations.Add, CancellationToken.None));
            Assert.False(Assert.Single(observations));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => WindowsMlGenAiLocalInferenceEngine.ReadFlushedPromptCountAsync(
                "count-1", events.Reader, observations.Add, CancellationToken.None));
            Assert.Empty(observations);
        }
    }

    [Fact]
    public async Task Rejected_count_terminal_cannot_mark_cancelled_count_synchronized()
    {
        var events = Channel.CreateUnbounded<WindowsMlGenAiWorkerEvent>();
        var observations = new List<bool>();
        Assert.Throws<InvalidDataException>(() => events.Writer.TryWrite(WindowsMlGenAiProtocol.ParseWorkerEvent(
            """{"apiVersion":4,"id":"count-1","type":"prompt_count","promptTokens":8,"promptTokens":16}""",
            allowOptionalCompletionUsage: true)));
        events.Writer.Complete(new IOException("synthetic invalid event"));
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsMlGenAiLocalInferenceEngine.ReadFlushedPromptCountAsync(
                "count-1", events.Reader, observations.Add, caller.Token));
        Assert.Equal(caller.Token, failure.CancellationToken);
        Assert.Empty(observations);
    }

    private sealed class CancelOnRead(WindowsMlGenAiWorkerEvent terminal, CancellationTokenSource caller)
        : ChannelReader<WindowsMlGenAiWorkerEvent>
    {
        public int Reads { get; private set; }

        public override ValueTask<WindowsMlGenAiWorkerEvent> ReadAsync(CancellationToken cancellationToken = default)
        {
            ++Reads;
            caller.Cancel();
            return ValueTask.FromResult(terminal);
        }

        public override bool TryRead(out WindowsMlGenAiWorkerEvent item) => throw new NotSupportedException();
        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static WindowsMlGenAiWorkerEvent CountEvent(string id, string type, int count) => new()
    {
        ApiVersion = WindowsMlGenAiProtocol.WorkerApiVersion,
        Id = id,
        Type = type,
        PromptTokens = count
    };
}
