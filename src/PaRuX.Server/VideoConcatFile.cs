using System.Text;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Writes exact local clip filenames for FFmpeg's concat demuxer.</summary>
internal static class VideoConcatFile
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static Task WriteAsync(string manifestPath, IEnumerable<string> clipPaths, CancellationToken ct) =>
        File.WriteAllLinesAsync(manifestPath, clipPaths.Select(FileEntry).ToArray(), Utf8, ct);

    /// <summary>After the assembler exits, publish only a finished file with complete
    /// MP4 framing and the exact planned count of samples mapped inside the file.
    /// This does not decode video or certify presentation timestamps.</summary>
    internal static async Task PublishCompletedMp4Async(string stagedPath, string destination, int requestedFrames, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((File.GetAttributes(stagedPath)
            & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
            throw InvalidOutput();
        await using (var stream = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.Asynchronous | FileOptions.RandomAccess))
        {
            await CompleteMp4Envelope.RequireCompleteAsync(stream, ct, expectedJoinedSamples: requestedFrames).ConfigureAwait(false);
        }

        // Staging is private to this operation. This check is not atomic
        // with cancellation or native filesystem replacement at File.Move.
        ct.ThrowIfCancellationRequested();
        File.Move(stagedPath, destination);
    }

    internal static Task RequireCompleteMp4EnvelopeAsync(Stream stream, CancellationToken ct,
        int? expectedJoinedSamples = null) =>
        CompleteMp4Envelope.RequireCompleteAsync(stream, ct, expectedJoinedSamples: expectedJoinedSamples);

    internal static bool RequiresAssembly(IReadOnlyList<int> clipFrames, int requestedFrames) =>
        clipFrames.Count != 1 || clipFrames[0] != requestedFrames;

    private static InvalidDataException InvalidOutput() =>
        new("The assembled video does not have a complete MP4 container. No final video was published.");

    private static string FileEntry(string path)
    {
        if (string.IsNullOrEmpty(path) || path.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidDataException("A video clip filename cannot be represented in the concat manifest.");

        // av_get_token: close the quoted segment, escape the literal apostrophe,
        // then reopen the segment. Backslashes inside the quotes remain literal.
        return "file '" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }
}
