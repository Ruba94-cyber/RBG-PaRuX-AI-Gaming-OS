using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupRestoreReceiptBoundsTests
{
    private const int ByteLimit = 32_768 * 4 + 4; // Existing receipt-character limit, worst-case encoding + BOM.
    private const string PrivateDetail = "synthetic private transport diagnostic";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static string Success => JsonSerializer.Serialize(new BackupImportResult
        { Success = true, Restored = new BackupContents { ConversationCount = 17 } }, Wire);
    private static HttpRequestMessage Request() => new(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");

    [Theory]
    [InlineData(200, 1)]
    [InlineData(200, 0)]
    [InlineData(200, -1)]
    [InlineData(409, 1)]
    [InlineData(409, 0)]
    [InlineData(409, -1)]
    [InlineData(500, 1)]
    [InlineData(500, 0)]
    [InlineData(500, -1)]
    public async Task Oversized_receipts_stop_before_reading_all_bytes_and_never_resend(int status, int declared)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Success + new string(' ', ByteLimit * 3));
        using var content = new ProbeContent(bytes, advertised: declared switch { 1 => bytes.Length, -1 => 32, _ => null });
        using var handler = new RestoreHandler((HttpStatusCode)status, content);
        using var client = new HttpClient(handler);
        using var request = Request();
        var error = await Assert.ThrowsAsync<BackupRestoreUnconfirmedException>(
            () => BackupClient.SendImportForReceiptAsync(client, request, default));

        Assert.Equal(1, handler.Attempts);
        Assert.True(content.Disposed);
        if (declared == 1) Assert.Equal(0, content.BytesOffered);
        else Assert.InRange(content.BytesOffered, ByteLimit + 1, ByteLimit + ProbeContent.ChunkBytes);
        Assert.DoesNotContain(PrivateDetail, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(400, true)]
    [InlineData(401, true)]
    [InlineData(403, true)]
    [InlineData(413, true)]
    [InlineData(201, false)]
    [InlineData(202, false)]
    [InlineData(206, false)]
    [InlineData(307, false)]
    [InlineData(429, false)]
    [InlineData(502, false)]
    public async Task Status_only_outcomes_do_not_open_the_body_or_treat_it_as_a_receipt(int status, bool fixedRejection)
    {
        using var content = new ProbeContent(Encoding.UTF8.GetBytes(Success), fail: true);
        using var handler = new RestoreHandler((HttpStatusCode)status, content);
        using var client = new HttpClient(handler);
        using var request = Request();
        Exception? error = await Record.ExceptionAsync(() => BackupClient.SendImportForReceiptAsync(client, request, default));

        if (fixedRejection) Assert.IsType<LocalAiException>(error);
        else Assert.IsType<BackupRestoreUnconfirmedException>(error);
        Assert.DoesNotContain(PrivateDetail, error!.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, content.ReadAttempts);
        Assert.Equal(1, handler.Attempts);
        Assert.True(content.Disposed);
    }

    [Theory]
    [InlineData(201)]
    [InlineData(202)]
    [InlineData(206)]
    public async Task Success_shaped_body_on_nonterminal_HTTP_status_cannot_certify_the_restore(int status)
    {
        using var content = new ProbeContent(Encoding.UTF8.GetBytes(Success));
        using var handler = new RestoreHandler((HttpStatusCode)status, content);
        using var client = new HttpClient(handler);
        using var request = Request();
        await Assert.ThrowsAsync<BackupRestoreUnconfirmedException>(
            () => BackupClient.SendImportForReceiptAsync(client, request, default));
        Assert.Equal(0, content.ReadAttempts);
        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task Large_but_eligible_UTF32_receipt_with_BOM_retains_exact_transport_and_character_boundaries()
    {
        string json = Success.PadRight(32_768, ' ');
        Encoding encoding = new UTF32Encoding(bigEndian: false, byteOrderMark: true);
        byte[] bytes = encoding.GetPreamble().Concat(encoding.GetBytes(json)).ToArray();
        Assert.Equal(ByteLimit, bytes.Length);
        using var content = new ProbeContent(bytes);
        using var handler = new RestoreHandler(HttpStatusCode.OK, content);
        using var client = new HttpClient(handler);
        using var request = Request();
        var receipt = await BackupClient.SendImportForReceiptAsync(client, request, default);
        Assert.Equal(17, receipt.Result.Restored!.ConversationCount);
        Assert.Equal(ByteLimit, content.BytesOffered);
        Assert.Equal(1, handler.Attempts);
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(409, false)]
    [InlineData(500, false)]
    [InlineData(200, true)]
    [InlineData(409, true)]
    [InlineData(500, true)]
    public async Task Bounded_unicode_receipts_keep_distinct_success_refusal_and_rollback_state(int status, bool utf16)
    {
        const string archive = "pre-restore-20261210T135959123Z.zip";
        string unicode = new('雪', 12_000); // More than 32 KiB of UTF-8 without exceeding the character policy.
        string json = status switch
        {
            200 => JsonSerializer.Serialize(new BackupImportResult { Success = true,
                Message = unicode, Restored = new BackupContents { ConversationCount = 17 } },
                new JsonSerializerOptions(Wire) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            409 => "{\"code\":\"incomplete-rollback-snapshot\",\"unsnapshottableStores\":[\"memory.db\"],\"error\":\"" + unicode + "\"}",
            _ => "{\"error\":\"Rolled back automatically using the pre-restore snapshot. Pre-restore archive: "
                + unicode + "/" + archive + "\"}"
        };
        Encoding encoding = utf16 ? Encoding.Unicode : Encoding.UTF8;
        byte[] bytes = encoding.GetBytes(json);
        if (!utf16) Assert.True(bytes.Length > 32_768);
        using var content = new ProbeContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = encoding.WebName };
        using var handler = new RestoreHandler((HttpStatusCode)status, content);
        using var client = new HttpClient(handler);
        using var request = Request();
        if (status == 200)
        {
            var receipt = await BackupClient.SendImportForReceiptAsync(client, request, default);
            Assert.Equal(17, receipt.Result.Restored!.ConversationCount);
        }
        else if (status == 409)
        {
            var refusal = await Assert.ThrowsAsync<IncompleteRollbackSnapshotException>(
                () => BackupClient.SendImportForReceiptAsync(client, request, default));
            Assert.Equal("memory.db", Assert.Single(refusal.UnsnapshottableStores));
            Assert.DoesNotContain("雪", refusal.Message, StringComparison.Ordinal);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<BackupRestoreServerFailureException>(
                () => BackupClient.SendImportForReceiptAsync(client, request, default));
            var receipt = BackupRestoreDecisionPresenter.PresentServerFailure(failure, italian: false);
            Assert.Equal("Restore rolled back", receipt.Title);
            Assert.Contains(archive, receipt.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("雪", receipt.Body, StringComparison.Ordinal);
        }
        Assert.Equal(1, handler.Attempts);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task Smaller_client_configured_receipt_buffer_is_not_widened()
    {
        using var content = new ProbeContent(Encoding.UTF8.GetBytes(Success));
        using var handler = new RestoreHandler(HttpStatusCode.OK, content);
        using var client = new HttpClient(handler) { MaxResponseContentBufferSize = 64 };
        using var request = Request();
        await Assert.ThrowsAsync<BackupRestoreUnconfirmedException>(
            () => BackupClient.SendImportForReceiptAsync(client, request, default));
        Assert.Equal(1, handler.Attempts);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task Unsupported_encoding_does_not_expose_details_or_claim_completion()
    {
        using var content = new ProbeContent(Encoding.UTF8.GetBytes(Success));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "fixture-invalid-charset" };
        using var handler = new RestoreHandler(HttpStatusCode.OK, content);
        using var client = new HttpClient(handler);
        using var request = Request();
        var error = await Assert.ThrowsAsync<BackupRestoreUnconfirmedException>(
            () => BackupClient.SendImportForReceiptAsync(client, request, default));
        Assert.DoesNotContain("fixture-invalid-charset", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Client_deadline_and_caller_cancellation_cover_body_after_headers(bool useDeadline)
    {
        using var caller = new CancellationTokenSource();
        using var content = new ProbeContent([], hold: true);
        using var handler = new RestoreHandler(HttpStatusCode.OK, content);
        using var client = new HttpClient(handler)
            { Timeout = useDeadline ? TimeSpan.FromSeconds(2) : Timeout.InfiniteTimeSpan };
        using var request = Request();
        Task restore = BackupClient.SendImportForReceiptAsync(client, request, caller.Token);
        await content.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!useDeadline) caller.Cancel();
        await Assert.ThrowsAsync<BackupRestoreUnconfirmedException>(
            () => restore.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(content.ObservedCancellation);
        Assert.True(content.Disposed);
        Assert.Equal(1, handler.Attempts);
    }

    private sealed class RestoreHandler(HttpStatusCode status, ProbeContent content) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Attempts++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }

    private sealed class ProbeContent(byte[] bytes, int? advertised = null, bool fail = false, bool hold = false) : HttpContent
    {
        internal const int ChunkBytes = 4096;
        public int ReadAttempts { get; private set; }
        public int BytesOffered { get; private set; }
        public bool Disposed { get; private set; }
        public bool ObservedCancellation { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool TryComputeLength(out long length)
        {
            length = advertised ?? 0;
            return advertised.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            ReadAttempts++;
            Started.TrySetResult();
            if (fail) throw new IOException(PrivateDetail);
            try
            {
                if (hold) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                for (int i = 0; i < bytes.Length;)
                {
                    int count = Math.Min(ChunkBytes, bytes.Length - i);
                    BytesOffered += count;
                    await stream.WriteAsync(bytes.AsMemory(i, count), ct);
                    i += count;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ObservedCancellation = true;
                throw;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }
}
