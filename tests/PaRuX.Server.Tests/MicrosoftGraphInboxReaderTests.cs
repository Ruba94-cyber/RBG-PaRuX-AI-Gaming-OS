using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MicrosoftGraphInboxReaderTests
{
    private static readonly GraphInboxOwnerApproval Owner = new(
        Guid.Parse("10000000-1000-1000-1000-100000000001"),
        Guid.Parse("20000000-2000-2000-2000-200000000002"));
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private const string FixtureBearer = "synthetic-graph-fixture-only";

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Fixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls++;
            return send(req, ct);
        }
    }

    private sealed class Grants(Func<GraphInboxOwnerApproval, CancellationToken, ValueTask<MicrosoftGraphInboxGrant?>> acquire)
        : IMicrosoftGraphInboxGrantSource
    {
        public ValueTask<MicrosoftGraphInboxGrant?> AcquireAsync(GraphInboxOwnerApproval approval, CancellationToken ct) =>
            acquire(approval, ct);
    }

    private static MicrosoftGraphInboxGrant Grant(Guid? tenant = null, Guid? account = null,
        bool ownerAuthorized = true, bool delegated = true,
        string audience = MicrosoftGraphInboxGrant.GlobalAudience,
        string scope = MicrosoftGraphInboxGrant.BasicScope,
        DateTimeOffset? expires = null, string? bearer = FixtureBearer) =>
        new(tenant ?? Owner.TenantId, account ?? Owner.AccountObjectId, ownerAuthorized, delegated,
            audience, scope, expires ?? Now.AddMinutes(1), bearer);

    private static Grants From(MicrosoftGraphInboxGrant? grant) =>
        new((actual, _) =>
        {
            Assert.Equal(Owner, actual);
            return ValueTask.FromResult(grant);
        });

    private static HttpResponseMessage Reply(string payload, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    [Fact]
    public void Production_transport_respects_system_proxy_and_ordinary_tls_without_redirects_or_credentials()
    {
        // Inspect construction only. Do not send a request through this handler.
        using var transport = MicrosoftGraphInboxReader.CreateGlobalTransport();
        Assert.False(transport.AllowAutoRedirect);
        Assert.False(transport.UseCookies);
        Assert.True(transport.UseProxy);
        Assert.Null(transport.Proxy);
        Assert.Null(transport.Credentials);
        Assert.Null(transport.DefaultProxyCredentials);
        Assert.Null(transport.SslOptions.RemoteCertificateValidationCallback);
        Assert.Equal(DecompressionMethods.None, transport.AutomaticDecompression);
        Assert.Equal(TimeSpan.FromSeconds(5), transport.ConnectTimeout);
        Assert.Equal(16, transport.MaxResponseHeadersLength);
        using var reader = MicrosoftGraphInboxReader.CreateGlobal(From(null));
    }

    [Theory]
    [InlineData("method")]
    [InlineData("host")]
    [InlineData("other-folder")]
    [InlineData("query")]
    [InlineData("host-header")]
    [InlineData("body")]
    [InlineData("existing-credential")]
    public void GrantAttachesOnlyToTheExactUnusedInboxRequest(string change)
    {
        const string inbox =
            "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages?$top=25&$select=id,subject,receivedDateTime";
        string destination = change switch
        {
            "host" => inbox.Replace("graph.microsoft.com", "fixture.invalid"),
            "other-folder" => inbox.Replace("/inbox/", "/archive/"),
            "query" => inbox.Replace("$top=25", "$top=26"),
            _ => inbox
        };
        // Deliberately never send these inert request objects.
        using var request = new HttpRequestMessage(change == "method" ? HttpMethod.Head : HttpMethod.Get, destination);
        if (change == "host-header") request.Headers.Host = "fixture.invalid";
        if (change == "body") request.Content = new StringContent("synthetic-body");
        if (change == "existing-credential") request.Headers.Authorization = new AuthenticationHeaderValue("Basic", "synthetic");

        Assert.False(Grant().TryApply(request, Owner, Now));
        if (change == "existing-credential")
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
        else Assert.Null(request.Headers.Authorization);

        using var valid = new HttpRequestMessage(HttpMethod.Get, inbox);
        Assert.True(Grant().TryApply(valid, Owner, Now));
        Assert.Equal("Bearer", valid.Headers.Authorization?.Scheme);
    }

    [Fact]
    public async Task Inbox_reads_one_exact_projected_page_without_retaining_body_addresses_links_or_tokens()
    {
        const string payload = """
            {
              "@odata.nextLink": "https://next-link.invalid/secret-cursor",
              "@odata.context": "unused-context",
              "value": [
                {"id":"opaque-fixture-id","subject":"M\u202Eail\u0000 metadata",
                 "receivedDateTime":"2026-11-30T12:15:00+02:00",
                 "body":"unrequested-body","attachments":["unrequested-attachment"],
                 "sender":"unrequested-address","webLink":"unrequested-url"}
              ]
            }
            """;
        var fixture = new Fixture((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages?$top=25&$select=id,subject,receivedDateTime",
                request.RequestUri!.OriginalString);
            Assert.Null(request.Content);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal(FixtureBearer, request.Headers.Authorization.Parameter);
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            return Task.FromResult(Reply(payload));
        });
        var grant = Grant();
        using var reader = new MicrosoftGraphInboxReader(From(grant), fixture, new FixedClock());
        var result = await reader.ReadAsync(Owner, CancellationToken.None);

        Assert.Equal(GraphInboxReadStatus.Success, result.Status);
        Assert.True(result.HasMore);
        Assert.Equal(1, fixture.Calls);
        Assert.Equal(new GraphInboxProvenance("microsoft-graph-global-v1", "inbox"), result.Provenance);
        Assert.Equal(new GraphInboxMessage("opaque-fixture-id", "Mail metadata",
            new DateTimeOffset(2026, 11, 30, 10, 15, 0, TimeSpan.Zero)), Assert.Single(result.Messages));
        string visible = JsonSerializer.Serialize(result);
        foreach (string forbidden in new[] { "secret-cursor", "unused-context", "unrequested-", FixtureBearer, Owner.TenantId.ToString() })
            Assert.DoesNotContain(forbidden, visible);
        Assert.DoesNotContain(FixtureBearer, grant.ToString());
        Assert.DoesNotContain("Mail metadata", Assert.Single(result.Messages).ToString());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("tenant")]
    [InlineData("account")]
    [InlineData("no-consent")]
    [InlineData("application")]
    [InlineData("wrong-audience")]
    [InlineData("broader-scope")]
    [InlineData("expired")]
    [InlineData("unsafe-token")]
    [InlineData("absent-token")]
    public async Task Grant_must_attest_exact_owner_tenant_subject_delegation_and_scope(string reason)
    {
        MicrosoftGraphInboxGrant? grant = reason switch
        {
            "none" => null,
            "tenant" => Grant(tenant: Guid.NewGuid()),
            "account" => Grant(account: Guid.NewGuid()),
            "no-consent" => Grant(ownerAuthorized: false),
            "application" => Grant(delegated: false),
            "wrong-audience" => Grant(audience: "https://graph.microsoft.us/"),
            "broader-scope" => Grant(scope: "Mail.ReadBasic Mail.ReadWrite"),
            "expired" => Grant(expires: Now),
            "absent-token" => Grant(bearer: null),
            _ => Grant(bearer: FixtureBearer + "\r\n")
        };
        var fixture = new Fixture((_, _) => throw new InvalidOperationException("No contact allowed"));
        using var reader = new MicrosoftGraphInboxReader(From(grant), fixture, new FixedClock());
        var result = await reader.ReadAsync(Owner, CancellationToken.None);
        Assert.Equal(GraphInboxReadStatus.GrantRequired, result.Status);
        Assert.Empty(result.Messages);
        Assert.Equal(0, fixture.Calls);
    }

    [Fact]
    public async Task Grant_source_errors_return_only_a_status_and_never_contact_transport()
    {
        var grants = new Grants((_, _) => throw new InvalidOperationException(FixtureBearer));
        var fixture = new Fixture((_, _) => throw new InvalidOperationException("No contact allowed"));
        using var reader = new MicrosoftGraphInboxReader(grants, fixture, new FixedClock());
        var result = await reader.ReadAsync(Owner, CancellationToken.None);
        Assert.Equal(GraphInboxReadStatus.GrantRequired, result.Status);
        Assert.DoesNotContain(FixtureBearer, JsonSerializer.Serialize(result));
        Assert.Equal(0, fixture.Calls);
    }

    [Theory]
    [InlineData(301, (int)GraphInboxReadStatus.InvalidResponse)]
    [InlineData(307, (int)GraphInboxReadStatus.InvalidResponse)]
    [InlineData(401, (int)GraphInboxReadStatus.AccessRefused)]
    [InlineData(403, (int)GraphInboxReadStatus.AccessRefused)]
    [InlineData(429, (int)GraphInboxReadStatus.Throttled)]
    [InlineData(503, (int)GraphInboxReadStatus.Unavailable)]
    public async Task Redirects_and_error_payloads_are_never_followed_or_returned(int status, int expected)
    {
        var fixture = new Fixture((_, _) =>
        {
            var response = Reply("opaque-private-fixture-" + FixtureBearer, (HttpStatusCode)status);
            response.Headers.Location = new Uri("https://redirect.invalid/opaque-location");
            return Task.FromResult(response);
        });
        using var reader = new MicrosoftGraphInboxReader(From(Grant()), fixture, new FixedClock());
        var result = await reader.ReadAsync(Owner, CancellationToken.None);
        Assert.Equal((GraphInboxReadStatus)expected, result.Status);
        Assert.Equal(1, fixture.Calls);
        Assert.Empty(result.Messages);
        Assert.False(result.HasMore);
        string visible = JsonSerializer.Serialize(result);
        Assert.DoesNotContain(FixtureBearer, visible);
        Assert.DoesNotContain("opaque-location", visible);
    }

    [Fact]
    public async Task Success_bound_to_another_origin_is_not_accepted()
    {
        using var alternate = new HttpRequestMessage(HttpMethod.Get, "https://other.invalid/fixture");
        var fixture = new Fixture((_, _) =>
        {
            var response = Reply("""{"value":[]}""");
            response.RequestMessage = alternate;
            return Task.FromResult(response);
        });
        using var reader = new MicrosoftGraphInboxReader(From(Grant()), fixture, new FixedClock());
        Assert.Equal(GraphInboxReadStatus.InvalidResponse, (await reader.ReadAsync(Owner, CancellationToken.None)).Status);
        Assert.Equal(1, fixture.Calls);
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));
    }

    [Fact]
    public async Task An_encoded_response_is_refused_without_decompression()
    {
        var fixture = new Fixture((_, _) =>
        {
            var response = Reply("""{"value":[]}""");
            response.Content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(response);
        });
        using var reader = new MicrosoftGraphInboxReader(From(Grant()), fixture, new FixedClock());
        Assert.Equal(GraphInboxReadStatus.InvalidResponse, (await reader.ReadAsync(Owner, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Oversize_stream_is_refused_even_without_a_length_header()
    {
        var fixture = new Fixture((_, _) =>
        {
            var content = new UnknownLengthContent(new byte[MicrosoftGraphInboxReader.MaximumResponseBytes + 1]);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            Assert.Null(content.Headers.ContentLength);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var reader = new MicrosoftGraphInboxReader(From(Grant()), fixture, new FixedClock());
        Assert.Equal(GraphInboxReadStatus.InvalidResponse, (await reader.ReadAsync(Owner, CancellationToken.None)).Status);
        Assert.Equal(1, fixture.Calls);
    }

    [Theory]
    [InlineData("""{"value":[],"value":[]}""")]
    [InlineData("""{"value":[{"id":"id","subject":32,"receivedDateTime":"2026-11-30T10:15:00Z"}]}""")]
    [InlineData("""{"value":[{"id":"id","receivedDateTime":"2026-11-30T10:15:00"}]}""")]
    [InlineData("""{"value":[{"id":"id","subject":"synthetic-graph-fixture-only","receivedDateTime":"2026-11-30T10:15:00Z"}]}""")]
    public async Task Malformed_or_reflected_sensitive_metadata_fails_without_partial_data(string payload)
    {
        var fixture = new Fixture((_, _) => Task.FromResult(Reply(payload)));
        using var reader = new MicrosoftGraphInboxReader(From(Grant()), fixture, new FixedClock());
        var result = await reader.ReadAsync(Owner, CancellationToken.None);
        Assert.Equal(GraphInboxReadStatus.InvalidResponse, result.Status);
        Assert.Empty(result.Messages);
    }

    [Fact]
    public async Task More_than_25_projected_items_is_refused()
    {
        string payload = JsonSerializer.Serialize(new
        {
            value = Enumerable.Range(1, 26).Select(n => new { id = "fixture-" + n, receivedDateTime = "2026-11-30T10:15:00Z" })
        });
        var fixture = new Fixture((_, _) => Task.FromResult(Reply(payload)));
        using var reader = new MicrosoftGraphInboxReader(From(Grant()), fixture, new FixedClock());
        var result = await reader.ReadAsync(Owner, CancellationToken.None);
        Assert.Equal(GraphInboxReadStatus.InvalidResponse, result.Status);
        Assert.Empty(result.Messages);
    }

    [Fact]
    public async Task Timeout_is_bounded_even_when_handler_does_not_observe_cancellation()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture((_, _) => late.Task);
        using var reader = new MicrosoftGraphInboxReader(From(Grant()), fixture, new FixedClock(), TimeSpan.FromMilliseconds(300));
        try
        {
            var result = await reader.ReadAsync(Owner, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(GraphInboxReadStatus.TimedOut, result.Status);
            Assert.Equal(1, fixture.Calls);
        }
        finally { late.TrySetCanceled(); }
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated_instead_of_being_reported_as_an_upstream_error()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new Fixture(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Reply("""{"value":[]}""");
        });
        using var reader = new MicrosoftGraphInboxReader(From(Grant()), fixture, new FixedClock());
        using var cancellation = new CancellationTokenSource();
        Task<GraphInboxReadResult> pending = reader.ReadAsync(Owner, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, fixture.Calls);
    }
}
