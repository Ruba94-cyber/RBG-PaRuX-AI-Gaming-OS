using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;

namespace PaRuX.Services;

internal static class ReviewedCutoutTransport
{
    internal const string SourceChanged = "The source image no longer matches the reviewed image.";
    private static readonly JsonSerializerOptions AssetOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<byte[]?> SendAsync(InpaintSourceSnapshot snapshot, WorkflowQueueIdentity core,
        Func<WorkflowQueueIdentity?> readIdentity, Func<bool> ownsSource, Func<CancellationToken, Task<byte[]>> readSource,
        HttpClient http, CancellationToken ct)
    {
        bool Current() => !ct.IsCancellationRequested && ownsSource() && readIdentity() == core;
        if (!Current()) return null;
        long pixels = (long)snapshot.Width * snapshot.Height;
        if (snapshot.Width <= 0 || snapshot.Height <= 0 || pixels > 36_000_000)
            throw new InvalidDataException("This input is outside the supported cutout size.");
        byte[] source = await readSource(ct);
        if (!Current()) return null;
        if (source.Length > CutoutRemoveRequest.MaximumEncodedBytes || !InpaintSourceSnapshot.Matches(snapshot, source))
            throw new InvalidDataException(SourceChanged);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(core.Endpoint, "/api/v1/cutout/remove"))
        {
            Content = JsonContent.Create(new CutoutRemoveRequest
            {
                ImageBase64 = Convert.ToBase64String(source),
                FileName = "reviewed-image"
            })
        };
        request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
        if (!Current()) return null;
        // A lost response might follow acceptance. Never replay it or switch Core.
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!Current()) return null;
        long maximumPng = pixels * 4 + snapshot.Height + 1024 * 1024; // RGBA, row filters and bounded container overhead
        long maximumJson = maximumPng * 2 + 64 * 1024; // base64 plus JSON framing/escaping
        if (!ReadReceipt(response, maximumJson, out long? declared)) return null;
        await using Stream input = await response.Content.ReadAsStreamAsync(ct);
        if (!Current()) return null;
        using var bounded = new BoundedReadStream(input, declared ?? maximumJson);
        MediaAsset? asset = await JsonSerializer.DeserializeAsync<MediaAsset>(bounded, AssetOptions, ct);
        if (!Current() || (declared.HasValue && bounded.BytesRead != declared)
            || await bounded.ReadAsync(new byte[1].AsMemory(), ct) != 0
            || asset is not { MediaType: "image/png", FilePath: null, Base64Data.Length: > 0 }
            || asset.Width != snapshot.Width || asset.Height != snapshot.Height
            || asset.Base64Data.Length > ((maximumPng + 2) / 3) * 4) return null;
        if (!Current()) return null;
        byte[]? png = await Task.Run(() =>
        {
            byte[] candidate = Convert.FromBase64String(asset.Base64Data);
            // Current Cutout emits 8-bit RGBA. Validate structure and size, not segmentation quality.
            return LocalPngEnvelope.Matches(candidate, snapshot.Width, snapshot.Height, maximumPng)
                && candidate[24] == 8 && candidate[25] == 6
                && LocalPngEnvelope.IsCompleteWithValidChecksums(candidate, maximumPng, ct) ? candidate : null;
        }, ct);
        return Current() ? png : null;
    }

    private static bool ReadReceipt(HttpResponseMessage response, long maximum, out long? declared)
    {
        declared = null;
        var headers = response.Content.Headers;
        var wire = response.Headers.NonValidated;
        if (response.StatusCode != HttpStatusCode.OK
            || headers.NonValidated.Contains("Content-Range") || wire.Contains("Content-Range")
            || headers.NonValidated.Contains("Content-Encoding") || wire.Contains("Content-Encoding")
            || !headers.NonValidated.TryGetValues("Content-Type", out var types) || types.Count != 1
            || !string.Equals(headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return false;
        bool transfer = wire.TryGetValues("Transfer-Encoding", out var values);
        if (transfer && (values.Count != 1 || !string.Equals(values.First(), "chunked", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (!headers.NonValidated.TryGetValues("Content-Length", out var lengths)) return true;
        if (transfer || lengths.Count != 1
            || !long.TryParse(lengths.First(), NumberStyles.None, CultureInfo.InvariantCulture, out long length)
            || length <= 0 || length > maximum) return false;
        declared = length;
        return true;
    }
}
