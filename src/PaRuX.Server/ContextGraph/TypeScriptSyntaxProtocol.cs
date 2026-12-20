using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PaRuX.Server.ContextGraph;

/// <summary>Bounded declaration transport. Input is source text, never a project path or command.</summary>
internal static class TypeScriptSyntaxProtocol
{
    internal const int Version = 2;
    internal const string ProviderIdentity = "typescript-6.0.3";
    internal const int MaximumSourceCharacters = 256 * 1024;
    internal const int MaximumFrameBytes = 2 * 1024 * 1024;
    private const int MaximumDeclarations = 1024;

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        "function", "class", "interface", "method", "property", "getter", "setter", "type", "enum", "namespace", "variable"
    };

    internal sealed record Declaration(string Name, string Signature, int LineNumber, int Column);
    internal sealed record Reply(string Status, IReadOnlyList<Declaration> Declarations);

    internal static bool SupportsExtension(string extension) => extension is ".ts" or ".tsx" or ".mts" or ".cts";

    internal static byte[] BuildRequest(int id, string extension, string source)
    {
        if (id <= 0 || !SupportsExtension(extension) || source.Length > MaximumSourceCharacters || !IsWellFormed(source))
            throw new InvalidDataException("Invalid TypeScript syntax request.");
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { schema = Version, id, extension, source });
        if (payload.Length > MaximumFrameBytes) throw new InvalidDataException("TypeScript request exceeded its frame limit.");
        Array.Resize(ref payload, payload.Length + 1);
        payload[^1] = (byte)'\n';
        return payload;
    }

    /// <summary>Takes one already-framed response, correlated to the outstanding source and request ID.
    /// No malformed or mismatched response can populate the index.</summary>
    internal static Reply ReadReply(int expectedId, string source, ReadOnlyMemory<byte> frame)
    {
        if (expectedId <= 0 || source.Length > MaximumSourceCharacters || !IsWellFormed(source)
            || frame.Length is < 1 or > MaximumFrameBytes) throw InvalidReply();
        try
        {
            using JsonDocument document = JsonDocument.Parse(frame);
            Dictionary<string, JsonElement> root = UniqueFields(document.RootElement, 5);
            if (Number(root, "schema") != Version || Number(root, "id") != expectedId) throw InvalidReply();
            string status = Text(root, "status", 32);
            if (status != "ok")
            {
                if (root.Count != 3 || status is not ("invalid_syntax" or "declaration_limit" or
                    "parser_limit_or_failure" or "invalid_request" or "source_too_large")) throw InvalidReply();
                return new Reply(status, Array.Empty<Declaration>());
            }

            if (root.Count != 5 || !root.TryGetValue("declarations", out JsonElement rows)
                || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaximumDeclarations) throw InvalidReply();
            string expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
            if (!string.Equals(Text(root, "sourceSha256", 64), expectedHash, StringComparison.Ordinal)) throw InvalidReply();
            List<int> lengths = LineLengths(source);
            var results = new List<Declaration>(rows.GetArrayLength());
            var unique = new HashSet<Declaration>();
            foreach (JsonElement row in rows.EnumerateArray())
            {
                Dictionary<string, JsonElement> values = UniqueFields(row);
                if (values.Count != 4) throw InvalidReply();
                string name = Text(values, "name", 240);
                string signature = Text(values, "signature", 260);
                int separator = signature.IndexOf(' ');
                if (separator <= 0 || !Kinds.Contains(signature[..separator]) ||
                    !signature.AsSpan(separator + 1).SequenceEqual(name) ||
                    name.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) ||
                        character is '\\' or '/' or ':' or '"' or '\'')) throw InvalidReply();
                int line = Number(values, "lineNumber"), column = Number(values, "column");
                if (line < 1 || line > lengths.Count || column < 1 || column > lengths[line - 1]) throw InvalidReply();
                var declaration = new Declaration(name, signature, line, column);
                if (!unique.Add(declaration)) throw InvalidReply();
                results.Add(declaration);
            }

            return new Reply(status, results.AsReadOnly());
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw InvalidReply();
        }
    }

    private static Dictionary<string, JsonElement> UniqueFields(JsonElement element, int maximum = 4)
    {
        if (element.ValueKind != JsonValueKind.Object) throw InvalidReply();
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (result.Count == maximum || !result.TryAdd(property.Name, property.Value)) throw InvalidReply();
        }
        return result;
    }

    private static int Number(Dictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int parsed) ? parsed : throw InvalidReply();

    private static string Text(Dictionary<string, JsonElement> fields, string name, int maximum) =>
        fields.TryGetValue(name, out JsonElement value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } text && text.Length <= maximum && IsWellFormed(text)
            ? text : throw InvalidReply();

    private static List<int> LineLengths(string source)
    {
        var lengths = new List<int>();
        int start = 0;
        for (int i = 0; i < source.Length; i++)
        {
            if (source[i] is not ('\r' or '\n' or '\u2028' or '\u2029')) continue;
            lengths.Add(i - start);
            if (source[i] == '\r' && i + 1 < source.Length && source[i + 1] == '\n') i++;
            start = i + 1;
        }
        lengths.Add(source.Length - start);
        return lengths;
    }

    private static bool IsWellFormed(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsLowSurrogate(value[i])) return false;
            if (char.IsHighSurrogate(value[i]) && (++i == value.Length || !char.IsLowSurrogate(value[i])))
                return false;
        }
        return true;
    }

    private static InvalidDataException InvalidReply() => new("Invalid TypeScript syntax worker reply.");
}
