using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupReviewedRestoreTests
{
    private static readonly WorkflowQueueIdentity Core = new(new("http://127.0.0.1:12340/"),
        "fixture-only", 12, 23, 24, "fixture.exe", "fixture-owner");
    private static readonly WorkflowQueueIdentity Replacement = Core with { ProcessStartUtcTicks = 25 };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_transport_uses_the_frozen_owner_and_only_the_explicit_override_route(bool overrideSnapshot)
    {
        int reads = 0;
        using var handler = new Handler(async (request, ct) =>
        {
            Assert.Equal("fixture-only", Assert.Single(request.Headers.GetValues("X-PaRuX-Token")));
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v2/backup/import", request.RequestUri!.AbsolutePath);
            Assert.Equal(overrideSnapshot ? "?allowIncompleteRollbackSnapshot=true" : "", request.RequestUri.Query);
            Assert.Equal("application/zip", request.Content!.Headers.ContentType!.MediaType);
            Assert.Equal(new byte[] { 1, 2, 3 }, await request.Content.ReadAsByteArrayAsync(ct));
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new BackupImportResult
                {
                    Success = true, Restored = new BackupContents { ConversationCount = 1 }
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            };
        });
        using var client = new HttpMessageInvoker(handler);
        await BackupClient.SendReviewedImportForReceiptAsync(Core, () => { reads++; return Core; }, client,
            () => new ByteArrayContent([1, 2, 3]), default, overrideSnapshot);
        Assert.Equal(2, reads);
        Assert.Equal(1, handler.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_address_replacement_before_dispatch_never_receives_a_restore(bool afterCreatingContent)
    {
        var current = afterCreatingContent ? Core : Replacement;
        int opened = 0;
        using var handler = new Handler((_, _) => throw new InvalidOperationException("Must not dispatch."));
        using var client = new HttpMessageInvoker(handler);
        await Assert.ThrowsAsync<BackupRestoreReviewRetiredException>(() =>
            BackupClient.SendReviewedImportForReceiptAsync(Core, () => current, client, () =>
            {
                opened++;
                current = Replacement;
                return new ByteArrayContent([1]);
            }, default, allowIncompleteRollbackSnapshot: true));
        Assert.Equal(afterCreatingContent ? 1 : 0, opened);
        Assert.Equal(0, handler.Attempts);
    }

    [Fact]
    public async Task Complete_reviewed_body_matches_the_digest_and_a_wrong_digest_withholds_its_final_chunk()
    {
        string dir = Directory.CreateTempSubdirectory("parux-reviewed-backup-").FullName;
        try
        {
            string path = Path.Combine(dir, "fixture.zip");
            var expected = Enumerable.Range(0, 144_000).Select(i => (byte)i).ToArray();
            await File.WriteAllBytesAsync(path, expected);
            using var file = BackupRestoreUpload.Open(path);
            var exact = await file.ReadDigestAsync(default);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected)).ToLowerInvariant(), exact);
            using var rejected = file.CreateReviewedContent(new string('a', 64));
            using var incomplete = new MemoryStream();
            await Assert.ThrowsAsync<HttpRequestException>(() => rejected.CopyToAsync(incomplete));
            Assert.InRange(incomplete.Length, 1, expected.Length - 1);

            using var allowed = file.CreateReviewedContent(exact);
            using var complete = new MemoryStream();
            await allowed.CopyToAsync(complete);
            Assert.Equal(expected, complete.ToArray());
            Assert.Equal(exact, await file.ReadDigestAsync(default));
            await Assert.ThrowsAsync<HttpRequestException>(() => allowed.CopyToAsync(Stream.Null));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task Existing_server_guard_cannot_admit_a_body_missing_its_reviewed_final_chunk()
    {
        byte[] complete;
        using (var bytes = new MemoryStream())
        {
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = zip.CreateEntry("manifest.json", CompressionLevel.NoCompression).Open())
                await entry.WriteAsync(new byte[160_000]);
            complete = bytes.ToArray();
        }
        using var source = new MemoryStream(complete);
        using var incomplete = new MemoryStream();
        await Assert.ThrowsAsync<IOException>(() =>
            BackupRestoreUpload.CopyExactAsync(source, complete.LongLength, incomplete, default, new string('a', 64)));
        Assert.InRange(incomplete.Length, 1, complete.Length - 1);
        incomplete.Position = 0;
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = "/api/v2/backup/import";
        ctx.Request.ContentLength = complete.LongLength;
        ctx.Request.Body = incomplete;
        ctx.Items["PaRuXOwner"] = "desktop";
        using var response = new MemoryStream();
        ctx.Response.Body = response;
        bool next = false;
        var guard = new BackupImportGuardMiddleware(_ => { next = true; return Task.CompletedTask; });
        await guard.InvokeAsync(ctx);
        Assert.False(next);
        Assert.Equal(StatusCodes.Status400BadRequest, ctx.Response.StatusCode);
        Assert.Null(BackupImportGuardMiddleware.GetAdmittedBody(ctx));
    }

    [Fact]
    public void Both_Settings_sends_retain_the_reviewed_Core_and_archive_and_do_not_start_a_core()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string settings = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = settings.IndexOf("private async Task RestoreSelectedBackupAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string flow = settings[start..settings.IndexOf("// Core success is final", start, StringComparison.Ordinal)];
        Assert.True(flow.IndexOf("TryReadReviewedCoreIdentity()", StringComparison.Ordinal)
            < flow.IndexOf("ConfirmRestore(file.Name)", StringComparison.Ordinal));
        Assert.True(flow.IndexOf("string digest = await zip.ReadDigestAsync(preflight)", StringComparison.Ordinal)
            < flow.IndexOf("ConfirmRestore(file.Name)", StringComparison.Ordinal));
        Assert.Contains("if (!OwnsRestore() || await zip.ReadDigestAsync(preflight) != digest || !OwnsRestore())", flow);
        Assert.Equal(2, flow.Split("ImportReviewedWithReceiptAsync(core, zip, digest,", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("EnsureRunningAsync", flow);
        Assert.DoesNotContain("ImportWithReceiptAsync(zip", flow);
        string client = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/BackupClient.cs"));
        int reviewed = client.IndexOf("internal async Task<BackupImportResponsePolicy.RestoreSuccessEvidence> ImportReviewed", StringComparison.Ordinal);
        Assert.True(reviewed >= 0);
        string binding = client[reviewed..client.IndexOf("private async Task<BackupImportResponsePolicy.RestoreSuccessEvidence>", reviewed, StringComparison.Ordinal)];
        Assert.Contains("ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath)", binding);
        Assert.Contains("endpoint => !preflight.IsCancellationRequested", binding);
        Assert.Contains("client, () => archive.CreateReviewedContent(expectedDigest), CancellationToken.None", binding);
        Assert.DoesNotContain("ownsReview", binding[binding.IndexOf("private static SocketsHttpHandler", StringComparison.Ordinal)..]);
        string postReceipt = settings[settings.IndexOf("// Core success is final", start, StringComparison.Ordinal)..
            settings.IndexOf("private async void ImportChatHistory_Click", start, StringComparison.Ordinal)];
        Assert.Contains("confirmed, OwnsRestore", postReceipt);
        Assert.Contains("ReadReviewedMemoryAsync(core, preflight)", postReceipt);
        Assert.Contains("ReadReviewedRagSourcesAsync(core, preflight)", postReceipt);
        Assert.Contains("if (!IsCurrent()) return;\n                ShowBackupStatus(presentation.Body);", postReceipt);
        Assert.DoesNotContain("ImportReviewedWithReceiptAsync", postReceipt);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", binding);
        Assert.Contains("archive.CreateReviewedContent(expectedDigest)", binding);
        Assert.DoesNotContain("EnsureRunningAsync", binding);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Attempts { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            return send(request, cancellationToken);
        }
    }
}
