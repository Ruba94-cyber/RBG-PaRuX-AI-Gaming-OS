using System.Text;

namespace PaRuX.Server;

/// <summary>Publishes complete, PaRuX-owned worker scripts without rewriting unchanged source.</summary>
internal static class OwnedMediaWorkerScript
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly object Gate = new();

    internal static void Ensure(string path, string script, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] source = Utf8.GetBytes(script);
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            if (info.LinkTarget != null
                || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new InvalidDataException("The managed worker script cannot be a linked file.");
            if (info.Exists)
            {
                using var previous = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (previous.Length == source.Length)
                {
                    var existing = new byte[source.Length];
                    if (previous.ReadAtLeast(existing, existing.Length, throwOnEndOfStream: false) == source.Length
                        && previous.ReadByte() == -1 && existing.AsSpan().SequenceEqual(source)) return;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)
                ?? throw new InvalidDataException("The managed worker script needs a private runtime directory."));
            string stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool ownsStage = false;
            try
            {
                using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsStage = true;
                    output.Write(source);
                }
                ct.ThrowIfCancellationRequested();
                File.Move(stage, path, overwrite: true);
            }
            finally
            {
                if (ownsStage)
                    try { File.Delete(stage); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
