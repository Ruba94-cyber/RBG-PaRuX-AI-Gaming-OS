using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Validate the bounded reply from the explicitly admitted vLLM render endpoint.</summary>
internal static class VllmRenderedPromptCount
{
    internal static int? TryRead(ReadOnlyMemory<byte> response, string model, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using JsonDocument document = JsonDocument.Parse(response,
                new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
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
        catch (JsonException)
        {
            return null;
        }
    }
}
