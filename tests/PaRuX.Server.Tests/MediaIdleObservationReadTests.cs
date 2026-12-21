using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaIdleObservationReadTests
{
    private static readonly WorkflowQueueIdentity A = new(new Uri("http://127.0.0.1:23410/"), "fixture-owner-a", 11, 100, 101, "fixture-image", "fixture-bootstrap");
    // Deliberately reuse the loopback endpoint. A new pid/start/token is still a new Core.
    private static readonly WorkflowQueueIdentity B = A with { ProcessId = 12, ProcessStartUtcTicks = 110, BootstrapUtcTicks = 111, OwnerToken = "fixture-owner-b" };
    private static readonly string Body = "{\"state\":\"idle\",\"observationScope\":\"98dcee7e-96dd-4602-9690-8871490671d1\",\"serverMessage\":\"ignored\"}";

    [Fact]
    public async Task Missing_or_replaced_peer_cannot_dispatch_or_retry()
    {
        WorkflowQueueIdentity? current = null;
        int creates = 0, sends = 0;
        HttpClient Factory(WorkflowQueueIdentity exact)
        {
            Assert.Equal(A, exact);
            creates++;
            current = B;
            return new(new Handler((_, _) => { sends++; return Reply(); }));
        }

        Assert.Null(await MediaIdleObservationRead.ReadAsync(() => current, Factory, default));
        Assert.Equal(0, creates);
        current = A;
        Assert.Null(await MediaIdleObservationRead.ReadAsync(() => current, Factory, default));
        Assert.Equal(1, creates);
        Assert.Equal(0, sends);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MediaIdleObservationRead.ReadAsync(() => current, Factory, new CancellationToken(true)));
        Assert.Equal(1, creates);
    }

    [Fact]
    public async Task A_replaced_peer_during_body_cannot_publish_but_next_read_can_capture_the_new_Core()
    {
        WorkflowQueueIdentity? current = A;
        List<WorkflowQueueIdentity> targets = [];
        HttpClient Factory(WorkflowQueueIdentity exact)
        {
            targets.Add(exact);
            return new(new Handler((request, _) =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/api/v1/media/idle-release", request.RequestUri!.PathAndQuery);
                Assert.Equal(exact.Endpoint.Port, request.RequestUri.Port);
                Assert.Equal(exact.OwnerToken, Assert.Single(request.Headers.GetValues("X-PaRuX-Token")));
                Assert.True(request.Headers.CacheControl?.NoStore == true);
                return exact == A
                    ? Reply(content: new StreamContent(new DuringRead(() => current = B)))
                    : Reply();
            }));
        }

        Assert.Null(await MediaIdleObservationRead.ReadAsync(() => current, Factory, default));
        Assert.Equal(new[] { A }, targets);
        var receipt = Assert.IsType<MediaIdleStatusReceipt>(
            await MediaIdleObservationRead.ReadAsync(() => current, Factory, default));
        Assert.Equal(new[] { A, B }, targets);
        Assert.Equal("idle", receipt.ForCurrent(() => current)?.State);
        current = A;
        Assert.Null(receipt.ForCurrent(() => current));
    }

    [Theory]
    [InlineData("partial-status")]
    [InlineData("partial-content")]
    [InlineData("no-no-store")]
    [InlineData("encoded")]
    [InlineData("wrong-type")]
    [InlineData("short-declaration")]
    [InlineData("long-declaration")]
    [InlineData("duplicated-declaration")]
    [InlineData("too-large")]
    [InlineData("truncated")]
    [InlineData("missing-scope")]
    [InlineData("duplicate-state")]
    public async Task Cached_partial_malformed_or_oversized_receipts_are_never_evidence(string fault)
    {
        string json = fault switch
        {
            "too-large" => Body + new string(' ', 8192),
            "truncated" => Body[..^1],
            "missing-scope" => "{\"state\":\"idle\"}",
            "duplicate-state" => "{\"state\":\"armed\"," + Body[1..],
            _ => Body
        };
        var response = Reply(fault == "partial-status" ? HttpStatusCode.PartialContent : HttpStatusCode.OK, new StringContent(json, Encoding.UTF8, "application/json"));
        switch (fault)
        {
            case "partial-content": response.Content.Headers.ContentRange = new(0, 5, 99); break;
            case "no-no-store": response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromMinutes(1) }; break;
            case "encoded": response.Content.Headers.ContentEncoding.Add("gzip"); break;
            case "wrong-type": response.Content.Headers.ContentType = new("text/plain"); break;
            case "short-declaration": response.Content.Headers.ContentLength = Encoding.UTF8.GetByteCount(Body) - 1; break;
            case "long-declaration": response.Content.Headers.ContentLength = Encoding.UTF8.GetByteCount(Body) + 1; break;
            case "duplicated-declaration":
                response.Content.Headers.TryAddWithoutValidation("Content-Length", new[] { "90", "90" }); break;
        }

        if (fault is "truncated" or "duplicate-state")
            await Assert.ThrowsAsync<JsonException>(() => MediaIdleObservationRead.ReadAsync(() => A, _ => new(new Handler((_, _) => response)), default));
        else
            Assert.Null(await MediaIdleObservationRead.ReadAsync(() => A, _ => new(new Handler((_, _) => response)), default));
    }

    private static HttpResponseMessage Reply(HttpStatusCode code = HttpStatusCode.OK, HttpContent? content = null)
    {
        var response = new HttpResponseMessage(code) { Content = content ?? new StringContent(Body, Encoding.UTF8, "application/json") };
        response.Content.Headers.ContentType = new("application/json");
        response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request, cancellationToken));
    }

    private sealed class DuringRead(Action mark) : MemoryStream(Encoding.UTF8.GetBytes(Body), writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            mark();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
