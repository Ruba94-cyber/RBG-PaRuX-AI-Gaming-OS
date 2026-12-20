using System.Net;
using System.Net.Http;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupRestoreUnconfirmedTests
{
    private const string PrivateText = "synthetic/private transport detail";

    [Theory]
    [InlineData("send")]
    [InlineData("body")]
    [InlineData("timeout")]
    [InlineData("empty-success")]
    [InlineData("ambiguous-success")]
    [InlineData("gateway-error")]
    public async Task Post_dispatch_receipt_loss_is_distinct_sanitized_and_never_resent(string mode)
    {
        using var handler = new RestoreHandler(() => mode switch
        {
            "send" => throw new HttpRequestException(PrivateText),
            "timeout" => throw new TaskCanceledException(PrivateText),
            "body" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnreadableContent() },
            "empty-success" => new HttpResponseMessage(HttpStatusCode.NoContent),
            "gateway-error" => new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent("""{"error":"Rolled back automatically using the pre-restore snapshot. Pre-restore archive: pre-restore-20261210T135959123Z.zip"}""")
            },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                $$"""{"success":true,"restored":{},"error":"{{PrivateText}}"}""") }
        });
        using var transport = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");

        var error = await Assert.ThrowsAsync<BackupRestoreUnconfirmedException>(
            () => BackupClient.SendImportForReceiptAsync(transport, request, CancellationToken.None));

        Assert.Equal(1, handler.Attempts);
        Assert.DoesNotContain(PrivateText, error.ToString());
    }

    [Theory]
    [InlineData(400, "Core rejected the backup archive.")]
    [InlineData(401, "Core refused access to backup restore.")]
    [InlineData(403, "Core refused access to backup restore.")]
    [InlineData(413, "Core refused the backup archive because it exceeds the upload limit.")]
    public async Task Known_client_rejections_do_not_display_raw_text_or_claim_rollback(int code, string message)
    {
        const string archive = "pre-restore-20261210T135959123Z.zip";
        using var handler = new RestoreHandler(() => new HttpResponseMessage((HttpStatusCode)code)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                error = "Rolled back automatically using the pre-restore snapshot. Pre-restore archive: "
                    + PrivateText + "/" + archive
            }))
        });
        using var transport = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");

        var failure = await Assert.ThrowsAsync<LocalAiException>(
            () => BackupClient.SendImportForReceiptAsync(transport, request, CancellationToken.None));
        Assert.Contains(message, failure.Message);
        Assert.DoesNotContain(PrivateText, failure.ToString());
        var decision = BackupRestoreDecisionPresenter.ForRestoreFailure(failure.Message);
        Assert.DoesNotContain(archive, decision.Body);
        Assert.Equal(1, handler.Attempts);
    }

    [Theory]
    [InlineData(307)]
    [InlineData(408)]
    [InlineData(409)]
    [InlineData(429)]
    public async Task Unexpected_status_does_not_certify_rejection_or_rollback(int code)
    {
        using var handler = new RestoreHandler(() => new HttpResponseMessage((HttpStatusCode)code)
            { Content = new StringContent(PrivateText) });
        using var transport = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");

        var failure = await Assert.ThrowsAsync<BackupRestoreUnconfirmedException>(
            () => BackupClient.SendImportForReceiptAsync(transport, request, CancellationToken.None));
        Assert.DoesNotContain(PrivateText, failure.ToString());
        Assert.Equal(1, handler.Attempts);
    }

    [Theory]
    [InlineData("\"success\":true,", "\"memory.db\"")]
    [InlineData("\"Success\":\"true\",", "\"memory.db\"")]
    [InlineData("\"restored\":{},", "\"memory.db\"")]
    [InlineData("\"rollbackSnapshotPath\":\"pre-restore-20261210T135959123Z.zip\",", "\"memory.db\"")]
    [InlineData("", "\"memory.db\",\"Memory.db\"")]
    public async Task Contradictory_conflict_does_not_offer_another_restore(string extra, string stores)
    {
        using var handler = new RestoreHandler(() => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                $$"""{{{extra}}"code":"incomplete-rollback-snapshot","unsnapshottableStores":[{{stores}}],"error":"{{PrivateText}}"}""")
        });
        using var transport = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");

        var failure = await Assert.ThrowsAsync<BackupRestoreUnconfirmedException>(
            () => BackupClient.SendImportForReceiptAsync(transport, request, CancellationToken.None));
        Assert.DoesNotContain(PrivateText, failure.ToString());
        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task Pre_dispatch_cancellation_never_sends_or_reports_lost_receipt()
    {
        using var handler = new RestoreHandler(() => new HttpResponseMessage(HttpStatusCode.OK));
        using var transport = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => BackupClient.SendImportForReceiptAsync(transport, request, new(canceled: true)));
        Assert.Equal(0, handler.Attempts);
    }

    [Fact]
    public async Task Exact_success_receipt_and_safety_refusal_keep_their_distinct_routes()
    {
        using var successHandler = new RestoreHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(
                new BackupImportResult { Success = true, Restored = new BackupContents { ConversationCount = 2 } },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)))
        });
        using var successTransport = new HttpMessageInvoker(successHandler);
        using var first = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");
        var receipt = await BackupClient.SendImportForReceiptAsync(successTransport, first, CancellationToken.None);
        Assert.Equal(2, receipt.Result.Restored!.ConversationCount);

        using var refuseHandler = new RestoreHandler(() => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                """{"code":"incomplete-rollback-snapshot","unsnapshottableStores":["memory.db"]}""")
        });
        using var refuseTransport = new HttpMessageInvoker(refuseHandler);
        using var second = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");
        var refusal = await Assert.ThrowsAsync<IncompleteRollbackSnapshotException>(
            () => BackupClient.SendImportForReceiptAsync(refuseTransport, second, CancellationToken.None));
        Assert.Equal("memory.db", Assert.Single(refusal.UnsnapshottableStores));
        Assert.Equal(1, successHandler.Attempts);
        Assert.Equal(1, refuseHandler.Attempts);
    }

    [Theory]
    [InlineData(false, "Restore unconfirmed", "Do not re-import")]
    [InlineData(true, "Ripristino non confermato", "Non reimportare")]
    public void Unknown_completion_has_clear_read_only_reconciliation_guidance(bool italian, string title, string guidance)
    {
        var decision = BackupRestoreDecisionPresenter.RestoreUnconfirmed(italian);
        Assert.Equal(title, decision.Title);
        Assert.Contains(guidance, decision.Body);
        Assert.Contains(italian ? "dati attuali e le copie di sicurezza" : "current data and safety snapshots", decision.Body);
        Assert.False(decision.IsPrimaryDestructive);
        Assert.Null(decision.SecondaryButtonText);
    }

    [Theory]
    [InlineData("unknown", "Restore unconfirmed")]
    [InlineData("ambiguous", "Restore unconfirmed")]
    [InlineData("noncanonical", "Restore unconfirmed")]
    [InlineData("rolled-back", "Restore rolled back")]
    public async Task Server_error_needs_a_recognized_current_receipt_to_claim_rollback(string mode, string title)
    {
        const string archive = "pre-restore-20261210T135959123Z.zip";
        string reported = "Rolled back automatically using the pre-restore snapshot. Pre-restore archive: "
            + PrivateText + "/" + archive;
        string envelope = mode switch
        {
            "rolled-back" => JsonSerializer.Serialize(new { error = reported }),
            "noncanonical" => JsonSerializer.Serialize(new { error = reported.Replace(archive, "other.zip", StringComparison.Ordinal) }),
            "ambiguous" => JsonSerializer.Serialize(new Dictionary<string, string>
                { ["error"] = reported, ["Error"] = "contradiction" }),
            _ => JsonSerializer.Serialize(new { error = PrivateText })
        };
        using var handler = new RestoreHandler(() => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            { Content = new StringContent(envelope) });
        using var transport = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");

        var failure = await Assert.ThrowsAsync<BackupRestoreServerFailureException>(
            () => BackupClient.SendImportForReceiptAsync(transport, request, CancellationToken.None));
        var decision = BackupRestoreDecisionPresenter.PresentServerFailure(failure, italian: false);

        Assert.Equal(1, handler.Attempts);
        Assert.Equal(title, decision.Title);
        Assert.DoesNotContain(PrivateText, failure.ToString());
        Assert.DoesNotContain(PrivateText, decision.Body);
        if (mode == "rolled-back") Assert.Contains(archive, decision.Body);
        else
        {
            Assert.DoesNotContain(archive, decision.Body);
            Assert.Contains("Do not re-import", decision.Body);
        }
    }

    [Theory]
    [InlineData("\"success\":true", false)]
    [InlineData("\"success\":\"false\"", false)]
    [InlineData("\"Success\":false", false)]
    [InlineData("\"success\":false,\"success\":false", false)]
    [InlineData("\"restored\":{\"conversationCount\":1}", false)]
    [InlineData("\"Restored\":null", false)]
    [InlineData("\"restored\":null,\"restored\":null", false)]
    [InlineData("\"success\":false,\"restored\":null", true)]
    public async Task Server_error_cannot_confirm_rollback_with_conflicting_completion_metadata(string metadata, bool confirmed)
    {
        const string archive = "pre-restore-20261210T135959123Z.zip";
        string reported = "Rolled back automatically using the pre-restore snapshot. Pre-restore archive: "
            + PrivateText + "/" + archive;
        string envelope = "{\"error\":" + JsonSerializer.Serialize(reported) + "," + metadata + "}";
        using var handler = new RestoreHandler(() => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            { Content = new StringContent(envelope) });
        using var transport = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/api/v2/backup/import");

        var failure = await Assert.ThrowsAsync<BackupRestoreServerFailureException>(
            () => BackupClient.SendImportForReceiptAsync(transport, request, CancellationToken.None));
        var decision = BackupRestoreDecisionPresenter.PresentServerFailure(failure, italian: false);

        Assert.Equal(1, handler.Attempts);
        Assert.Equal(confirmed ? "Restore rolled back" : "Restore unconfirmed", decision.Title);
        Assert.DoesNotContain(PrivateText, decision.Body);
        if (confirmed) Assert.Contains(archive, decision.Body);
        else
        {
            Assert.DoesNotContain(archive, decision.Body);
            Assert.Contains("Do not re-import", decision.Body);
        }
    }

    private sealed class RestoreHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Attempts++;
            return Task.FromResult(respond());
        }
    }

    private sealed class UnreadableContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new IOException(PrivateText);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
