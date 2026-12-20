using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class ReviewedCutoutClient
{
    internal static async Task<string?> RemoveAndSaveAsync(InpaintSourceSnapshot snapshot, WorkflowQueueIdentity core,
        Func<bool> ownsSource, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        ct = budget.Token;
        bool Current() => !ct.IsCancellationRequested && ownsSource()
            && PaRuXServerController.TryReadReviewedCoreIdentity() == core;
        if (!Current()) return null;
        var peer = new PaRuX.Server.ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
        using var http = new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
            endpoint => endpoint.Port == core.Endpoint.Port ? new[] { peer } : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false)) { Timeout = Timeout.InfiniteTimeSpan };
        byte[]? png = await ReviewedCutoutTransport.SendAsync(snapshot, core, PaRuXServerController.TryReadReviewedCoreIdentity,
            ownsSource, async token =>
            {
                await using var opened = StoryNarrationWav.OpenOrdinaryWindowsStageRead(snapshot.Path);
                return await CutoutSourceFile.ReadOpenedAsync(opened, token);
            }, http, ct);
        if (png is null || !Current()) return null;

        string folder = AppPaths.GeneratedImagesDir;
        StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
        StorageQuotaService.EnsureCapacity(png.LongLength);
        string name = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(folder, name + ".cutout.partial");
        string target = Path.Combine(folder, name + ".png");
        if (!Current()) return null;
        using var output = DocumentFileIntake.OpenWindowsStage(staging);
        bool committed = false;
        try
        {
            DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, staging);
            await output.WriteAsync(png, ct);
            await Task.Run(() => output.Flush(flushToDisk: true), ct);
            if (!Current()) return null;
            StoryNarrationWav.RequireOrdinaryWindowsStagePath(folder, directory: true);
            if (!Current() || !DocumentFileIntake.RenameWindowsStage(output.SafeFileHandle, target)) return null;
            DocumentFileIntake.VerifyWindowsHandle(output.SafeFileHandle, target);
            if (!Current()) return null;
            committed = true;
            return target;
        }
        finally
        {
            if (!committed) DocumentFileIntake.DiscardWindowsStage(output.SafeFileHandle);
        }
    }
}
