using System.Buffers;
using System.Text;
using System.Text.Json;

namespace PaRuX.Server.ContextGraph;

/// <summary>Strict, bounded transport for the isolated AST parser. Only inert workspace text crosses the pipe.</summary>
internal static class PythonSyntaxProtocol
{
    internal const int MaximumFrameBytes = 1024 * 1024;
    internal const int MaximumSourceBytes = 240000;
    private const int MaximumRows = 4096;
    private const int MaximumFieldLength = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal sealed record Declaration(string Kind, string Name, string Scope, int Line, int EndLine,
        string? Alias = null, string? Module = null, int Level = 0);
    internal sealed record Reply(string Status, IReadOnlyList<Declaration>? Declarations);

    internal static string? DecodeSource(byte[] bytes)
    {
        if (bytes.Length > MaximumSourceBytes + 3) return null;
        ReadOnlySpan<byte> content = bytes;
        if (content.StartsWith("\uFEFF"u8)) content = content[3..];
        if (content.Length > MaximumSourceBytes) return null;
        try
        {
            string source = Utf8.GetString(content);
            // The graph maps lines by LF. CRLF has the same line count; CR-only does not.
            for (int i = 0; i < source.Length; i++)
                if (source[i] == '\r' && (i + 1 == source.Length || source[i + 1] != '\n')) return null;
            return source;
        }
        catch (DecoderFallbackException) { return null; }
    }

    internal static byte[]? BuildRequest(int id, string source)
    {
        if (id <= 0 || Utf8.GetByteCount(source) > MaximumSourceBytes) return null;
        var frame = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(frame))
        {
            json.WriteStartObject();
            json.WriteNumber("protocol", 1);
            json.WriteNumber("id", id);
            json.WriteString("source", source);
            json.WriteEndObject();
            json.Flush();
        }
        if (frame.WrittenCount >= MaximumFrameBytes) return null;
        frame.Write("\n"u8);
        return frame.WrittenSpan.ToArray();
    }

    internal static Reply ReadReply(int id, string source, ReadOnlyMemory<byte> frame, int expectedMinor)
    {
        if (frame.Length == 0 || frame.Length >= MaximumFrameBytes) throw InvalidReply();
        try
        {
            using JsonDocument document = JsonDocument.Parse(frame, new JsonDocumentOptions { MaxDepth = 8 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var replyId) ||
                replyId.ValueKind != JsonValueKind.Number || !replyId.TryGetInt32(out int observedId) ||
                observedId != id || !root.TryGetProperty("status", out var statusElement) ||
                statusElement.ValueKind != JsonValueKind.String) throw InvalidReply();
            string? status = statusElement.GetString();
            if (status is "syntax_error" or "limit")
            {
                RequireFields(root, "id", "status");
                return new Reply(status, null);
            }
            if (status != "ok") throw InvalidReply();
            RequireFields(root, "id", "status", "pythonMinor", "rows");
            if (!ReadNumber(root, "pythonMinor", out int minor) || minor != expectedMinor ||
                root.GetProperty("rows") is not { ValueKind: JsonValueKind.Array } rows ||
                rows.GetArrayLength() > MaximumRows) throw InvalidReply();
            int lines = 1;
            foreach (char c in source)
                if (c == '\n') lines++;
            var declarations = new List<Declaration>(rows.GetArrayLength());
            foreach (JsonElement row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) throw InvalidReply();
                string kind = ReadString(row, "kind", allowEmpty: false);
                if (kind is "class" or "function" or "async-function")
                    RequireFields(row, "kind", "name", "scope", "line", "endLine");
                else if (kind == "import")
                    RequireFields(row, "kind", "name", "scope", "line", "endLine", "alias", "module", "level");
                else throw InvalidReply();
                string name = ReadString(row, "name", allowEmpty: false);
                string scope = ReadString(row, "scope", allowEmpty: true);
                if (!ReadNumber(row, "line", out int line) || !ReadNumber(row, "endLine", out int end) ||
                    line < 1 || end < line || end > lines) throw InvalidReply();
                if (kind == "import")
                {
                    if (!ReadNumber(row, "level", out int level) || level < 0 || level > MaximumSourceBytes)
                        throw InvalidReply();
                    declarations.Add(new Declaration(kind, name, scope, line, end,
                        ReadOptionalString(row, "alias"), ReadOptionalString(row, "module"), level));
                }
                else declarations.Add(new Declaration(kind, name, scope, line, end));
            }
            return new Reply(status, declarations);
        }
        catch (JsonException exception) { throw new InvalidDataException("Invalid Python AST worker reply.", exception); }
    }

    private static bool ReadNumber(JsonElement item, string field, out int result)
    {
        result = 0;
        return item.GetProperty(field) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out result);
    }

    private static string ReadString(JsonElement item, string field, bool allowEmpty)
    {
        if (!item.TryGetProperty(field, out JsonElement value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } text || text.Length > MaximumFieldLength || (!allowEmpty && text.Length == 0) ||
            text.Any(char.IsControl)) throw InvalidReply();
        return text;
    }

    private static string? ReadOptionalString(JsonElement item, string field)
        => item.GetProperty(field).ValueKind == JsonValueKind.Null ? null : ReadString(item, field, allowEmpty: false);

    private static void RequireFields(JsonElement item, params string[] exact)
    {
        var required = new HashSet<string>(exact, StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
            if (!required.Remove(property.Name)) throw InvalidReply();
        if (required.Count != 0) throw InvalidReply();
    }

    internal static InvalidDataException InvalidReply() => new("Invalid Python AST worker reply.");
}
