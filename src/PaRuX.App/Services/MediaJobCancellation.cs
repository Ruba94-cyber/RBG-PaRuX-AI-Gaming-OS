using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

internal static class MediaJobCancellation
{
    internal static async Task RequestCancellationAsync(HttpClient client, string root, string token,
        string jobId, bool boundedCreateVideo)
    {
        // The generation token is already cancelled. Give this one best-effort POST
        // an independent deadline so an unresponsive Core cannot hold the Create
        // operation open and hide the separate, unconfirmed job review.
        using var deadline = boundedCreateVideo ? new CancellationTokenSource(TimeSpan.FromSeconds(2)) : null;
        try
        {
            using var cancel = new HttpRequestMessage(HttpMethod.Post, root + "/api/v1/jobs/" + jobId + "/cancel");
            cancel.Headers.Add("X-PaRuX-Token", token);
            using HttpResponseMessage ignored = await client.SendAsync(cancel,
                boundedCreateVideo ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                deadline?.Token ?? CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }
}
