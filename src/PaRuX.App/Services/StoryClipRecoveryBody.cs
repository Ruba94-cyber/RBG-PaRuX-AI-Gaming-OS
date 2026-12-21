using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class StoryClipRecoveryBody
{
    internal sealed record Receipt(long Length, string Digest);

    internal static Receipt? ReadReceipt(HttpResponseMessage response, string jobId, Func<bool> ownsPeer)
    {
        var headers = response.Content.Headers;
        if (!ownsPeer() || response.StatusCode != HttpStatusCode.OK
            || headers.NonValidated.Contains("Content-Range") || response.Headers.NonValidated.Contains("Content-Range")
            || headers.NonValidated.Contains("Content-Encoding") || response.Headers.NonValidated.Contains("Content-Encoding")
            || response.Headers.NonValidated.Contains("Transfer-Encoding")
            || !headers.NonValidated.TryGetValues("Content-Length", out var lengths) || lengths.Count != 1
            || !long.TryParse(lengths.First(), NumberStyles.None, CultureInfo.InvariantCulture, out long length)
            || length is < StoryExportBody.MinimumBytes or > StoryClipRecoveryRequest.MaximumBytes
            || headers.ContentType?.MediaType != "video/mp4"
            || ReadSingle("X-PaRuX-Story-Job") != jobId
            || ReadSingle("X-PaRuX-Story-SHA256") is not { } digest || !ChatCharacterReferencePolicy.IsDigest(digest))
            return null;
        return new(length, digest);

        string? ReadSingle(string name) =>
            response.Headers.NonValidated.TryGetValues(name, out var values) && values.Count == 1 ? values.First() : null;
    }

    internal static bool MatchesOriginal(Receipt actual, Receipt accepted) =>
        actual.Length == accepted.Length && ChatCharacterReferencePolicy.IsDigest(accepted.Digest)
        && string.Equals(actual.Digest, accepted.Digest, StringComparison.OrdinalIgnoreCase);

    internal static async Task<bool> CopyAsync(HttpResponseMessage response, Stream stage, Receipt receipt,
        Func<bool> ownsPeer, CancellationToken ct)
    {
        if (!ownsPeer()) return false;
        await using Stream input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return ownsPeer() && await StoryExportBody.TryCopyAsync(input, stage, receipt.Length,
            Convert.FromHexString(receipt.Digest), ct).ConfigureAwait(false) && ownsPeer();
    }
}
