using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class ModelDiscoveryRefreshReceipt
{
    internal const int MaximumResponseBytes = 16 * 1024;
    private static readonly JsonSerializerOptions WireOptions = new(JsonSerializerDefaults.Web);

    internal static async Task<ModelDiscoveryRefreshResult> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.TooManyRequests
            or HttpStatusCode.ServiceUnavailable))
            throw new InvalidDataException("Core did not confirm the public discovery request.");

        await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, ct).ConfigureAwait(false);
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length > MaximumResponseBytes)
            throw new InvalidDataException("Core returned an oversized public discovery outcome.");
        ModelDiscoveryRefreshResult? result = JsonSerializer.Deserialize<ModelDiscoveryRefreshResult>(bytes, WireOptions);
        bool matched = response.StatusCode switch
        {
            HttpStatusCode.TooManyRequests => result is { Outcome: "cooldown", ObservedUtc: null },
            HttpStatusCode.ServiceUnavailable => result is { Outcome: "failed", ObservedUtc: null },
            HttpStatusCode.OK => result is { Outcome: "refreshed" }
                or { Outcome: "offline" or "cancelled_internet_off" or "skipped", ObservedUtc: null },
            _ => false
        };
        return matched ? result! : throw new InvalidDataException("Core returned an inconsistent public discovery outcome.");
    }
}
