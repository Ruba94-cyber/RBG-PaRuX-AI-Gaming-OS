using System.Buffers.Binary;
using System.Net;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateVideoResultBodyTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly WorkflowQueueIdentity Core = new(new("http://127.0.0.1:12345/"),
        "fixture-only", 11, 12, Start.Ticks, "fixture", "fixture");
    private const string Id = "1234567890abcdef1234567890abcdef";

    [Theory]
    [InlineData("ordinary", 2, 1, true)]
    [InlineData("chunked-status", 2, 1, true)]
    [InlineData("stale-core", 0, 0, false)]
    [InlineData("stale-visit", 0, 0, false)]
    [InlineData("switch-core-after-status", 1, 0, false)]
    [InlineData("switch-core-before-body", 2, 0, false)]
    [InlineData("wrong-status-id", 1, 0, false)]
    [InlineData("path-only", 1, 0, false)]
    [InlineData("status-partial", 1, 0, false)]
    [InlineData("status-ambiguous", 1, 0, false)]
    [InlineData("status-truncated", 1, 0, false)]
    [InlineData("asset-partial", 2, 0, false)]
    [InlineData("asset-ranged", 2, 0, false)]
    [InlineData("asset-encoded", 2, 0, false)]
    [InlineData("asset-ambiguous-length", 2, 0, false)]
    [InlineData("asset-oversized", 2, 0, false)]
    [InlineData("asset-truncated", 2, 1, false)]
    [InlineData("asset-extra", 2, 1, false)]
    [InlineData("asset-broken-mp4", 2, 1, false)]
    [InlineData("asset-audio-only", 2, 1, false)]
    [InlineData("asset-narrated", 2, 1, true)]
    [InlineData("asset-silent", 2, 1, true)]
    [InlineData("asset-unknown-track", 2, 1, true)]
    [InlineData("asset-unrecognizable-handler", 2, 1, true)]
    [InlineData("asset-fragmented", 2, 1, true)]
    [InlineData("view-return-during-body", 2, 1, false)]
    public async Task Existing_exact_result_requires_whole_local_metadata_and_bytes(
        string scenario, int expectedRequests, int expectedReceive, bool expectedSaved)
    {
        WorkflowQueueIdentity current = scenario == "stale-core" ? Core with { ProcessStartUtcTicks = 99 } : Core;
        long visibleVisit = scenario == "stale-visit" ? 11 : 10;
        bool Owns() => visibleVisit == 10;
        var review = Review();
        int requests = 0, receives = 0;
        byte[] source = scenario switch
        {
            "asset-audio-only" => Mp4WithTracks(["soun", "soun"]),
            "asset-narrated" => Mp4WithTracks(["soun", "vide"]),
            "asset-silent" => Mp4WithTracks(["vide"]),
            "asset-unknown-track" => Mp4WithTracks(["soun", "hint"]),
            "asset-unrecognizable-handler" => Mp4WithTracks(["soun", "soun"], unknownReservedField: true),
            "asset-fragmented" => Mp4WithTracks(["soun"], fragmented: true),
            _ => Mp4()
        };
        using var http = new HttpClient(new Fake(request =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Range);
            Assert.True(request.RequestUri!.IsLoopback);
            if (request.RequestUri.AbsolutePath == "/api/v2/mobile/media-jobs/" + Id)
            {
                string text = $$"""{"id":"{{(scenario == "wrong-status-id" ? new string('1', 32) : Id)}}","type":"video","status":"completed","mobileContentAvailability":"{{(scenario == "path-only" ? "desktop-only" : "inline")}}"}""";
                if (scenario == "status-ambiguous") text = text.Insert(1, "\"Status\":\"completed\",");
                if (scenario == "switch-core-after-status") current = Core with { ProcessId = 99 };
                var metadata = Reply(Encoding.UTF8.GetBytes(text), "application/json");
                if (scenario == "chunked-status")
                {
                    metadata.Content = new StreamContent(new CallbackStream(Encoding.UTF8.GetBytes(text), () => { }));
                    metadata.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
                    metadata.Headers.TransferEncodingChunked = true;
                }
                if (scenario == "status-truncated") metadata.Content.Headers.ContentLength = text.Length + 1;
                if (scenario == "status-partial") metadata.StatusCode = HttpStatusCode.PartialContent;
                return metadata;
            }
            Assert.Equal("/api/v1/media/" + Id, request.RequestUri.AbsolutePath);
            if (scenario == "switch-core-before-body") current = Core with { ProcessId = 99 };
            var asset = Reply(scenario == "asset-broken-mp4" ? source[..^1].Append((byte)0).Take(24).ToArray() : source, "video/mp4");
            if (scenario == "asset-partial") asset.StatusCode = HttpStatusCode.PartialContent;
            if (scenario == "asset-ranged") asset.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-23/40");
            if (scenario == "asset-encoded") asset.Content.Headers.ContentEncoding.Add("gzip");
            if (scenario == "asset-truncated") asset.Content.Headers.ContentLength = source.Length + 1;
            if (scenario == "asset-extra") asset.Content.Headers.ContentLength = source.Length - 1;
            if (scenario == "asset-oversized") asset.Content.Headers.ContentLength = CreateVideoResultBody.MaximumInlineBytes + 1;
            if (scenario == "asset-ambiguous-length")
            {
                asset.Content.Headers.Remove("Content-Length");
                asset.Content.Headers.TryAddWithoutValidation("Content-Length", new[] { source.Length.ToString(), "1" });
            }
            if (scenario == "view-return-during-body")
            {
                asset.Content = new StreamContent(new CallbackStream(source, () => visibleVisit += 2));
                asset.Content.Headers.ContentType = new("video/mp4");
                asset.Content.Headers.ContentLength = source.Length;
            }
            return asset;
        }));
        bool saved = await CreateVideoResultBody.ReadAsync(review, http, () => current, Owns,
            async (response, length, stable, ct) =>
            {
                receives++;
                using var output = new MemoryStream();
                await using Stream input = await response.Content.ReadAsStreamAsync(ct);
                bool valid = await CreateVideoResultBody.CopyAsync(input, output, length, stable, ct);
                if (valid) Assert.Equal(source, output.ToArray());
                if (scenario == "view-return-during-body") Assert.Equal(0, output.Length);
                return valid;
            }, default);
        Assert.Equal(expectedSaved, saved);
        Assert.Equal(expectedRequests, requests);
        Assert.Equal(expectedReceive, receives);
    }

    [Fact]
    public async Task A_complete_audio_container_can_remain_generic_but_cannot_commit_a_create_video_result()
    {
        byte[] source = Mp4WithTracks(["soun"]);
        using var generic = new MemoryStream(source);
        await CompleteMp4Envelope.RequireCompleteAsync(generic, default);
        var root = Directory.CreateTempSubdirectory("parux-create-video-track-");
        try
        {
            string pending = Path.Combine(root.FullName, "owned.partial");
            string final = Path.Combine(root.FullName, "published.mp4");
            using var input = new MemoryStream(source);
            bool saved;
            await using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                 saved = await CreateVideoResultBody.CopyAsync(input, output, source.Length, () => true, default);
            // The Windows saver similarly reaches its held-handle rename only on true.
            if (saved) File.Move(pending, final);
            Assert.False(saved);
            Assert.False(File.Exists(final));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Existing_strict_narration_checks_still_require_video_and_audio(bool video, bool audio)
    {
        var handlers = new List<string>();
        if (video) handlers.Add("vide");
        if (audio) handlers.Add("soun");
        using var stream = new MemoryStream(Mp4WithTracks(handlers.ToArray()));
        Task check = CompleteMp4Envelope.RequireCompleteAsync(stream, default, requireNarration: true);
        if (video && audio) await check;
        else await Assert.ThrowsAsync<InvalidDataException>(() => check);
    }

    [Fact]
    public void Exact_pre_destination_attempt_can_release_once_but_cannot_resurrect_or_spend_its_successor()
    {
        var review = Review();
        var first = Assert.IsType<CreateVideoJobReview.ResultSaveAttempt>(review.TryClaimResultSave());
        Assert.True(review.ResultSaveUnavailable);
        Assert.False(review.ResultSaveSpent);
        Assert.Null(review.TryClaimResultSave());
        first.Dispose();
        Assert.False(review.ResultSaveUnavailable);

        using var next = Assert.IsType<CreateVideoJobReview.ResultSaveAttempt>(review.TryClaimResultSave());
        Assert.False(first.IsCurrent);
        Assert.False(first.TryEnterDestination());
        first.Dispose();
        Assert.True(next.IsCurrent);
        Assert.True(next.TryEnterDestination());
        Assert.False(next.TryEnterDestination());
        Assert.True(review.ResultSaveSpent);
        Assert.Null(review.TryClaimResultSave());
        next.Dispose();
        Assert.True(review.ResultSaveUnavailable);
        Assert.Null(review.TryClaimResultSave());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ordinary_save_retirement_cannot_be_undone_even_when_a_reviewed_save_was_in_flight(bool destinationEntered)
    {
        var review = Review();
        using var attempt = Assert.IsType<CreateVideoJobReview.ResultSaveAttempt>(review.TryClaimResultSave());
        if (destinationEntered) Assert.True(attempt.TryEnterDestination());
        review.RetireResultSave();
        Assert.False(attempt.IsCurrent);
        Assert.False(attempt.TryEnterDestination());
        attempt.Dispose();
        Assert.True(review.ResultSaveUnavailable);
        Assert.True(review.ResultSaveSpent);
        Assert.Null(review.TryClaimResultSave());
    }

    [Fact]
    public void Only_explicit_current_create_action_can_save_existing_bytes_without_a_registrar()
    {
        const string viewPath = "src/PaRuX.App/Views/CreateWorkspaceView.VideoRecovery.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string path) => File.ReadAllText(Path.Combine(root!.FullName, path));
        var view = Read(viewPath);
        Assert.Contains("_videoJobSaveButton.Click += async (_, _) => await SaveInterruptedVideoAsync();", view);
        Assert.Contains("observed is { Status: \"completed\", MobileContentAvailability: \"inline\" }", view);
        Assert.Contains("_resultVersion == resultVersion && ReferenceEquals(_interruptedVideoJob, review)", view);
        Assert.Contains("ReferenceEquals(_videoJobReviewRead, lifetime)", view);
        Assert.Contains("CreateVideoResultSaver.SaveAsync(review, OwnsSave, lifetime.Token)", view);
        var ordinary = Read("src/PaRuX.App/Views/CreateWorkspaceView.cs");
        Assert.True(ordinary.IndexOf("acceptedVideo?.RetireResultSave();", StringComparison.Ordinal)
            < ordinary.IndexOf("string path = await SaveMediaAssetAsync(asset", StringComparison.Ordinal));
        var saver = Read("src/PaRuX.App/Services/CreateVideoResultSaver.cs");
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", saver);
        Assert.Contains("review.TryClaimResultSave() is not { } attempt", saver);
        Assert.Contains("using var saveAttempt = attempt;", saver);
        Assert.Contains("if (!stillCurrent() || !attempt.TryEnterDestination()) return false;", saver);
        int destination = saver.IndexOf("!attempt.TryEnterDestination()", StringComparison.Ordinal);
        Assert.InRange(destination, 0, saver.IndexOf("AppPaths.GeneratedVideosDir", StringComparison.Ordinal) - 1);
        Assert.Contains("bool OwnsAttempt() => attempt.IsCurrent && ownsVisit();", saver);
        Assert.Contains("CreateVideoResultBody.ReadAsync(review, http, PaRuXServerController.TryReadReviewedCoreIdentity, OwnsAttempt,", saver);
        Assert.Contains("DocumentFileIntake.RenameWindowsStage(output.SafeFileHandle, final)", saver);
        Assert.Contains("if (!committed) DocumentFileIntake.DiscardWindowsStage(output.SafeFileHandle)", saver);
        Assert.DoesNotContain("ArtifactCaptureService", saver);
    }

    private static CreateVideoJobReview Review() => CreateVideoJobReview.Capture(
        new ServerBootstrap { ProcessId = 11, Token = "fixture-only", Endpoint = Core.Endpoint.ToString(), StartedUtc = Start },
        Core, Core, new MediaJobStatus { Id = Id, Type = "video" })!;

    private static byte[] Mp4() => [.. Box("ftyp", 8), .. Box("mdat", 7), .. Box("moov", 8)];

    private static byte[] Mp4WithTracks(string[] handlers, bool fragmented = false, bool unknownReservedField = false)
    {
        var tracks = new List<byte>();
        foreach (string handler in handlers)
        {
            byte[] hdlr = Box("hdlr", 24);
            Encoding.ASCII.GetBytes(handler).CopyTo(hdlr, 16);
            if (unknownReservedField && tracks.Count > 0) hdlr[20] = 1;
            byte[] mdia = Wrap("mdia", hdlr);
            tracks.AddRange(Wrap("trak", mdia));
        }
        return [.. Box("ftyp", 8), .. Box("mdat", 7), .. Wrap("moov", tracks.ToArray()),
            .. (fragmented ? Box("moof", 8) : [])];

        static byte[] Wrap(string kind, byte[] payload)
        {
            byte[] box = Box(kind, payload.Length);
            payload.CopyTo(box, 8);
            return box;
        }
    }

    private static byte[] Box(string type, int payload)
    {
        byte[] bytes = new byte[8 + payload];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)bytes.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(bytes, 4);
        return bytes;
    }

    private static HttpResponseMessage Reply(byte[] data, string media) => new(HttpStatusCode.OK)
    { Content = new ByteArrayContent(data) { Headers = { ContentType = new(media), ContentLength = data.Length } } };

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private sealed class CallbackStream(byte[] bytes, Action onRead) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            onRead();
            return base.ReadAsync(buffer, ct);
        }
    }
}
