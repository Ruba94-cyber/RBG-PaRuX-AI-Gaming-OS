using System.Text;

namespace PaRuX.Server;

/// <summary>Reads one byte-bounded snapshot of a locally saved discovery catalogue.</summary>
internal static class DiscoveryCatalogueSnapshot
{
    internal static string ReadText(string path, int maximumBytes)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        long length = input.Length;
        if (length is <= 0 || length > maximumBytes)
            throw new InvalidDataException("The discovery catalogue is empty or exceeds its size limit.");
        byte[] snapshot = GC.AllocateUninitializedArray<byte>((int)length);
        input.ReadExactly(snapshot);
        if (input.ReadByte() != -1)
            throw new InvalidDataException("The discovery catalogue changed size during the read.");
        // Preserve the legacy BOM handling within the bounded byte snapshot.
        using var buffer = new MemoryStream(snapshot, writable: false);
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
