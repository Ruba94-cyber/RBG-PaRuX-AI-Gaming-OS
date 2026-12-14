using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameDownloadHttpRetryResumeTests : IDisposable
{
    private const string Address = "http://127.0.0.1/inert.bin";
    private const string Tag = "\"fixture-v1\"";
    private readonly string _folder = Directory.CreateTempSubdirectory("parux-http-retry-").FullName;
    private readonly byte[] _payload = Enumerable.Range(0, 8192).Select(i => (byte)(i % 239)).ToArray();
    private const int PrefixSize = 4096;
    private string Part => Path.Combine(_folder, "inert.bin.parux-part");

    [Theory]
    [InlineData(503)]
    [InlineData(429)]
    public async Task Exhausted_transport_retries_pause_and_only_the_owner_can_resume(int status)
    {
        bool gaming = false;
        using var handler = new Attempts((request, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            Assert.Equal($"bytes={PrefixSize}-", request.Headers.Range?.ToString());
            Assert.Equal(Tag, request.Headers.IfRange?.ToString());
            return attempt < 4 ? new HttpResponseMessage((HttpStatusCode)status) : RemainingResponse();
        });
        using var manager = Make(handler, () => gaming);
        string expected = Convert.ToHexStringLower(SHA256.HashData(_payload));
        var job = manager.Enqueue(new(Address, _folder, ExpectedSha256: expected));
        var paused = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Paused, paused.State);
        Assert.Contains("Resume", paused.Reason, StringComparison.Ordinal);
        Assert.Null(paused.FinishedUtc);
        Assert.Equal(PrefixSize, paused.BytesDone);
        Assert.Equal(3, handler.Count);
        Assert.Equal(_payload[..PrefixSize], await File.ReadAllBytesAsync(Part));
        Assert.Equal(Tag, await File.ReadAllTextAsync(Part + ".validator"));
        string workspaceIdentity = "v1:" + Convert.ToHexStringLower(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Address + "\n" + expected)));
        Assert.Equal(workspaceIdentity, await File.ReadAllTextAsync(Part + ".identity"));
        Assert.False(File.Exists(Path.Combine(_folder, "inert.bin")));

        gaming = true;
        Assert.False(manager.Resume(job.Id));
        gaming = false;
        Assert.Equal(0, await manager.ResumeGamingPausedAsync(default));
        Assert.Equal(3, handler.Count);
        Assert.True(manager.Resume(job.Id));
        Assert.False(manager.Resume(job.Id));

        var done = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Completed, done.State);
        Assert.Equal(expected, done.VerifiedSha256);
        Assert.True(done.IntegrityChecked);
        Assert.Equal(_payload, await File.ReadAllBytesAsync(Path.Combine(_folder, "inert.bin")));
        Assert.Empty(Directory.GetFiles(_folder, "*.parux-part*"));
        Assert.Equal(4, handler.Count);
    }

    [Fact]
    public async Task A_partial_interrupted_while_receiving_the_body_can_pause_even_without_retry_budget()
    {
        using var handler = new Attempts((_, _) => FirstResponse());
        using var manager = Make(handler, retryCount: 0);
        manager.Enqueue(new(Address, _folder));
        var paused = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Paused, paused.State);
        Assert.Equal(1, handler.Count);
        Assert.Equal(_payload[..PrefixSize], await File.ReadAllBytesAsync(Part));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_full_replacement_resumes_only_the_new_representation(bool explicitResume)
    {
        const int replacementPrefixSize = 3072;
        const string replacementTag = "\"fixture-v2\"";
        byte[] replacement = _payload.Select(value => (byte)(value ^ 0x5a)).Concat(new byte[127]).ToArray();
        string expected = Convert.ToHexStringLower(SHA256.HashData(replacement));
        string identity = "v1:" + Convert.ToHexStringLower(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Address + "\n" + expected)));

        string? restartRange = null, restartValidator = null, continuationRange = null, continuationValidator = null;
        string? continuationIdentity = null;
        byte[]? continuationPrefix = null;
        using var handler = new Attempts((request, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            if (attempt == 2)
            {
                restartRange = request.Headers.Range?.ToString();
                restartValidator = request.Headers.IfRange?.ToString();
                var content = new StreamContent(new EndedBody(replacement[..replacementPrefixSize]));
                content.Headers.ContentLength = replacement.Length;
                var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                full.Headers.ETag = new EntityTagHeaderValue(replacementTag);
                return full;
            }

            continuationRange = request.Headers.Range?.ToString();
            continuationValidator = request.Headers.IfRange?.ToString();
            continuationPrefix = File.Exists(Part) ? File.ReadAllBytes(Part) : null;
            continuationIdentity = File.Exists(Part + ".identity") ? File.ReadAllText(Part + ".identity") : null;
            var remaining = new ByteArrayContent(replacement[replacementPrefixSize..]);
            remaining.Headers.ContentRange = new ContentRangeHeaderValue(
                replacementPrefixSize, replacement.Length - 1, replacement.Length);
            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = remaining };
            partial.Headers.ETag = new EntityTagHeaderValue(replacementTag);
            return partial;
        });

        using var manager = Make(handler, retryCount: explicitResume ? 1 : 2);
        var job = manager.Enqueue(new(Address, _folder, ExpectedSha256: expected));
        if (explicitResume)
        {
            var paused = await FinishedAttempt(manager);
            Assert.Equal(GameDownloadStates.Paused, paused.State);
            Assert.Equal(replacementPrefixSize, paused.BytesDone);
            Assert.Equal(replacement.Length, paused.TotalBytes);
            Assert.Equal(2, handler.Count);
            Assert.Equal(replacement[..replacementPrefixSize], await File.ReadAllBytesAsync(Part));
            Assert.Equal(replacementTag, await File.ReadAllTextAsync(Part + ".validator"));
            Assert.Equal(identity, await File.ReadAllTextAsync(Part + ".identity"));
            Assert.False(File.Exists(Path.Combine(_folder, "inert.bin")));
            Assert.Equal(0, await manager.ResumeGamingPausedAsync(default));
            Assert.True(manager.Resume(job.Id));
        }

        var done = await FinishedAttempt(manager);
        Assert.Equal($"bytes={PrefixSize}-", restartRange);
        Assert.Equal(Tag, restartValidator);
        Assert.Equal($"bytes={replacementPrefixSize}-", continuationRange);
        Assert.Equal(replacementTag, continuationValidator);
        Assert.Equal(replacement[..replacementPrefixSize], continuationPrefix);
        Assert.Equal(identity, continuationIdentity);
        Assert.Equal(GameDownloadStates.Completed, done.State);
        Assert.Equal(3, handler.Count);
        Assert.Equal(replacement.Length, done.BytesDone);
        Assert.Equal(replacement.Length, done.TotalBytes);
        Assert.Equal(expected, done.VerifiedSha256);
        Assert.True(done.IntegrityChecked);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(Path.Combine(_folder, "inert.bin")));
        Assert.Empty(Directory.GetFiles(_folder, "*.parux-part*"));
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("weak", false)]
    [InlineData("weak", true)]
    [InlineData("unsaved", false)]
    [InlineData("unsaved", true)]
    public async Task A_full_replacement_without_saved_strong_evidence_can_complete_but_cannot_resume(
        string mode, bool interrupted)
    {
        const int secondPrefix = 3072;
        byte[] replacement = _payload.Select(value => (byte)(value ^ 0x5a)).ToArray();
        byte[] third = _payload.Select(value => (byte)(value ^ 0xc3)).ToArray();
        string? retryRange = null, retryIfRange = null;
        bool oldReplacementStillExists = false;
        using var handler = new Attempts((request, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            if (attempt == 2)
            {
                HttpContent content = interrupted
                    ? new StreamContent(new EndedBody(replacement[..secondPrefix]))
                    : new ByteArrayContent(replacement);
                content.Headers.ContentLength = replacement.Length;
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                if (mode != "missing")
                    response.Headers.ETag = new EntityTagHeaderValue("\"fixture-v2\"", isWeak: mode == "weak");
                return response;
            }

            retryRange = request.Headers.Range?.ToString();
            retryIfRange = request.Headers.IfRange?.ToString();
            oldReplacementStillExists = File.Exists(Part);
            if (mode == "unsaved") Directory.Delete(Part + ".validator");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(third) };
        });
        using var manager = new GameDownloadManager(new HttpClient(handler), () => false, _ =>
        {
            // Create the obstruction after the old validator was retired but
            // before the downloader can persist the new strong validator.
            if (handler.Count == 2 && mode == "unsaved")
                Directory.CreateDirectory(Part + ".validator");
            return long.MaxValue;
        }, historyPath: null, retryDelays: [TimeSpan.Zero, TimeSpan.Zero]);
        manager.Enqueue(new(Address, _folder));

        var done = await FinishedAttempt(manager);

        Assert.Equal(GameDownloadStates.Completed, done.State);
        Assert.Equal(interrupted ? 3 : 2, handler.Count);
        Assert.Null(retryRange);
        Assert.Null(retryIfRange);
        Assert.False(oldReplacementStillExists);
        Assert.False(done.IntegrityChecked);
        Assert.Equal(interrupted ? third : replacement, await File.ReadAllBytesAsync(Path.Combine(_folder, "inert.bin")));
    }

    [Fact]
    public async Task A_full_replacement_cannot_publish_new_evidence_when_its_old_partial_cannot_be_retired()
    {
        string prior = Path.Combine(_folder, "retained.bin");
        byte[]? identity = null, validator = null;
        using var handler = new Attempts((_, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            identity = File.ReadAllBytes(Part + ".identity");
            validator = File.ReadAllBytes(Part + ".validator");
            // An ordinary directory cannot be removed by File.Delete on either
            // platform. Preserve the old bytes separately so this has no OS lock timing.
            File.Move(Part, prior);
            Directory.CreateDirectory(Part);
            File.WriteAllText(Path.Combine(Part, "marker.txt"), "keep this fixture");
            var full = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) };
            full.Headers.ETag = new EntityTagHeaderValue("\"fixture-v2\"");
            return full;
        });
        using var manager = Make(handler, retryCount: 1);
        manager.Enqueue(new(Address, _folder));

        var failed = await FinishedAttempt(manager);

        Assert.Equal(GameDownloadStates.Failed, failed.State);
        Assert.Contains("could not be retired", failed.Reason, StringComparison.Ordinal);
        Assert.Equal(2, handler.Count);
        Assert.Equal(_payload[..PrefixSize], await File.ReadAllBytesAsync(prior));
        Assert.Equal("keep this fixture", await File.ReadAllTextAsync(Path.Combine(Part, "marker.txt")));
        Assert.Equal(identity, await File.ReadAllBytesAsync(Part + ".identity"));
        Assert.Equal(validator, await File.ReadAllBytesAsync(Part + ".validator"));
        Assert.False(File.Exists(Path.Combine(_folder, "inert.bin")));
    }

    [Theory]
    [InlineData(200, "full response")]
    [InlineData(416, "no longer accepts this range")]
    public async Task Owner_resuming_a_held_range_cannot_authorize_a_full_restart(int refusedStatus, string reason)
    {
        using var handler = new Attempts((request, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            Assert.Equal($"bytes={PrefixSize}-", request.Headers.Range?.ToString());
            Assert.Equal(Tag, request.Headers.IfRange?.ToString());
            return attempt == 2 ? new HttpResponseMessage((HttpStatusCode)refusedStatus)
                { Content = new ByteArrayContent(_payload) } : RemainingResponse();
        });
        using var manager = Make(handler, retryCount: 0);
        string expected = Convert.ToHexStringLower(SHA256.HashData(_payload));
        var job = manager.Enqueue(new(Address, _folder, ExpectedSha256: expected));
        Assert.Equal(GameDownloadStates.Paused, (await FinishedAttempt(manager)).State);
        var owned = new[] { Part, Part + ".identity", Part + ".validator" }.ToDictionary(path => path, File.ReadAllBytes);

        Assert.True(manager.Resume(job.Id));
        var held = await FinishedAttempt(manager);

        Assert.Equal(GameDownloadStates.Paused, held.State);
        Assert.Contains(reason, held.Reason, StringComparison.Ordinal);
        Assert.Equal(2, handler.Count);
        foreach (var (path, bytes) in owned) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.False(File.Exists(Path.Combine(_folder, "inert.bin")));
        Assert.Equal(0, await manager.ResumeGamingPausedAsync(default));
        Assert.True(manager.Resume(job.Id));
        var completed = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Completed, completed.State);
        Assert.True(completed.IntegrityChecked);
        Assert.Equal(expected, completed.VerifiedSha256);
        Assert.Equal(_payload, await File.ReadAllBytesAsync(Path.Combine(_folder, "inert.bin")));
        Assert.Equal(3, handler.Count);
    }

    [Theory]
    [InlineData(503, "no-etag")]
    [InlineData(503, "weak-etag")]
    [InlineData(503, "other-identity")]
    [InlineData(503, "no-progress")]
    [InlineData(401, "owned")]
    [InlineData(404, "owned")]
    public async Task Only_transient_failures_with_owned_usable_staging_are_resumable(int status, string mode)
    {
        using var handler = new Attempts((_, attempt) =>
        {
            if (attempt == 1 && mode != "no-progress") return FirstResponse(mode);
            // Only edit the identity on the last request so the transport cannot clear that fixture
            // before the retry-exhaustion guard checks it.
            if (attempt == 3 && mode == "other-identity")
                File.WriteAllText(Part + ".identity", "v1:" + new string('0', 64));
            return new HttpResponseMessage((HttpStatusCode)status);
        });
        using var manager = Make(handler);
        var job = manager.Enqueue(new(Address, _folder));
        var failed = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Failed, failed.State);
        Assert.False(manager.Resume(job.Id));
        Assert.False(File.Exists(Path.Combine(_folder, "inert.bin")));
        if (mode == "other-identity")
        {
            Assert.Equal(_payload[..PrefixSize], await File.ReadAllBytesAsync(Part));
            Assert.Equal("v1:" + new string('0', 64), await File.ReadAllTextAsync(Part + ".identity"));
        }
    }

    [Fact]
    public async Task Manual_resume_refuses_replaced_staging_without_touching_it()
    {
        using var handler = new Attempts((_, attempt) => attempt == 1 ? FirstResponse() : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var manager = Make(handler);
        var job = manager.Enqueue(new(Address, _folder));
        Assert.Equal(GameDownloadStates.Paused, (await FinishedAttempt(manager)).State);
        byte[] unrelated = new byte[PrefixSize];
        await File.WriteAllBytesAsync(Part, unrelated);
        File.SetLastWriteTimeUtc(Part, File.GetLastWriteTimeUtc(Part).AddMinutes(-1));
        Assert.False(manager.Resume(job.Id));
        Assert.Equal(3, handler.Count);
        Assert.Equal(unrelated, await File.ReadAllBytesAsync(Part));
        Assert.True(manager.CancelOrRemove(job.Id));
        Assert.Equal(unrelated, await File.ReadAllBytesAsync(Part));
    }

    [Fact]
    public async Task A_change_while_the_explicit_range_is_in_flight_does_not_append_or_delete()
    {
        byte[] replacement = new byte[PrefixSize];
        using var handler = new Attempts((_, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            if (attempt < 4) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            File.WriteAllBytes(Part, replacement);
            File.SetLastWriteTimeUtc(Part, File.GetLastWriteTimeUtc(Part).AddMinutes(-1));
            return RemainingResponse();
        });
        using var manager = Make(handler);
        var job = manager.Enqueue(new(Address, _folder));
        Assert.Equal(GameDownloadStates.Paused, (await FinishedAttempt(manager)).State);
        Assert.True(manager.Resume(job.Id));
        var held = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Paused, held.State);
        Assert.Contains("changed", held.Reason, StringComparison.Ordinal);
        Assert.Equal(4, handler.Count);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(Part));
        Assert.True(manager.CancelOrRemove(job.Id));
        Assert.Equal(replacement, await File.ReadAllBytesAsync(Part));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manual_resume_holds_the_owned_partial_if_the_uri_or_validator_changes(bool redirect)
    {
        using var handler = new Attempts((_, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            if (attempt < 4) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (!redirect)
            {
                HttpResponseMessage changed = RemainingResponse();
                changed.Headers.ETag = new EntityTagHeaderValue("\"different-version\"");
                return changed;
            }
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("/other-inert.bin", UriKind.Relative);
            return response;
        });
        using var manager = Make(handler);
        var job = manager.Enqueue(new(Address, _folder));
        Assert.Equal(GameDownloadStates.Paused, (await FinishedAttempt(manager)).State);
        Assert.True(manager.Resume(job.Id));
        var held = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Paused, held.State);
        Assert.Contains(redirect ? "redirected" : "strong validator", held.Reason, StringComparison.Ordinal);
        Assert.Equal(4, handler.Count);
        Assert.Equal(_payload[..PrefixSize], await File.ReadAllBytesAsync(Part));
        Assert.Equal(0, await manager.ResumeGamingPausedAsync(default));
    }

    [Theory]
    [InlineData("missing-etag")]
    [InlineData("weak-etag")]
    [InlineData("missing-range")]
    [InlineData("wrong-start")]
    [InlineData("wrong-unit")]
    [InlineData("wrong-total")]
    public async Task An_incomplete_resume_response_keeps_the_owned_prefix_and_sidecars(string mode)
    {
        using var handler = new Attempts((_, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            if (attempt < 4) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            HttpResponseMessage bad = RemainingResponse();
            switch (mode)
            {
                case "missing-etag": bad.Headers.ETag = null; break;
                case "weak-etag": bad.Headers.ETag = new EntityTagHeaderValue(Tag, true); break;
                case "missing-range": bad.Content.Headers.ContentRange = null; break;
                case "wrong-unit": bad.Content.Headers.ContentRange!.Unit = "records"; break;
                case "wrong-total":
                    bad.Content.Headers.ContentRange = new ContentRangeHeaderValue(PrefixSize, _payload.Length, _payload.Length + 1);
                    break;
                case "wrong-start":
                    bad.Content.Headers.ContentRange = new ContentRangeHeaderValue(PrefixSize + 1, _payload.Length - 1, _payload.Length);
                    break;
            }
            return bad;
        });
        using var manager = Make(handler);
        var job = manager.Enqueue(new(Address, _folder));
        Assert.Equal(GameDownloadStates.Paused, (await FinishedAttempt(manager)).State);
        var owned = new[] { Part, Part + ".identity", Part + ".validator" }.ToDictionary(path => path, File.ReadAllBytes);
        Assert.True(manager.Resume(job.Id));
        var held = await FinishedAttempt(manager);

        Assert.Equal(GameDownloadStates.Paused, held.State);
        Assert.Contains(mode.EndsWith("etag", StringComparison.Ordinal) ? "strong validator" : "misaligned range",
            held.Reason, StringComparison.Ordinal);
        foreach (var (path, bytes) in owned) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.False(File.Exists(Path.Combine(_folder, "inert.bin")));
        Assert.Equal(0, await manager.ResumeGamingPausedAsync(default));
        Assert.Equal(4, handler.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Final_checksum_or_space_failures_never_enter_the_retry_pause_lane(bool badChecksum)
    {
        using var handler = new Attempts((_, attempt) => attempt == 1 ? FirstResponse() : RemainingResponse());
        using var manager = new GameDownloadManager(new HttpClient(handler), () => false,
            _ => badChecksum || handler.Count == 1 ? long.MaxValue : 0,
            historyPath: null, retryDelays: [TimeSpan.Zero]);
        var job = manager.Enqueue(new(Address, _folder, ExpectedSha256: badChecksum ? new string('0', 64) : null));
        var failed = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Failed, failed.State);
        Assert.Contains(badChecksum ? "SHA-256" : "free disk space", failed.Reason, StringComparison.Ordinal);
        Assert.False(manager.Resume(job.Id));
        Assert.False(File.Exists(Path.Combine(_folder, "inert.bin")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edited_prefix_with_the_same_length_and_timestamp_is_not_appended_or_removed(bool editInFlight)
    {
        byte[] replacement = Enumerable.Repeat((byte)42, PrefixSize).ToArray();
        DateTime savedWriteTime = default;
        void EditPrefix()
        {
            File.WriteAllBytes(Part, replacement);
            File.SetLastWriteTimeUtc(Part, savedWriteTime);
            Assert.Equal(savedWriteTime, File.GetLastWriteTimeUtc(Part));
        }
        using var handler = new Attempts((_, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            if (attempt < 4) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (editInFlight) EditPrefix();
            return RemainingResponse();
        });
        using var manager = Make(handler);
        // No expected checksum: the new prefix ownership proof is what must refuse continuation.
        var job = manager.Enqueue(new(Address, _folder));
        Assert.Equal(GameDownloadStates.Paused, (await FinishedAttempt(manager)).State);
        savedWriteTime = File.GetLastWriteTimeUtc(Part);
        var sidecars = new[] { Part + ".identity", Part + ".validator" }.ToDictionary(path => path, File.ReadAllBytes);
        if (!editInFlight) EditPrefix();

        Assert.True(manager.Resume(job.Id));
        var held = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Paused, held.State);
        Assert.Contains("changed", held.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(Part));
        foreach (var (path, bytes) in sidecars) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.False(File.Exists(Path.Combine(_folder, "inert.bin")));
        Assert.Equal(0, await manager.ResumeGamingPausedAsync(default));
        Assert.True(manager.CancelOrRemove(job.Id));
        Assert.Equal(replacement, await File.ReadAllBytesAsync(Part));
        foreach (var (path, bytes) in sidecars) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Gaming_during_explicit_resume_preserves_the_prefix_without_automatic_restart()
    {
        bool gaming = false;
        using var handler = new Attempts((_, attempt) =>
        {
            if (attempt == 1) return FirstResponse();
            if (attempt < 4) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            gaming = true;
            return RemainingResponse();
        });
        using var manager = Make(handler, () => gaming);
        var job = manager.Enqueue(new(Address, _folder));
        Assert.Equal(GameDownloadStates.Paused, (await FinishedAttempt(manager)).State);
        Assert.True(manager.Resume(job.Id));
        var held = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Paused, held.State);
        Assert.Contains("Click Resume", held.Reason, StringComparison.Ordinal);
        Assert.Equal(_payload[..PrefixSize], await File.ReadAllBytesAsync(Part));
        Assert.False(File.Exists(Path.Combine(_folder, "inert.bin")));
        gaming = false;
        Assert.Equal(0, await manager.ResumeGamingPausedAsync(default));
        Assert.Equal(4, handler.Count);
    }

    [Fact]
    public async Task A_resumed_legacy_prefix_does_not_acquire_in_process_byte_proof()
    {
        var preexisting = new GameDownloadJob
        {
            Id = Guid.NewGuid().ToString("N"), Url = new Uri(Address), Directory = _folder, FileName = "inert.bin"
        };
        await File.WriteAllBytesAsync(Part, _payload[..PrefixSize]);
        GameDownloadManager.WriteResumeIdentity(preexisting);
        await File.WriteAllTextAsync(Part + ".validator", Tag);
        const int Additional = 1024;
        using var handler = new Attempts((request, attempt) =>
        {
            if (attempt != 1) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            Assert.Equal($"bytes={PrefixSize}-", request.Headers.Range?.ToString());
            var content = new StreamContent(new EndedBody(_payload[PrefixSize..(PrefixSize + Additional)]));
            content.Headers.ContentRange = new ContentRangeHeaderValue(PrefixSize, _payload.Length - 1, _payload.Length);
            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
            partial.Headers.ETag = new EntityTagHeaderValue(Tag);
            return partial;
        });
        using var manager = Make(handler);
        var job = manager.Enqueue(new(Address, _folder));
        var failed = await FinishedAttempt(manager);
        Assert.Equal(GameDownloadStates.Failed, failed.State);
        Assert.Equal(PrefixSize + Additional, failed.BytesDone);
        Assert.Equal(_payload[..(PrefixSize + Additional)], await File.ReadAllBytesAsync(Part));
        Assert.False(manager.Resume(job.Id));
    }

    private HttpResponseMessage FirstResponse(string mode = "owned")
    {
        // Deliberately short but otherwise ordinary content: exact known prefix is produced by
        // the real transport, followed by a simulated network ResponseEnded read error.
        var content = new StreamContent(new EndedBody(_payload[..PrefixSize]));
        content.Headers.ContentLength = _payload.Length;
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        if (mode != "no-etag")
            response.Headers.ETag = new EntityTagHeaderValue(Tag, isWeak: mode == "weak-etag");
        return response;
    }

    private HttpResponseMessage RemainingResponse()
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(_payload[PrefixSize..])
        };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(PrefixSize, _payload.Length - 1, _payload.Length);
        response.Headers.ETag = new EntityTagHeaderValue(Tag);
        return response;
    }

    private static GameDownloadManager Make(Attempts handler, Func<bool>? gaming = null, int retryCount = 2) =>
        new(new HttpClient(handler), gaming ?? (() => false), _ => long.MaxValue,
            historyPath: null, retryDelays: Enumerable.Repeat(TimeSpan.Zero, retryCount).ToArray()) { MaxConcurrent = 1 };

    private static async Task<GameDownloadDto> FinishedAttempt(GameDownloadManager manager)
    {
        Assert.True(await manager.WhenIdleAsync(TimeSpan.FromSeconds(5)));
        return Assert.Single(manager.List());
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private sealed class Attempts(Func<HttpRequestMessage, int, HttpResponseMessage> response) : HttpMessageHandler
    {
        private int _attempts;
        public int Count => Volatile.Read(ref _attempts);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(Address, request.RequestUri?.AbsoluteUri);
            return Task.FromResult(response(request, Interlocked.Increment(ref _attempts)));
        }
    }

    private sealed class EndedBody(byte[] prefix) : MemoryStream(prefix)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length
                ? ValueTask.FromException<int>(new HttpIOException(HttpRequestError.ResponseEnded, "Synthetic early body end"))
                : base.ReadAsync(buffer, cancellationToken);
    }
}
