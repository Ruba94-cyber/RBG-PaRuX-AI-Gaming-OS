using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Admits one private PNG emitted by prior-clip extraction.</summary>
internal static class VideoContinuityFrame
{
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
