using System.Text;

namespace PaRuX.Server;

/// <summary>Writes exact local clip filenames for FFmpeg's concat demuxer.</summary>
internal static class VideoConcatFile
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static Task WriteAsync(string manifestPath, IEnumerable<string> clipPaths, CancellationToken ct) =>
        File.WriteAllLinesAsync(manifestPath, clipPaths.Select(FileEntry).ToArray(), Utf8, ct);

    private static string FileEntry(string path)
    {
        if (string.IsNullOrEmpty(path) || path.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidDataException("A video clip filename cannot be represented in the concat manifest.");

        // av_get_token: close the quoted segment, escape the literal apostrophe,
        // then reopen the segment. Backslashes inside the quotes remain literal.
        return "file '" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }
}
