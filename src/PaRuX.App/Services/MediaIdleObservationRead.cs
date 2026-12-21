using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

internal sealed record MediaIdleStatusReceipt(WorkflowQueueIdentity Core, MediaIdleReleaseObservation Observation)
{
    internal MediaIdleReleaseObservation? ForCurrent(Func<WorkflowQueueIdentity?> readIdentity) =>
        readIdentity() == Core ? Observation : null;
}

/// <summary>One passive read, never a retry against another Core or an idle operation.</summary>
internal static class MediaIdleObservationRead
{
    private const int PayloadLimit = 8 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 4
    };

    internal static async Task<MediaIdleStatusReceipt?> ReadAsync(Func<WorkflowQueueIdentity?> readIdentity,
        Func<WorkflowQueueIdentity, HttpClient> createClient, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (readIdentity() is not { } core) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        using var client = createClient(core);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(core.Endpoint, "/api/v1/media/idle-release"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
        if (readIdentity() != core) return null;
        budget.Token.ThrowIfCancellationRequested();

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
        var content = response.Content;
        if (response.StatusCode != HttpStatusCode.OK || readIdentity() != core || response.Headers.CacheControl?.NoStore != true
            || response.Headers.NonValidated.Contains("Content-Range") || response.Headers.NonValidated.Contains("Content-Length")
            || content.Headers.NonValidated.Contains("Content-Range") || content.Headers.NonValidated.Contains("Content-Encoding")
            || !string.Equals(content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return null;

        long? expectedBytes = null;
        if (content.Headers.NonValidated.TryGetValues("Content-Length", out var lengths))
        {
            if (lengths.Count != 1
                || !long.TryParse(lengths.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long declared)
                || declared is <= 0 or > PayloadLimit) return null;
            expectedBytes = declared;
        }

        using Stream stream = await content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
        byte[] bytes = new byte[PayloadLimit + 1];
        int actual = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, budget.Token).ConfigureAwait(false);
        budget.Token.ThrowIfCancellationRequested();
        if (actual is <= 0 or > PayloadLimit || (expectedBytes is long length && actual != length)) return null;
        var observation = JsonSerializer.Deserialize<MediaIdleReleaseObservation>(bytes.AsSpan(0, actual), JsonOptions);
        budget.Token.ThrowIfCancellationRequested();
        return observation is { ObservationScope: var scope } && scope != Guid.Empty && readIdentity() == core
            ? new(core, observation) : null;
    }
}
