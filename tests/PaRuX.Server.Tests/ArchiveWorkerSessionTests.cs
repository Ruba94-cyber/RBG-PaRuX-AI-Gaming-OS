using System.Collections.Immutable;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkerSessionTests
{
    private static readonly byte[] Fixture = "opaque ordinary meeting fixture"u8.ToArray();

    [Fact]
    public async Task Admitted_request_roundtrips_exact_distinct_literal_and_nested_member_identities()
    {
        using var request = new MemoryStream(await Request());
        using var reply = new MemoryStream();
        var calls = 0;
        await ArchiveWorkerSession.RunAsync(request, reply, (body, _) =>
        {
            calls++;
            Assert.Equal(Fixture, body.ToArray());
            return ValueTask.FromResult(Document(
                Part("Literal meeting notes.", "bundle.zip!docs/minutes.txt"),
                Part("Nested meeting notes.", "bundle.zip", "docs/minutes.txt")));
        }, default);

        Assert.Equal(1, calls);
        var lease = new InertLease(reply.ToArray());
        var result = await new ArchiveWorkerAdmission().AdmitAsync(lease.Identity, lease, default);
        Assert.True(lease.Disposed);
        Assert.Equal(ArchiveWorkerAdmissionStatus.Published, result.Status);
        Assert.Equal(ArchiveWorkerStatus.Complete, result.WorkerStatus);
        Assert.Collection(result.Records,
            literal => Assert.Equal(new ArchiveWorkerText("bundle.zip!docs/minutes.txt", "Literal meeting notes."), literal),
            nested => Assert.Equal(new ArchiveWorkerText(
                new ArchiveWorkerMemberPath("bundle.zip", "docs/minutes.txt"), "Nested meeting notes."), nested));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Incomplete_or_overlong_transport_never_calls_projection_or_emits_reply(bool incomplete)
    {
        byte[] wire = await Request();
        wire = incomplete ? wire[..^1] : [.. wire, 0];
        using var request = new MemoryStream(wire);
        using var reply = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(
            () => ArchiveWorkerSession.RunAsync(request, reply, UnexpectedProjection, default));
        Assert.Equal(0, reply.Length);
    }

    [Fact]
    public async Task Canceled_projection_result_does_not_emit_a_reply()
    {
        using var request = new MemoryStream(await Request());
        using var reply = new MemoryStream();
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ArchiveWorkerSession.RunAsync(request, reply, (_, token) =>
            {
                Assert.Equal(stop.Token, token);
                stop.Cancel();
                return ValueTask.FromResult(Document(Part("Late meeting note.", "minutes.txt")));
            }, stop.Token));
        Assert.Equal(0, reply.Length);
    }

    [Fact]
    public async Task Projection_failure_has_no_fallback_or_raw_error_in_reply()
    {
        using var request = new MemoryStream(await Request());
        using var reply = new MemoryStream();
        await Assert.ThrowsAsync<IOException>(() => ArchiveWorkerSession.RunAsync(request, reply,
            (_, _) => ValueTask.FromException<ExtractedDocument>(new IOException("Projection unavailable.")), default));
        Assert.Equal(0, reply.Length);
    }

    private static ValueTask<ExtractedDocument> UnexpectedProjection(ReadOnlyMemory<byte> body, CancellationToken token) =>
        throw new InvalidOperationException("Projection should not start.");

    private static async Task<byte[]> Request()
    {
        using var stream = new MemoryStream();
        await ArchiveWorkerRequest.WriteAsync(stream, Fixture, default);
        return stream.ToArray();
    }

    private static ExtractedDocument Document(params DocumentSegment[] segments)
        => new("fixture.7z", DocumentTier.Structured, segments, false, null, "inert projection");

    private static DocumentSegment Part(string text, params string[] names)
        => new(text, new DocumentPosition { ArchiveMemberPath = ImmutableArray.Create(names) });

    private sealed class InertLease(byte[] output) : IArchiveWorkerLease
    {
        public Guid Identity { get; } = Guid.NewGuid();
        public Stream Output { get; } = new MemoryStream(output, writable: false);
        public bool Disposed { get; private set; }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => Task.FromResult(0);

        public Task StopAndDisposeAsync(bool stop, CancellationToken cancellationToken)
        {
            Assert.False(stop);
            Output.Dispose();
            Disposed = true;
            return Task.CompletedTask;
        }
    }
}
