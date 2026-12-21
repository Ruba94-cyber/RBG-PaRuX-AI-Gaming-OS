using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class CreateVideoResultSaver
{
    internal static async Task<string?> SaveAsync(CreateVideoJobReview review, Func<bool> ownsVisit, CancellationToken ct)
    {
        bool Current() => !ct.IsCancellationRequested && ownsVisit()
            && PaRuXServerController.TryReadReviewedCoreIdentity() == review.Core;
        if (!Current() || review.TryClaimResultSave() is not { } attempt) return null;
        using var saveAttempt = attempt;
        bool OwnsAttempt() => attempt.IsCurrent && ownsVisit();

        var peer = new PaRuX.Server.ExpectedPeerIdentity(review.Core.ProcessId, review.Core.ProcessStartUtcTicks, review.Core.ImagePath);
        using var http = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == review.Core.Endpoint.Port ? new[] { peer } : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false)) { Timeout = Timeout.InfiniteTimeSpan };
        string? published = null;
        bool saved = await CreateVideoResultBody.ReadAsync(review, http, PaRuXServerController.TryReadReviewedCoreIdentity, OwnsAttempt,
            async (response, length, stillCurrent, token) =>
            {
                if (!stillCurrent() || !attempt.TryEnterDestination()) return false;
                string folder = AppPaths.GeneratedVideosDir;
                StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
                StorageQuotaService.EnsureCapacity(length);
                string name = Guid.NewGuid().ToString("N");
                string staging = Path.Combine(folder, name + ".create-video.partial");
                string final = Path.Combine(folder, name + ".mp4");
                if (!stillCurrent()) return false;
                using var output = DocumentFileIntake.OpenWindowsStage(staging, needRead: true);
                bool committed = false;
                try
                {
                    DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, staging);
                    await using (Stream input = await response.Content.ReadAsStreamAsync(token))
                    {
                        if (!stillCurrent() || !await CreateVideoResultBody.CopyAsync(input, output, length,
                            () => !token.IsCancellationRequested && OwnsAttempt(), token)) return false;
                    }

                    // The byte stream stayed on the attested socket. Re-observe the
                    // Core at the transfer boundary, not by inspecting its process on every chunk.
                    if (!stillCurrent()) return false;
                    await Task.Run(() => output.Flush(flushToDisk: true), token);
                    if (!stillCurrent()) return false;
                    StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
                    if (!stillCurrent() || !DocumentFileIntake.RenameWindowsStage(output.SafeFileHandle, final)) return false;
                    DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, final);
                    if (!stillCurrent()) return false;
                    published = final;
                    committed = true;
                    return true;
                }
                finally
                {
                    if (!committed) DocumentFileIntake.DiscardWindowsStage(output.SafeFileHandle);
                }
            }, ct);
        // No artifact/project registration, history attachment, external publication or sync.
        return saved ? published : null;
    }
}
