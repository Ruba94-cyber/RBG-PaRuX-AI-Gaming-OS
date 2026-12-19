using System.Buffers;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Validate the bounded reply from the explicitly admitted vLLM render endpoint.</summary>
internal static class VllmRenderedPromptCount
{
    internal static async Task<int?> TryReadResponseAsync(HttpResponseMessage response, string model,
        int maximumBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // A syntactically valid partial body is not an exact render receipt.
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.Contains("Content-Range")
            || response.Content.Headers.ContentLength > maximumBytes) return null;

        byte[] rented = ArrayPool<byte>.Shared.Rent(maximumBytes + 1);
        try
        {
            using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            int length = 0;
            while (length <= maximumBytes)
            {
                int read = await stream.ReadAsync(rented.AsMemory(length, maximumBytes + 1 - length), ct).ConfigureAwait(false);
                if (read == 0) break;
                length += read;
            }
            if (length > maximumBytes
                || (response.Content.Headers.ContentLength is long declared && declared != length))
                return null;
            return TryRead(rented.AsMemory(0, length), model, ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    internal static int? TryRead(ReadOnlyMemory<byte> response, string model, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using JsonDocument document = JsonDocument.Parse(response,
                new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || HasCaseAliasedEvidence(root)
                || (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null))
                return null;

            // Some supported render replies contain only token_ids. A supplied
            // model must corroborate the exact requested alias, not contradict it.
            if (root.TryGetProperty("model", out var reportedModel)
                && (reportedModel.ValueKind != JsonValueKind.String
                    || !string.Equals(reportedModel.GetString(), model, StringComparison.Ordinal)))
                return null;
            if (!root.TryGetProperty("token_ids", out var ids) || ids.ValueKind != JsonValueKind.Array
                || ids.GetArrayLength() is 0 or > 131_072) return null;
            foreach (JsonElement id in ids.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int value) || value < 0) return null;
            }
            return ids.GetArrayLength();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // An escaped, undecodable model label must not break plain chat
            // merely because its optional rendering receipt is unusable.
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool HasCaseAliasedEvidence(JsonElement root)
    {
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (IsCaseAlias(property, "token_ids") || IsCaseAlias(property, "model") || IsCaseAlias(property, "error"))
                return true;
        }
        return false;

        static bool IsCaseAlias(JsonProperty property, string canonical) =>
            !property.NameEquals(canonical) && string.Equals(property.Name, canonical, StringComparison.OrdinalIgnoreCase);
    }
}
