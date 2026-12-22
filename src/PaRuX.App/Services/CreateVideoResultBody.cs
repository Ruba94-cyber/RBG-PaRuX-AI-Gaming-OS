using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>One read of an existing completed Create job; never submits or attaches a job.</summary>
internal static class CreateVideoResultBody
{
    // Match the existing Core inline artifact ceiling. Path-only results are not admitted.
    internal const long MaximumInlineBytes = 512L * 1024 * 1024;
    private const int MaximumStatusBytes = 32 * 1024;

    internal static async Task<bool> ReadAsync(CreateVideoJobReview review, HttpClient http,
        Func<WorkflowQueueIdentity?> readIdentity, Func<bool> ownsVisit,
        Func<HttpResponseMessage, long, Func<bool>, CancellationToken, Task<bool>> receive, CancellationToken ct)
    {
        bool Current() => !ct.IsCancellationRequested && ownsVisit() && readIdentity() == review.Core;
        if (!Current() || !MediaJobReceiptPolicy.IsJobId(review.Id)) return false;
        using (var request = Get("/api/v2/mobile/media-jobs/"))
        {
            if (!Current()) return false;
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!Current() || !HasWholeType(response, "application/json")) return false;
            var headers = response.Content.Headers;
            bool declared = headers.NonValidated.Contains("Content-Length");
            long? length = Length(response, 1, MaximumStatusBytes);
            var wire = response.Headers.NonValidated;
            bool transfer = wire.TryGetValues("Transfer-Encoding", out var transfers);
            if ((declared && (length is null || transfer)) ||
                (transfer && (transfers.Count != 1 || !string.Equals(transfers.First(), "chunked", StringComparison.OrdinalIgnoreCase))))
                return false;

            // ASP.NET Results.Ok may stream a small JSON status without declaring length.
            // Over-read one byte in a fixed buffer to refuse overflow, never buffer an asset here.
            byte[] bytes = new byte[MaximumStatusBytes + 1];
            await using Stream input = await response.Content.ReadAsStreamAsync(ct);
            int read = await input.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, false, ct);
            if (read is < 1 or > MaximumStatusBytes || (declared && length != read)
                || !Current() || !CompletedInline(bytes.AsMemory(0, read), review.Id)) return false;
        }

        using var asset = Get("/api/v1/media/");
        if (!Current()) return false;
        using HttpResponseMessage result = await http.SendAsync(asset, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!Current() || !HasWholeType(result, "video/mp4") || result.Headers.NonValidated.Contains("Transfer-Encoding")
            || Length(result, 24, MaximumInlineBytes) is not long bytesExpected) return false;
        return await receive(result, bytesExpected, Current, ct);

        HttpRequestMessage Get(string prefix)
        {
            var message = new HttpRequestMessage(HttpMethod.Get, new Uri(review.Core.Endpoint, prefix + review.Id));
            message.Headers.Add("X-PaRuX-Token", review.Core.OwnerToken);
            return message;
        }
    }

    private static bool HasWholeType(HttpResponseMessage response, string mime)
    {
        var headers = response.Content.Headers;
        return response.StatusCode == HttpStatusCode.OK
            && !headers.NonValidated.Contains("Content-Range") && !response.Headers.NonValidated.Contains("Content-Range")
            && !headers.NonValidated.Contains("Content-Encoding") && !response.Headers.NonValidated.Contains("Content-Encoding")
            && headers.NonValidated.TryGetValues("Content-Type", out var types) && types.Count == 1
            && string.Equals(headers.ContentType?.MediaType, mime, StringComparison.OrdinalIgnoreCase);
    }

    private static long? Length(HttpResponseMessage response, long minimum, long maximum)
    {
        var headers = response.Content.Headers;
        return headers.NonValidated.TryGetValues("Content-Length", out var sizes) && sizes.Count == 1
            && long.TryParse(sizes.First(), NumberStyles.None, CultureInfo.InvariantCulture, out long length)
            && length >= minimum && length <= maximum ? length : null;
    }

    private static bool CompletedInline(ReadOnlyMemory<byte> bytes, string id)
    {
        // Accept only canonical, unambiguous fields. The metadata lane never provides the asset itself.
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            return Match("id", id) && Match("type", "video") && Match("status", "completed")
                && Match("mobileContentAvailability", "inline");

            bool Match(string field, string value)
            {
                bool exact = false;
                foreach (var member in root.EnumerateObject())
                    if (member.Name.Equals(field, StringComparison.OrdinalIgnoreCase))
                    {
                        if (exact || !member.NameEquals(field) || member.Value.ValueKind != JsonValueKind.String
                            || member.Value.GetString() != value) return false;
                        exact = true;
                    }
                return exact;
            }
        }
        catch (JsonException) { return false; }
    }

    internal static async Task<bool> CopyAsync(Stream source, Stream stage, long length, Func<bool> current, CancellationToken ct)
    {
        if (!current() || length is < 24 or > MaximumInlineBytes || !stage.CanRead || !stage.CanWrite
            || !stage.CanSeek || stage.Position != 0 || stage.Length != 0) return false;
        byte[] buffer = new byte[256 * 1024];
        for (long copied = 0; copied < length;)
        {
            if (!current()) return false;
            int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length - copied, buffer.Length)), ct);
            if (!current() || read == 0) return false;
            await stage.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
        }
        if (!current() || await source.ReadAsync(buffer.AsMemory(0, 1), ct) != 0 || !current() || stage.Length != length)
            return false;
        try { await CompleteMp4Envelope.RequireCompleteAsync(stage, ct, refuseKnownAudioOnly: true); }
        catch (InvalidDataException) { return false; }
        return current() && stage.Length == length;
    }
}
