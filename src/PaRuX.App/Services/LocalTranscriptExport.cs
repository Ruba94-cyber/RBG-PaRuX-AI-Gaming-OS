using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>Saves an explicitly reviewed transcript as plain UTF-8 in an already admitted local folder.</summary>
internal static class LocalTranscriptExport
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static async Task<string?> SaveCopyAsync(string directory, string text, Func<bool> remainsCurrent)
    {
        if (!remainsCurrent() || string.IsNullOrWhiteSpace(text)) return null;
        if (text.Length > MaxBytes || Utf8.GetByteCount(text) > MaxBytes)
            throw new InvalidDataException("Transcript exceeds the 4 MiB export limit.");
        byte[] bytes = Utf8.GetBytes(text);

        string name = "parux-transcript-" + Guid.NewGuid().ToString("N");
        string target = Path.Combine(directory, name + ".txt");
        string staging = Path.Combine(directory, name + ".partial");
        bool created = false;
        try
        {
            if (!remainsCurrent()) return null;
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await output.WriteAsync(bytes);
                await output.FlushAsync();
            }
            if (!remainsCurrent()) return null;
            File.Move(staging, target, overwrite: false);
            created = false;
            return target;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(staging); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
