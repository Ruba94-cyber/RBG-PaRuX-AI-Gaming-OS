using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;

namespace PaRuX.Services;

internal static partial class TextStoryboardDiscussionClient
{
    internal static async Task<StoryboardDiscussionResponse?> AskAsync(WorkflowQueueIdentity core,
        StoryboardDiscussionRequest input, CancellationToken ct)
    {
        bool CoreCurrent() => PaRuXServerController.TryReadReviewedCoreIdentity() == core;
        ct.ThrowIfCancellationRequested();
        if (!CoreCurrent()) return null;
        var peer = new ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
        using var http = new HttpClient(AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == core.Endpoint.Port && CoreCurrent()
                ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false))
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaximumResponseBytes };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(core.Endpoint, "/api/v1/text/storyboard-discussion")) { Content = JsonContent.Create(input, options: Wire) };
        request.Headers.Add("X-PaRuX-Token", core.OwnerToken);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!CoreCurrent()) return null;
        var reply = await ReadExactReplyAsync(response, input, ct).ConfigureAwait(false);
        return CoreCurrent() ? reply : null;
    }

}
