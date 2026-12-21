using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Server;

namespace PaRuX.Services;

internal static class MediaIdleReleaseClient
{
    internal static Task<MediaIdleStatusReceipt?> ReadAsync(CancellationToken ct) =>
        MediaIdleObservationRead.ReadAsync(PaRuXServerController.TryReadReviewedCoreIdentity, CreateAttestedClient, ct);

    private static HttpClient CreateAttestedClient(WorkflowQueueIdentity core)
    {
        var peer = new ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
        // A fresh handler prevents a previously authenticated pooled socket from
        // being reused after the running Core changes. Never start, probe or fall back.
        return new HttpClient(AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == core.Endpoint.Port && PaRuXServerController.TryReadReviewedCoreIdentity() == core
                ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false))
        { Timeout = Timeout.InfiniteTimeSpan };
    }
}
