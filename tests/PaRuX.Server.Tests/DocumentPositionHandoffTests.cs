using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using PaRuX.Server.Knowledge;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentPositionHandoffTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-position-fixture-").FullName;
    private static readonly byte[] Indexed = [11, 22, 33, 44];
    private static string Digest => Convert.ToHexString(SHA256.HashData(Indexed));

    [Theory]
    [InlineData("desktop", "?positionProof=true", true, true)]
    [InlineData("desktop", "", null, false)]
    [InlineData("desktop", "?positionProof=true&positionProof=false", true, false)]
    [InlineData("paired", "?positionProof=true", true, false)]
    [InlineData("web", "?positionProof=true", true, false)]
    [InlineData("corporate_viewer", "?positionProof=true", true, false)]
    [InlineData("api_key", "?positionProof=true", true, false)]
    public void Position_digest_requires_explicit_desktop_opt_in(string owner, string query, bool? flag, bool expected)
    {
        var context = new DefaultHttpContext { Request = { QueryString = new QueryString(query) } };
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        context.Items["PaRuXOwner"] = owner;
        var hit = new KnowledgeHit(1, "fixture.xlsx", "fixture.xlsx", "text", new DocumentPosition(Sheet: "Saved", CellRange: "A10"), 1, "exact")
        { IndexedFileId = 4, IndexedFileHash = Digest };
        bool admitted = SearchPositionProof.IsRequested(context, flag);
        Assert.Equal(expected ? Digest : null, SearchPositionProof.GetDigest(hit, admitted));
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(SearchPositionProof.Project(hit, null, "fixture-group", admitted),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal(expected, payload.TryGetProperty("indexedPositionSha256", out var proof));
        if (expected) Assert.Equal(Digest, proof.GetString());
        Assert.Equal("fixture.xlsx", payload.GetProperty("fileName").GetString());
        Assert.Equal("fixture-group", payload.GetProperty("returnedDocumentGroup").GetString());
        Assert.Equal("Saved", payload.GetProperty("sheet").GetString());
        context.Items["PaRuXViaTunnel"] = true;
        Assert.False(SearchPositionProof.IsRequested(context, true));
        Assert.Null(SearchPositionProof.GetDigest(hit with { IsPreviousIndexedVersion = true }, true));
        Assert.Null(SearchPositionProof.GetDigest(hit with { Position = new DocumentPosition(Sheet: "Saved", Page: 1) }, true));
        Assert.Null(SearchPositionProof.GetDigest(hit with { FilePath = "fixture.zip" }, true));
        Assert.Null(SearchPositionProof.GetDigest(hit with { IndexedFileHash = "not-a-proof" }, true));
    }

    [Fact]
    public async Task Changed_same_length_and_same_timestamps_cannot_borrow_the_old_position()
    {
        string file = Path.Combine(_root, "fixture.pdf");
        File.WriteAllBytes(file, [11, 22, 33, 99]);
        CorporateDocumentHandoff.Review stamp = ObserveFile(file)!;
        using var verified = await DocumentPositionHandoff.VerifyAsync(file, Digest, _ => stamp, default);
        Assert.Null(verified);
    }

    [Fact]
    public async Task Exact_bytes_can_handoff_but_a_retired_visit_or_replaced_path_cannot()
    {
        string file = Path.Combine(_root, "fixture.pdf");
        File.WriteAllBytes(file, Indexed);
        int opened = 0, observers = 0;
        CorporateDocumentHandoff.Review? current = ObserveFile(file);
        CorporateDocumentHandoff.Review? Observe(string _) { observers++; return current; }
        using var verified = Assert.IsType<DocumentPositionHandoff.VerifiedRead>(
            await DocumentPositionHandoff.VerifyAsync(file, Digest, Observe, default));
        Task<string> Open() { opened++; return Task.FromResult("synthetic viewer handoff"); }
        Assert.Equal("synthetic viewer handoff", await verified.OpenCurrentAsync(() => true, Open));
        Assert.Null(await verified.OpenCurrentAsync(() => false, Open));
        current = null;
        Assert.Null(await verified.OpenCurrentAsync(() => true, Open));
        Assert.Equal(1, opened);
        Assert.True(observers >= 5);
    }

    [Fact]
    public async Task Owner_lost_during_reobservation_does_not_dispatch()
    {
        string file = Path.Combine(_root, "fixture.pdf");
        File.WriteAllBytes(file, Indexed);
        var stamp = ObserveFile(file);
        bool stillCurrent = true, mayRetire = false;
        CorporateDocumentHandoff.Review? Observe(string _)
        {
            if (mayRetire) stillCurrent = false;
            return stamp;
        }
        using var verified = Assert.IsType<DocumentPositionHandoff.VerifiedRead>(
            await DocumentPositionHandoff.VerifyAsync(file, Digest, Observe, default));
        mayRetire = true;
        Assert.Null(await verified.OpenCurrentAsync(() => stillCurrent,
            () => throw new InvalidOperationException("No viewer action after retirement.")));
    }

    [Fact]
    public async Task Missing_and_unbounded_proof_and_cancelled_owner_fail_before_read()
    {
        string file = Path.Combine(_root, "fixture.pdf");
        Assert.Null(await DocumentPositionHandoff.VerifyAsync(file, null,
            _ => throw new InvalidOperationException("No observation without proof."), default));
        Assert.Null(await DocumentPositionHandoff.VerifyAsync(file, Digest,
            _ => new(file, DriveType.Fixed, new(DocumentPositionHandoff.MaximumFileBytes + 1, 12, 13)), default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DocumentPositionHandoff.VerifyAsync(file, Digest,
            _ => throw new InvalidOperationException("No observation after cancellation."), cancelled.Token));
    }

    [Fact]
    public void The_view_cannot_fall_back_from_unconfirmed_positions_to_a_plain_open_without_review()
    {
        const string relative = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("private void AddOpenAction(", StringComparison.Ordinal);
        string action = view[start..view.IndexOf("private async Task SearchAsync()", start, StringComparison.Ordinal)];
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() == core", action);
        Assert.Contains("verified.OpenCurrentAsync(Current,", action);
        Assert.Contains("string? review = await ReviewOriginalAsync", action);
        Assert.Contains("previousIndexedVersion: false, positionUnconfirmed: true", action);
        Assert.Contains("DocumentOpener.OpenAsync(captured.FilePath, null, null, null, null, null)", action);
        Assert.Contains("DocumentOpener.OpenVerifiedPositionAsync(captured.FilePath, captured.Page", action);
        Assert.Equal(1, action.Split("DocumentOpener.OpenAsync(", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("EnsureRunningAsync", action);
    }

    private static CorporateDocumentHandoff.Review? ObserveFile(string file)
    {
        var info = new FileInfo(file);
        return !info.Exists ? null : new(file, DriveType.Fixed,
            new(info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
