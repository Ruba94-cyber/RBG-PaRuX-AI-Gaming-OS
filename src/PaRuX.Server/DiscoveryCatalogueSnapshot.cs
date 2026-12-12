using System.Text;

namespace PaRuX.Server;

/// <summary>Reads one byte-bounded snapshot of a locally saved discovery catalogue.</summary>
internal static class DiscoveryCatalogueSnapshot
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf16Little = new UnicodeEncoding(false, false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf16Big = new UnicodeEncoding(true, false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf32Little = new UTF32Encoding(false, false, throwOnInvalidCharacters: true);
    private static readonly Encoding Utf32Big = new UTF32Encoding(true, false, throwOnInvalidCharacters: true);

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
        // UTF-32 LE shares the UTF-16 LE prefix; check the longer marks first.
        ReadOnlySpan<byte> bytes = snapshot;
        (Encoding encoding, int skip) = bytes switch
        {
            [0xFF, 0xFE, 0, 0, ..] => (Utf32Little, 4),
            [0, 0, 0xFE, 0xFF, ..] => (Utf32Big, 4),
            [0xEF, 0xBB, 0xBF, ..] => (Utf8, 3),
            [0xFF, 0xFE, ..] => (Utf16Little, 2),
            [0xFE, 0xFF, ..] => (Utf16Big, 2),
            _ => (Utf8, 0)
        };
        try
        {
            return encoding.GetString(bytes[skip..]);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("The discovery catalogue contains invalid text encoding.", ex);
        }
    }
}
