using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class MediaIdleReleaseClient
{
    private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(2));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        MaxDepth = 4
    };

    internal static async Task<MediaIdleReleaseObservation?> ReadAsync(CancellationToken ct)
    {
        // This read does not run or restart Core, arm an idle timer, or change settings.
        ServerBootstrap core = PaRuXServerController.Current.GetCurrentBootstrap();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        using var request = new HttpRequestMessage(HttpMethod.Get, core.Endpoint.TrimEnd('/') + "/api/v1/media/idle-release");
        request.Headers.Add("X-PaRuX-Token", core.Token);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
        const int payloadLimit = 8 * 1024;
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > payloadLimit)
            return null;
        await response.Content.LoadIntoBufferAsync(payloadLimit, budget.Token).ConfigureAwait(false);
        var observation = await response.Content.ReadFromJsonAsync<MediaIdleReleaseObservation>(JsonOptions, budget.Token).ConfigureAwait(false);
        budget.Token.ThrowIfCancellationRequested();
        ServerBootstrap current = PaRuXServerController.Current.GetCurrentBootstrap();
        return current.ProcessId == core.ProcessId && current.StartedUtc == core.StartedUtc
            && current.Endpoint == core.Endpoint && current.Token == core.Token ? observation : null;
    }
}
