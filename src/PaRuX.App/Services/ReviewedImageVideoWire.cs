using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class ReviewedImageVideoWire
{
    internal const int MaximumReceiptBytes = 32 * 1024;
    // The existing Core's CompletedMediaArtifact.MaximumInlineBytes is 512 MiB.
    internal const long MaximumInlineBytes = 512L * 1024 * 1024;
    private static readonly JsonSerializerOptions ReceiptOptions = BuildOptions();

    internal static async Task<MediaJobStatus> ReadReceiptAsync(HttpResponseMessage response, HttpStatusCode expectedStatus,
        CancellationToken ct)
    {
        if (response.StatusCode != expectedStatus || !SingleMediaType(response, "application/json")
            || HasTransformation(response))
            throw InvalidReceipt();
        await response.Content.LoadIntoBufferAsync(MaximumReceiptBytes, ct).ConfigureAwait(false);
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var status = await JsonSerializer.DeserializeAsync<MediaJobStatus>(input, ReceiptOptions, ct).ConfigureAwait(false);
        if (!MediaJobReceiptPolicy.Matches(status, status?.Id ?? string.Empty, "video")
            || status!.Status is not ("queued" or "running" or "cancelling" or "completed" or "failed" or "cancelled")
            || status.Asset is { } asset && (!string.IsNullOrEmpty(asset.Base64Data) || asset.FilePath is not null))
            throw InvalidReceipt();
        return status;
    }

    internal static bool IsCompletedInline(MediaJobStatus status) => status.Status == "completed"
        && status.MobileContentAvailability == MobileContentAvailability.Inline
        && status.Asset?.MediaType is "video/mp4" or "video/webm";

    internal static async Task<byte[]> ReadBinaryAsync(HttpResponseMessage response, MediaJobStatus metadata,
        CancellationToken ct)
    {
        if (!IsCompletedInline(metadata) || response.StatusCode != HttpStatusCode.OK
            || !SingleMediaType(response, metadata.Asset!.MediaType) || HasTransformation(response)
            || response.Headers.NonValidated.Contains("Transfer-Encoding")
            || response.Content.Headers.NonValidated.Contains("Transfer-Encoding")
            || !response.Content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths)
            || lengths.Count != 1
            || !long.TryParse(lengths.First(), NumberStyles.None, CultureInfo.InvariantCulture, out long length)
            || length is <= 0 or > MaximumInlineBytes)
            throw InvalidReceipt();

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] bytes = new byte[(int)length];
        await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await input.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0)
            throw InvalidReceipt();
        ct.ThrowIfCancellationRequested();
        return bytes;
    }

    private static bool SingleMediaType(HttpResponseMessage response, string expected) =>
        response.Content.Headers.NonValidated.TryGetValues("Content-Type", out var types) && types.Count == 1
        && response.Content.Headers.ContentType is { } type && type.MediaType == expected
        && (expected == "application/json" ? type.CharSet is null or "utf-8" : type.Parameters.Count == 0);

    private static bool HasTransformation(HttpResponseMessage response) =>
        response.Headers.NonValidated.Contains("Content-Range") || response.Content.Headers.NonValidated.Contains("Content-Range")
        || response.Headers.NonValidated.Contains("Content-Encoding") || response.Content.Headers.NonValidated.Contains("Content-Encoding");

    private static JsonSerializerOptions BuildOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(type =>
        {
            if (type.Type != typeof(MediaJobStatus)) return;
            foreach (var property in type.Properties)
                if (property.Name is "id" or "type" or "status") property.IsRequired = true;
        });
        return new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = resolver,
            PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            NumberHandling = JsonNumberHandling.Strict,
            AllowDuplicateProperties = false,
            MaxDepth = 20
        };
    }

    private static LocalAiException InvalidReceipt() => new("Core did not return the exact bounded image video receipt.");
}
