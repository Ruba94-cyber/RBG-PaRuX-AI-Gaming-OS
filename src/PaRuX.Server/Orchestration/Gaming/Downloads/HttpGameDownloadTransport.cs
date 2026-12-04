using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Downloads;

/// <summary>HTTP(S) transfer with resume, redirects that obey the same URL rules, and size/space limits.</summary>
internal sealed class HttpGameDownloadTransport : IGameDownloadTransport
{
    private const int MaxRedirects = 5;
    private readonly HttpClient _http;
    private readonly ConditionalWeakTable<GameDownloadJob, EntityTagHeaderValue> _directValidators = new();

    // Still participates in the ordinary bounded retry loop. Only the real HTTP transport
    // marks network/status failures; local staging, hashing and publication I/O stay terminal.
    internal sealed class TransientFailure(Exception? inner = null, HttpStatusCode? status = null)
        : HttpRequestException("The HTTP transfer was interrupted.", inner, status);

    internal bool HasDirectValidator(GameDownloadJob job, EntityTagHeaderValue tag) =>
        _directValidators.TryGetValue(job, out var known) && known.Equals(tag);

    public HttpGameDownloadTransport(HttpClient http) => _http = http;

    public Task AbandonAsync(GameDownloadJob job, CancellationToken ct) => Task.CompletedTask;

    public Task FetchAsync(GameDownloadTransferContext context, CancellationToken ct) =>
        FetchAsync(context, directResume: false, ct);

    internal async Task FetchAsync(GameDownloadTransferContext context, bool directResume, CancellationToken ct)
    {
        GameDownloadJob e = context.Job;
        Uri url = e.Url ?? throw new GameDownloadException("Enter a valid web address.");
        // Never follow a user-placed symbolic link as a partial download target.
        // The destination directory was validated at enqueue, but the part file
        // may have been replaced since then.
        GameDownloadManager.EnsureSafeDownloadPaths(e);
        var priorPart = new FileInfo(e.PartPath);
        long existing = priorPart.Exists ? priorPart.Length : 0;
        DateTime? directWriteTime = directResume && existing > 0 ? priorPart.LastWriteTimeUtc : null;
        // A filename is not a source identity. Never append an old partial from a
        // different URL or checksum, even when its server happens to accept Range.
        bool sourceMatches = existing > 0 && GameDownloadManager.ResumeIdentityMatches(e);
        if (directResume && (!sourceMatches || ResumeValidator.Read(e.PartPath) is not { } savedTag ||
            !HasDirectValidator(e, savedTag)))
            throw new GameDownloadPausedException("The saved partial changed. PaRuX kept it untouched and did not resume.");
        if (existing > 0 && !sourceMatches)
        {
            GameDownloadManager.CleanPartial(e);
            existing = 0;
        }
        if (existing == 0)
        {
            _directValidators.Remove(e);
            GameDownloadManager.WriteResumeIdentity(e);
        }
        GameDownloadManager.EnsureSafeDownloadPaths(e);
        EntityTagHeaderValue? validator = ResumeValidator.Read(e.PartPath);

        var (downloadResponse, redirected) = await SendFollowingRedirectsAsync(e, url, existing, validator, directResume, ct).ConfigureAwait(false);
        using HttpResponseMessage response = downloadResponse;
        if (directResume)
        {
            GameDownloadManager.EnsureSafeDownloadPaths(e);
            var current = new FileInfo(e.PartPath);
            if (!current.Exists || current.Length != existing || current.LastWriteTimeUtc != directWriteTime ||
                !GameDownloadManager.ResumeIdentityMatches(e) || validator is null ||
                !validator.Equals(ResumeValidator.Read(e.PartPath)))
                throw new GameDownloadPausedException("The saved partial changed. PaRuX kept it untouched and did not resume.");
        }
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
        {
            if (directResume)
                throw new GameDownloadPausedException("The server no longer accepts this range. The saved partial was kept; the download did not continue.");
            // An ordinary partial no longer matches the server: start again from zero.
            GameDownloadManager.CleanPartial(e);
            throw new HttpRequestException("range not satisfiable");
        }
        if (!response.IsSuccessStatusCode)
        {
            int code = (int)response.StatusCode;
            // Timeouts, rate limits and server errors are temporary: retry. Anything else (404, 403...) will not change.
            if (code is 408 or 429 or >= 500)
                throw !redirected ? new TransientFailure(status: response.StatusCode)
                    : new HttpRequestException($"The server answered HTTP {code}.", null, response.StatusCode);
            throw new GameDownloadException($"The server answered HTTP {code}.");
        }

        bool resumed = response.StatusCode == HttpStatusCode.PartialContent;
        if (directResume && resumed && (response.Headers.ETag is not { IsWeak: false } responseTag || !responseTag.Equals(validator)))
            throw new GameDownloadPausedException("The server did not return the saved strong validator. The partial was kept; the download did not continue.");
        if (directResume && resumed && !HasExactResumeRange(response.Content.Headers, existing, e.TotalBytes))
            throw new GameDownloadPausedException("The server returned a misaligned range. The partial was kept; the download did not continue.");
        // HTTP 206 is valid only in response to OUR own nonzero Range request.
        // A server supplying unsolicited partial bytes must never cause us to
        // append or publish a truncated file as if it were a complete download.
        if (resumed && (existing == 0 ||
            !ResumeValidator.ContentRangeMatches(response.Content.Headers.ContentRange, existing)))
        {
            GameDownloadManager.CleanPartial(e);
            throw new GameDownloadException("The server supplied an unexpected or misaligned partial response.");
        }
        if (!resumed && existing > 0)
        {
            if (directResume)
                throw new GameDownloadPausedException("The server returned a full response instead of the saved range. The partial was kept.");
            GameDownloadManager.CleanPartial(e); // server ignored the range or the representation changed
            existing = 0;
        }
        if (!resumed)
        {
            _directValidators.Remove(e);
            ResumeValidator.Write(e.PartPath, response.Headers.ETag);
            if (!redirected && response.Headers.ETag is { IsWeak: false } tag)
                _directValidators.Add(e, tag);
        }

        long? total = resumed
            ? response.Content.Headers.ContentRange?.Length
            : response.Content.Headers.ContentLength;
        if (total is > 0 && total > context.MaxFileBytes) throw new GameDownloadException("The file is larger than the allowed maximum.");
        long needed = (total ?? 0) - existing;
        if (needed > 0 && context.FreeBytes(e.Directory) < needed + GameDownloadManager.FreeSpaceMarginBytes) throw new GameDownloadException("Not enough free disk space.");
        context.Report(existing, total);

        GameDownloadManager.EnsureSafeDownloadPaths(e);
        await using (var target = new FileStream(e.PartPath, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, useAsync: true))
        await using (Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        {
            var buffer = new byte[1 << 16];
            long written = existing;
            int read;
            while ((read = await ReadNetworkBodyAsync(source, buffer, redirected, ct).ConfigureAwait(false)) > 0)
            {
                if (context.GamingActive()) throw new OperationCanceledException(); // no transfer competes with a game
                written += read;
                if (written > context.MaxFileBytes) throw new GameDownloadException("The file is larger than the allowed maximum.");
                await context.Throttle(read, ct).ConfigureAwait(false);
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                context.Report(written, null);
            }
            await target.FlushAsync(ct).ConfigureAwait(false);
            if (total is not null && written != total)
                throw !redirected && written < total ? new TransientFailure()
                    : new HttpRequestException("The received file did not match its expected length.");
        }
    }

    private static bool HasExactResumeRange(HttpContentHeaders headers, long existing, long? expectedTotal) =>
        existing > 0 && headers.ContentRange is { From: { } from, To: { } to, Length: { } total } range &&
        string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) &&
        from == existing && total > from && to == total - 1 &&
        (expectedTotal is null || total == expectedTotal) &&
        (headers.ContentLength is null || headers.ContentLength == total - from);

