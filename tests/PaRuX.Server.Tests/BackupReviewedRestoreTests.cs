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

    private static readonly ReviewedBackupRestoreRisk Risk =
        ReviewedBackupRestoreRisk.Create(new string('a', 64), ["Memory (memory.db)"])!;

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
            Assert.Equal(overrideSnapshot ? ReviewedBackupRestoreRisk.Route : "/api/v2/backup/import", request.RequestUri!.AbsolutePath);
            Assert.Empty(request.RequestUri.Query);
            if (overrideSnapshot)
                Assert.Equal(Risk.Encode(), Assert.Single(request.Headers.GetValues(ReviewedBackupRestoreRisk.HeaderName)));
            else
                Assert.False(request.Headers.Contains(ReviewedBackupRestoreRisk.HeaderName));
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
            () => new ByteArrayContent([1, 2, 3]), default, overrideSnapshot ? Risk : null);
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
            }, default, Risk));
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
        int core = flow.IndexOf("TryReadReviewedCoreIdentity()", StringComparison.Ordinal);
        int archive = flow.IndexOf("var (digest, archiveReview) = await zip.ReviewAsync(preflight)", StringComparison.Ordinal);
        int confirm = flow.IndexOf("ConfirmRestoreWithArchiveReview(file.Name, archiveReview", StringComparison.Ordinal);
        Assert.True(core >= 0 && core < archive && archive < confirm);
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

    [Theory]
    [InlineData(412, true)]
    [InlineData(404, false)]
    [InlineData(409, false)]
    public async Task Reviewed_risk_refusal_does_not_retry_or_downgrade(int status, bool changed)
    {
        using var handler = new Handler((request, _) =>
        {
            Assert.Equal(ReviewedBackupRestoreRisk.Route, request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
                { Content = new StringContent("""{"code":"incomplete_rollback_snapshot","unsnapshottableStores":["Memory (memory.db)"]}""") });
        });
        using var transport = new HttpMessageInvoker(handler);
        Task send() => BackupClient.SendReviewedImportForReceiptAsync(Core, () => Core,
            transport, () => new ByteArrayContent([1]), default, Risk);
        if (changed) await Assert.ThrowsAsync<BackupRestoreRiskChangedException>(send);
        else await Assert.ThrowsAsync<BackupRestoreUnconfirmedException>(send);
        Assert.Equal(1, handler.Attempts);
    }

    [Theory]
    [InlineData("exact", 200)]
    [InlineData("duplicate", 400)]
    [InlineData("unknown", 400)]
    [InlineData("query", 400)]
    [InlineData("no owner", 403)]
    public async Task Reviewed_risk_zip_guard_requires_one_canonical_header_and_desktop_owner(string variant, int status)
    {
        using var upload = new MemoryStream();
        using (var zip = new ZipArchive(upload, ZipArchiveMode.Create, true))
        using (var entry = zip.CreateEntry("manifest.json").Open())
            await entry.WriteAsync(new byte[] { 123, 125 });
        upload.Position = 0;
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = ReviewedBackupRestoreRisk.Route;
        ctx.Request.Body = upload;
        ctx.Response.Body = new MemoryStream();
        ctx.Items["PaRuXOwner"] = variant == "no owner" ? "paired" : "desktop";
        ctx.Request.Headers[ReviewedBackupRestoreRisk.HeaderName] = variant switch
        {
            "duplicate" => new Microsoft.Extensions.Primitives.StringValues([Risk.Encode(), Risk.Encode()]),
            "unknown" => Risk.Encode().Replace("Memory (memory.db)", "Unknown", StringComparison.Ordinal),
            _ => Risk.Encode()
        };
        if (variant == "query") ctx.Request.QueryString = new QueryString("?allowIncompleteRollbackSnapshot=true");
        int calls = 0;
        var guard = new BackupImportGuardMiddleware(current =>
        {
            calls++;
            Assert.Equal(Risk.Encode(), BackupImportGuardMiddleware.GetReviewedRisk(current)?.Encode());
            Assert.NotNull(BackupImportGuardMiddleware.GetAdmittedBody(current));
            return Task.CompletedTask;
        });
        await guard.InvokeAsync(ctx);
        Assert.Equal(status, ctx.Response.StatusCode);
        Assert.Equal(status == 200 ? 1 : 0, calls);
        Assert.Null(BackupImportGuardMiddleware.GetAdmittedBody(ctx));
        Assert.Null(BackupImportGuardMiddleware.GetReviewedRisk(ctx));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("empty", false)]
    [InlineData("changed", false)]
    [InlineData("duplicate", false)]
    [InlineData("unknown", false)]
    public void Actual_fresh_snapshot_policy_requires_the_same_nonempty_known_store_set(string variant, bool allowed)
    {
        string[] fresh = variant switch
        {
            "exact" => ["Memory (memory.db)"],
            "empty" => [],
            "changed" => ["context-graph.db"],
            "duplicate" => ["Memory (memory.db)", "Memory (memory.db)"],
            _ => ["unknown-store"]
        };
        if (allowed) BackupService.RequireReviewedSnapshotRisk(Risk, fresh);
        else Assert.Throws<BackupService.ReviewedRestoreRiskChangedException>(
            () => BackupService.RequireReviewedSnapshotRisk(Risk, fresh));
    }

    [Fact]
    public async Task Verified_private_stage_rewinds_the_exact_bytes_and_refuses_a_different_digest()
    {
        using var staged = new MemoryStream([1, 2, 3]);
        string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(staged.ToArray()));
        var expected = ReviewedBackupRestoreRisk.Create(digest, Risk.UnsnapshottableStores)!;
        staged.Position = 2;
        await BackupService.RequireReviewedArchiveAsync(staged, expected, default);
        Assert.Equal(0, staged.Position);
        await Assert.ThrowsAsync<BackupService.ReviewedRestoreRiskChangedException>(
            () => BackupService.RequireReviewedArchiveAsync(staged, Risk, default));
    }

    [Fact]
    public async Task Changed_risk_drops_only_private_stage_and_never_publishes_the_snapshot()
    {
        string root = Directory.CreateTempSubdirectory("parux-snapshot-risk-").FullName;
        try
        {
            string existing = Path.Combine(root, "previous.zip");
            string final = Path.Combine(root, "new.zip");
            await File.WriteAllTextAsync(existing, "previous fixture");
            await Assert.ThrowsAsync<BackupService.ReviewedRestoreRiskChangedException>(() =>
                BackupService.PublishPreRestoreSnapshotAsync(final, Guid.NewGuid(), async (stage, ct) =>
                {
                    await stage.WriteAsync(new byte[] { 1, 2, 3 }, ct);
                    BackupService.RequireReviewedSnapshotRisk(Risk, ["context-graph.db"]);
                }, requireOrdinaryDirectory: false, () => { }, default));
            Assert.False(File.Exists(final));
            Assert.Equal(existing, Assert.Single(Directory.GetFiles(root)));
            Assert.Equal("previous fixture", await File.ReadAllTextAsync(existing));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Reviewed_checks_are_wired_to_gated_bytes_and_the_private_stage_before_retention()
    {
        DirectoryInfo? repository = new(AppContext.BaseDirectory);
        const string path = "src/PaRuX.Server/BackupService.cs";
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, path))) repository = repository.Parent;
        Assert.NotNull(repository);
        string backup = File.ReadAllText(Path.Combine(repository.FullName, path));
        int gated = backup.IndexOf("private async Task<BackupImportResult> ImportCoreAsync", StringComparison.Ordinal);
        int verified = backup.IndexOf("RequireReviewedArchiveAsync(reviewedStage", gated, StringComparison.Ordinal);
        Assert.True(verified > gated && verified < backup.IndexOf("new ZipArchive(reviewedStage", gated, StringComparison.Ordinal));
        int snapshot = backup.IndexOf("private async Task<(string Path, IReadOnlyList<string> Missing, BackupRollbackSnapshot Evidence)> CreatePreRestoreSnapshotAsync", StringComparison.Ordinal);
        int write = backup.IndexOf("WriteArchiveAsync(stage, token, missing)", snapshot, StringComparison.Ordinal);
        int requireRisk = backup.IndexOf("RequireReviewedSnapshotRisk(reviewedRisk, missing)", snapshot, StringComparison.Ordinal);
        int retention = backup.IndexOf("retention is best effort", snapshot, StringComparison.Ordinal);
        Assert.True(snapshot >= 0 && snapshot < write && write < requireRisk && requireRisk < retention);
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
