using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal enum MusicComposeLane { Reviewed, ManualLocalInventory }

internal static class ReviewedMusicTransport
{
    internal const string ReviewUnavailable = "Verify the current local music checkpoint in Create > Music. If verification is unavailable, update PaRuX Core.";
    internal const string ReviewedRoute = "/api/v2/music/generate-reviewed";

    // A missing receipt is never an instruction to use the unchanged legacy endpoint.
    internal static Task<MediaAsset> DispatchComposeAsync(MusicComposeLane lane, Guid? expectedReview,
        Func<bool> ownsVisit, Func<Guid, CancellationToken, Task<MediaAsset>> reviewed,
        Func<CancellationToken, Task<MediaAsset>> manual, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ownsVisit()) throw new OperationCanceledException(ct);
        return lane switch
        {
            MusicComposeLane.Reviewed when expectedReview is Guid id && id != Guid.Empty => reviewed(id, ct),
            MusicComposeLane.ManualLocalInventory when expectedReview is null => manual(ct),
            _ => throw new LocalAiException(ReviewUnavailable)
        };
    }

    internal static async Task<MediaAsset> SendReviewedAsync(WorkflowQueueIdentity core,
        Func<WorkflowQueueIdentity?> readIdentity, Func<bool> ownsVisit, HttpClient transport,
        MusicGenerateRequest request, Guid expectedReview, CancellationToken ct)
    {
        bool Current() => ownsVisit() && readIdentity() == core;
        ct.ThrowIfCancellationRequested();
        if (!Current()) throw new OperationCanceledException(ct);
        if (expectedReview == Guid.Empty) throw new LocalAiException(ReviewUnavailable);
        Guid? review;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        using (var status = new HttpRequestMessage(HttpMethod.Get, new Uri(core.Endpoint,
            "/api/v1/media/setup?type=music&discover=true")))
        {
            status.Headers.Add("X-PaRuX-Token", core.OwnerToken);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            ct.ThrowIfCancellationRequested();
            if (!Current()) throw new OperationCanceledException(ct);
            using HttpResponseMessage response = await transport.SendAsync(status, HttpCompletionOption.ResponseHeadersRead,
                budget.Token).ConfigureAwait(false);
            var bytes = await ReadWholeJsonAsync(response, 64 * 1024, budget.Token).ConfigureAwait(false);
            review = bytes is null ? null : ReadReviewedCheckpoint(bytes);
        }

        ct.ThrowIfCancellationRequested();
        if (!Current()) throw new OperationCanceledException(ct);
        if (review != expectedReview) throw new LocalAiException(ReviewUnavailable);

        using var compose = new HttpRequestMessage(HttpMethod.Post, new Uri(core.Endpoint, ReviewedRoute))
        {
            Content = JsonContent.Create(new ReviewedMusicGenerateRequest(expectedReview, request))
        };
        compose.Headers.Add("X-PaRuX-Token", core.OwnerToken);
        ct.ThrowIfCancellationRequested();
        if (!Current()) throw new OperationCanceledException(ct);
        using HttpResponseMessage result = await transport.SendAsync(compose, HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);
        if (readIdentity() != core)
            throw new LocalAiException("The Core changed before music completion was confirmed. Nothing was retried.");
        if (result.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            throw new LocalAiException(ReviewUnavailable);
        if (result.StatusCode == HttpStatusCode.Conflict)
            throw new LocalAiException("Gaming Mode prevented reviewed music generation.");
        var received = await ReadWholeJsonAsync(result, GeneratedMusicFlac.MaximumBase64Characters + 16 * 1024, ct)
            .ConfigureAwait(false);
        if (received is null || readIdentity() != core)
            throw new LocalAiException("Reviewed music generation was not confirmed. Nothing was retried.");
        return JsonSerializer.Deserialize<MediaAsset>(received, ReviewedAssetJson)
            ?? throw new LocalAiException("Reviewed music generation returned no asset.");
    }

    private static readonly JsonSerializerOptions ReviewedAssetJson = new(JsonSerializerDefaults.Web)
        { AllowDuplicateProperties = false };

    internal static Guid? ReadReviewedCheckpoint(byte[] bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            Guid? review = null;
            bool ready = false;
            foreach (var field in document.RootElement.EnumerateObject())
            {
                if (field.Name.Equals("localMusicCheckpointReviewId", StringComparison.OrdinalIgnoreCase))
                {
                    if (!field.NameEquals("localMusicCheckpointReviewId") || review is not null
                        || field.Value.ValueKind != JsonValueKind.String
                        || !Guid.TryParseExact(field.Value.GetString(), "D", out Guid value) || value == Guid.Empty)
                        return null;
                    review = value;
                }
                else if (field.Name.Equals("ready", StringComparison.OrdinalIgnoreCase))
                {
                    if (!field.NameEquals("ready") || ready || field.Value.ValueKind != JsonValueKind.True)
                        return null;
                    ready = true;
                }
            }
            return ready ? review : null;
        }
        catch (JsonException) { return null; }
    }

    private static async Task<byte[]?> ReadWholeJsonAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        HttpContent content = response.Content;
        if (response.StatusCode != HttpStatusCode.OK || content.Headers.Contains("Content-Range")
            || !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return null;
        long? declared = content.Headers.ContentLength;
        if (declared is <= 0 || declared > limit || (declared is null && content.Headers.Contains("Content-Length"))) return null;
        if (declared.HasValue)
        {
            if (!content.Headers.TryGetValues("Content-Length", out var values)) return null;
            using var lengths = values.GetEnumerator();
            if (!lengths.MoveNext() || !long.TryParse(lengths.Current, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long length) || length != declared.Value || lengths.MoveNext())
                return null;
        }
        try
        {
            await content.LoadIntoBufferAsync(limit, ct).ConfigureAwait(false);
            byte[] bytes = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return bytes.Length > 0 && bytes.Length <= limit && (declared is not long count || count == bytes.Length)
                ? bytes : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException) { return null; }
    }
}