    private static async ValueTask<int> ReadNetworkBodyAsync(Stream source, Memory<byte> buffer, bool redirected, CancellationToken ct)
    {
        try { return await source.ReadAsync(buffer, ct).ConfigureAwait(false); }
        catch (HttpIOException ex) when (!redirected && ex.HttpRequestError is HttpRequestError.ResponseEnded or HttpRequestError.ConnectionError)
        { throw new TransientFailure(ex); }
    }

    private async Task<(HttpResponseMessage Response, bool Redirected)> SendFollowingRedirectsAsync(
        GameDownloadJob job, Uri url, long rangeFrom, EntityTagHeaderValue? validator, bool directResume, CancellationToken ct)
    {
        Uri current = url;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (rangeFrom > 0)
            {
                request.Headers.Range = new RangeHeaderValue(rangeFrom, null);
                if (validator is not null) request.Headers.IfRange = new RangeConditionHeaderValue(validator);
            }
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (hop == 0 && ex.StatusCode is null &&
                ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded)
            { throw new TransientFailure(ex); }
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                response.Dispose();
                if (directResume)
                    throw new GameDownloadPausedException("The server redirected the transfer. The saved partial was kept; the download did not continue.");
                _directValidators.Remove(job); // do not attribute redirected content to the original URL
                Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                GameDownloadManager.ValidateUrl(next.ToString()); // every hop obeys the same rules: no downgrade, no credentials
                current = next;
                continue;
            }
            return (response, hop != 0);
        }
        throw new GameDownloadException("Too many redirects.");
    }
}
