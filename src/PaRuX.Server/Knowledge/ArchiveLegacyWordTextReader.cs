using System.Buffers.Binary;
using System.Text;

namespace PaRuX.Server.Knowledge;

/// <summary>Indexes only the main story of an unencrypted Word 97 document in a bounded CFB.
/// WordDocument and the selected table are the only streams opened; fields and subdocuments are omitted.</summary>
internal static class ArchiveLegacyWordTextReader
{
    private const int FibEnd = 0x384;
    private const int MaxTableBytes = 2 * 1024 * 1024, MaxPieces = 16_384, MaxPropertyRecords = 4096;
    private const int MaxTextCharacters = 1024 * 1024;
    // MS-DOC FcCompressed special mappings; other values are the same Unicode code point as the byte.
    private const string CompressedSymbols = "\u0080\u0081\u201a\u0192\u201e\u2026\u2020\u2021\u02c6\u2030\u0160\u2039\u0152\u008d\u008e\u008f"
        + "\u0090\u2018\u2019\u201c\u201d\u2022\u2013\u2014\u02dc\u2122\u0161\u203a\u0153\u009d\u009e\u0178";

    internal static (bool WithinLimits, bool Unsupported) Read(byte[] data, ExtractionSink sink)
    {
        sink.Ct.ThrowIfCancellationRequested();
        var cfb = new CompoundFile(data, boundedArchive: true);
        CompoundFile.Entry documentPart = Stream(cfb, "WordDocument");
        byte[] doc = cfb.ReadStream(documentPart);
        if (doc.Length < FibEnd || U16(doc, 0) != 0xa5ec) throw new InvalidDataException("Invalid Word document stream.");
        ushort flags = U16(doc, 0x0a);
        if ((flags & 0x8102) != 0 || U16(doc, 2) != 0x00c1 || U16(doc, 0x20) != 14 ||
            U16(doc, 0x3e) != 22 || U16(doc, 0x98) != 0x005d || U16(doc, 0x382) != 0)
            return (true, true); // encrypted/obfuscated, glossary, or an unsupported FIB version/layout

        uint meaningfulBytes = U32(doc, 0x40), mainCharacters = U32(doc, 0x4c);
        if (meaningfulBytes < FibEnd || meaningfulBytes > doc.Length || mainCharacters > int.MaxValue)
            throw new InvalidDataException("Invalid Word main-story length.");
        if (mainCharacters == 0) return (true, false);

        CompoundFile.Entry tablePart = Stream(cfb, (flags & 0x0200) != 0 ? "1Table" : "0Table");
        if (tablePart.Size > MaxTableBytes) return (false, false);
        byte[] table = cfb.ReadStream(tablePart);
        uint clxOffset = U32(doc, 0x01a2), clxLength = U32(doc, 0x01a6);
        if (clxLength < 5 || (long)clxOffset + clxLength > table.Length)
            throw new InvalidDataException("Invalid Word piece table range.");

        int pos = (int)clxOffset, end = pos + (int)clxLength, properties = 0;
        while (pos < end && table[pos] == 1)
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (++properties > MaxPropertyRecords) return (false, false);
            if (end - pos < 3) throw new InvalidDataException("Incomplete Word property record.");
            int size = U16(table, pos + 1);
            if (size > end - pos - 3) throw new InvalidDataException("Invalid Word property record size.");
            pos += 3 + size; // no formatting or property program is interpreted
        }
        if (end - pos < 5 || table[pos] != 2) throw new InvalidDataException("No Word piece table.");
        uint plcLength = U32(table, pos + 1);
        pos += 5;
        if (plcLength < 16 || plcLength != end - pos || (plcLength - 4) % 12 != 0)
            throw new InvalidDataException("Invalid Word piece table shape.");
        int pieces = (int)((plcLength - 4) / 12);
        if (pieces > MaxPieces) return (false, false);
        long secondaryCharacters = 0;
        foreach (int offset in new[] { 0x50, 0x54, 0x5c, 0x60, 0x64, 0x68 })
            secondaryCharacters += U32(doc, offset);
        long totalCharacters = mainCharacters + secondaryCharacters + (secondaryCharacters > 0 ? 1 : 0);
        if (totalCharacters > int.MaxValue || U32(table, pos) != 0 || U32(table, pos + pieces * 4) != totalCharacters)
            throw new InvalidDataException("Word stories do not match the piece table.");

        int maxCharacters = (int)Math.Min(Math.Max(0, sink.Limits.MaxCharacters), MaxTextCharacters);
        var text = new StringBuilder(Math.Min(maxCharacters, 4096));
        for (int i = 0; i < pieces; i++)
        {
            sink.Ct.ThrowIfCancellationRequested();
            uint first = U32(table, pos + i * 4), next = U32(table, pos + (i + 1) * 4);
            if (next <= first) throw new InvalidDataException("Invalid Word character positions.");
            if (first >= mainCharacters) continue; // never decode a secondary story
            uint fc = U32(table, pos + (pieces + 1) * 4 + i * 8 + 2);
            bool compressed = (fc & 0x40000000) != 0;
            uint physical = fc & 0x3fffffff;
            if (compressed && (physical & 1) != 0) throw new InvalidDataException("Invalid compressed Word text offset.");
            if (compressed) physical /= 2;
            uint chars = Math.Min(next, mainCharacters) - first;
            if (physical < FibEnd || (long)physical + chars * (compressed ? 1L : 2L) > meaningfulBytes)
                throw new InvalidDataException("Word text piece outside its data stream.");
            int take = (int)Math.Min(chars, (uint)(maxCharacters - text.Length));
            if (take == 0) continue;
            if (compressed)
            {
                for (int k = 0; k < take; k++)
                {
                    if ((k & 4095) == 0) sink.Ct.ThrowIfCancellationRequested();
                    byte b = doc[(int)physical + k];
                    text.Append(b is >= 0x80 and < 0xa0 ? CompressedSymbols[b - 0x80] : (char)b);
                }
            }
            else text.Append(Encoding.Unicode.GetString(doc, (int)physical, take * 2));
        }
        string clean = RemoveFieldsAndControls(text.ToString(), sink.Ct);
        if (clean.Length > 0) sink.Block(clean, heading: "main story");
        return (mainCharacters <= maxCharacters, false);
    }

    private static CompoundFile.Entry Stream(CompoundFile cfb, string name)
    {
        var streams = cfb.Children(cfb.Root).Where(e => e.Type == 2 && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return streams.Length == 1 ? streams[0] : throw new InvalidDataException("Missing or duplicate Word document stream.");
    }

    private static string RemoveFieldsAndControls(string raw, CancellationToken ct)
    {
        var clean = new StringBuilder(raw.Length);
        int fieldsOpen = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            char c = raw[i];
            if (c == '\u0013') { fieldsOpen++; continue; }
            if (c == '\u0015') { if (fieldsOpen > 0) fieldsOpen--; continue; }
            if (fieldsOpen > 0) continue;
            if (c is '\r' or '\v' or '\f') clean.Append('\n');
            else if (c == '\a') clean.Append('\t');
            else if (c is '\n' or '\t' || !char.IsControl(c)) clean.Append(c);
        }
        return clean.ToString().Trim();
    }

    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
}
