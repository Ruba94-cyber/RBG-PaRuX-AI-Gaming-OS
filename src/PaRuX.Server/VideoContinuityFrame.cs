using System.Globalization;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Admits one private PNG emitted by prior-clip extraction.</summary>
internal static class VideoContinuityFrame
{
    private const int MaximumPlannedFrames = 97; // Largest shipped image-conditioned clip (LTX).
    private const string MaximumDecodedPixels = "16777216"; // Covers the 3840 × 3840 admitted request ceiling.

    internal static async Task<byte[]> ExtractAsync(string videoPath, string privateWorkspace, int expectedFrames,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> runMediaCommand, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expectedFrames is < 1 or > MaximumPlannedFrames)
            throw InvalidFrameCount();

        string directory = Path.Combine(privateWorkspace, "frames-" + Guid.NewGuid().ToString("N"));
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            Directory.CreateDirectory(directory);
            string first = Path.Combine(directory, "frame-1.png");
            string extra = Path.Combine(directory, "frame-2.png");
            string pattern = directory.Replace("%", "%%", StringComparison.Ordinal)
                + Path.DirectorySeparatorChar + "frame-%d.png";
            string select = "select=gte(n\\," + (expectedFrames - 1).ToString(CultureInfo.InvariantCulture) + ")";
            // Start writing at the planned final decoded frame. A second PNG means
            // that frame was not the actual end; no first PNG means the clip was short.
            // Unlike reverse, select does not buffer all preceding decoded frames.
            await runMediaCommand(
                ["-hide_banner", "-loglevel", "error", "-nostdin", "-xerror", "-n",
                 "-protocol_whitelist", "file", "-f", "mp4", "-enable_drefs", "0",
                 "-threads", "1", "-max_pixels", MaximumDecodedPixels, "-i", videoPath,
                 "-map", "0:V:0", "-filter_threads", "1", "-vf", select,
                 "-fps_mode", "passthrough", "-frames:v", "2", "-threads:v", "1",
                 "-c:v", "png", "-start_number", "1", pattern], first, budget.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            budget.Token.ThrowIfCancellationRequested();
            if (!File.Exists(first) || File.Exists(extra) || Directory.Exists(extra))
                throw InvalidFrameCount();
            byte[] frame = await ReadAsync(first, budget.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return frame;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            throw new InvalidDataException("Reviewing the preceding clip timed out. No next clip was submitted.");
        }
        finally
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static InvalidDataException InvalidFrameCount() =>
        new("The prior clip's decoded frame count did not match the reviewed video plan. No next clip was submitted.");

    internal static async Task<byte[]> ReadAsync(string framePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if ((File.GetAttributes(framePath)
                & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
                throw Invalid();

            byte[] content = await VideoStartImageUpload.ReadPickedFileAsync(framePath, ct).ConfigureAwait(false);
            // The graph request sets input dimensions, not a verified decoder output size.
            // A family can round to native latent dimensions; retain the supplied PNG as-is.
            if (!LocalPngEnvelope.IsComplete(content, VideoStartImageUpload.MaximumBytes))
                throw Invalid();
            ct.ThrowIfCancellationRequested();
            return content;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            throw Invalid();
        }
    }

    private static InvalidDataException Invalid() =>
        new("The previous clip did not yield a complete PNG continuation frame within the 25 MiB budget. No next clip was submitted.");
}
