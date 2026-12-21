using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class ReviewedRunControlTransport
{
    internal static async Task SendAsync(HttpClient client, HttpRequestMessage request, Func<bool> ownsReview,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ownsReview()) throw new LocalAiException("The reviewed indexing run changed.");
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ownsReview() || response.StatusCode != HttpStatusCode.NoContent
            || response.Headers.CacheControl?.NoStore != true
            || response.Headers.NonValidated.Contains("Content-Range") || response.Content.Headers.NonValidated.Contains("Content-Range")
            || response.Headers.NonValidated.Contains("Content-Length")
            || (response.Content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths)
                && (lengths.Count != 1 || lengths.ToString() != "0"))
            // HttpClient was configured with a small buffer and the full response
            // was already buffered by SendAsync; this does not read a second reply.
            || (await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)).Length != 0
            || !ownsReview())
            throw new LocalAiException("The reviewed indexing request was not confirmed.");
    }

    internal static ReviewedDocumentIndexProof? ReadProof(JsonElement response)
    {
        if (!Unique(response, "runControlReview", out var proof)
            || !Unique(proof, "registration", out var registration) || registration.ValueKind != JsonValueKind.String
            || !Unique(proof, "stateStamp", out var stamp) || stamp.ValueKind != JsonValueKind.String
            || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(registration.GetString())
            || !ReviewedDocumentSearchScope.IsCanonicalFingerprint(stamp.GetString())) return null;
        return new(registration.GetString(), stamp.GetString());
    }

    internal static Guid? ReadReembedRevision(JsonElement response)
    {
        if (!Unique(response, "reembed", out var job) || !Unique(job, "state", out var state)
            || state.ValueKind != JsonValueKind.String || state.GetString() != "running"
            || !Unique(job, "controlRevision", out var revision) || revision.ValueKind != JsonValueKind.String
            || revision.GetString() is not { Length: 36 } token || !Guid.TryParseExact(token, "D", out Guid parsed)
            || parsed == Guid.Empty || parsed.ToString("D") != token) return null;
        return parsed;
    }

    private static bool Unique(JsonElement owner, string name, out JsonElement value)
    {
        value = default;
        if (owner.ValueKind != JsonValueKind.Object) return false;
        int seen = 0;
        foreach (var property in owner.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (++seen != 1 || property.Name != name) return false;
            value = property.Value;
        }
        return seen == 1;
    }
}
