using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

internal static class ReviewedAuditHttpBody
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true
    };

    internal static async Task<T> ReadAsync<T>(HttpResponseMessage response, int limit, CancellationToken ct,
        HttpStatusCode expectedStatus = HttpStatusCode.OK)
    {
        ct.ThrowIfCancellationRequested();
        HttpContent content = response.Content;
        if (response.StatusCode != expectedStatus
            || content.Headers.NonValidated.Contains("Content-Range")
            || !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw Unavailable();

        long? expectedBytes = null;
        if (content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths))
        {
            if (lengths.Count != 1
                || !long.TryParse(lengths.First(), NumberStyles.None, CultureInfo.InvariantCulture, out long length)
                || length <= 0 || length > limit)
                throw Unavailable();
            expectedBytes = length;
        }

        await content.LoadIntoBufferAsync(limit, ct).ConfigureAwait(false);
        // Inspect the exact buffered bytes before deserializing that same content.
        using var buffered = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (buffered.Length == 0 || (expectedBytes is long advertised && buffered.Length != advertised))
            throw Unavailable();
        return await content.ReadFromJsonAsync<T>(Wire, ct).ConfigureAwait(false) ?? throw Unavailable();
    }

    private static LocalAiException Unavailable() => new("Local audit response unavailable.");
}
