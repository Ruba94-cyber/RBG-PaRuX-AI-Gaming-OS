using System.Text;

namespace PaRuX.Server.Knowledge;

/// <summary>Reads only root Unicode subject and plain-body properties from an archive MSG.
/// Attachments, HTML/RTF, embedded messages, and all other streams stay unopened.</summary>
internal static class ArchiveMsgTextReader
{
    private const int SubjectBytes = 16 * 1024, BodyBytes = 4 * 1024 * 1024;
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);

    internal static (bool HasBody, bool WithinLimits) Read(byte[] data, ExtractionSink sink)
    {
        var file = new CompoundFile(data, boundedArchive: true);
        CompoundFile.Entry? subject = null, body = null;
        bool hasProperties = false;
        foreach (var child in file.Children(file.Root))
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (child.Type != 2) continue;
            if (child.Name.Equals("__properties_version1.0", StringComparison.OrdinalIgnoreCase))
                hasProperties = true;
            else if (child.Name.Equals("__substg1.0_0037001F", StringComparison.OrdinalIgnoreCase))
            {
                if (subject != null) throw new InvalidDataException("Duplicate archive MSG subject.");
                subject = child;
            }
            else if (child.Name.Equals("__substg1.0_1000001F", StringComparison.OrdinalIgnoreCase))
            {
                if (body != null) throw new InvalidDataException("Duplicate archive MSG body.");
                body = child;
            }
        }

        if (!hasProperties) throw new InvalidDataException("No root message properties.");
        bool withinLimits = (subject?.Size ?? 0) <= SubjectBytes && (body?.Size ?? 0) <= BodyBytes;
        string? title = ReadText(subject, SubjectBytes);
        string? plain = ReadText(body, BodyBytes);
        if (!string.IsNullOrWhiteSpace(title)) sink.Block(title, heading: "subject");
        if (!string.IsNullOrWhiteSpace(plain)) sink.Block(plain, heading: "body");
        return (!string.IsNullOrWhiteSpace(plain), withinLimits);

        string? ReadText(CompoundFile.Entry? entry, int cap)
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (entry == null || entry.Size > cap) return null;
            if (entry.Size < 0 || entry.Size % 2 != 0) throw new InvalidDataException("Invalid archive MSG text size.");
            return Utf16.GetString(file.ReadStream(entry)).TrimEnd('\0').Replace("\r\n", "\n").Replace('\r', '\n');
        }
    }
}
