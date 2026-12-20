using System.Buffers;
using System.Text.Json;

namespace PaRuX.Server;

/// <summary>Versioned metadata for a future protected Corporate store. This codec has no
/// credential or session-secret fields, does not own storage, and must not be used as evidence
/// of permission, durable publication, or recovery. A reader must supply its trusted local
/// installation identity independently of the payload.</summary>
internal static class CorporateHumanRegistryMetadataCodec
{
    internal const int MaximumBytes = 96 * 1024;
    private const int Version = 1;

    internal static byte[] Encode(CorporateHumanAccountRegistry registry)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("schemaVersion", Version);
            json.WriteString("installationId", registry.InstallationId);
            json.WriteNumber("revision", registry.Revision);
            json.WriteStartArray("accounts");
            foreach (var account in registry.Accounts.Values.OrderBy(row => row.Id, StringComparer.Ordinal))
            {
                json.WriteStartObject();
                json.WriteString("id", account.Id);
                json.WriteString("displayName", account.DisplayName);
                json.WriteString("role", account.Role == CorporateHumanRole.Viewer ? "viewer" : "operator");
                json.WriteBoolean("enabled", account.Enabled);
                json.WriteNumber("sessionGeneration", account.SessionGeneration);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        if (buffer.WrittenCount > MaximumBytes)
            throw new InvalidOperationException("Corporate account metadata exceeds its size limit.");
        return buffer.WrittenSpan.ToArray();
    }

    internal static CorporateHumanAccountRegistry? TryDecode(ReadOnlyMemory<byte> utf8, string? expectedInstallationId)
    {
        if (utf8.Length is 0 or > MaximumBytes || expectedInstallationId is null) return null;
        try
        {
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 4 });
            JsonElement root = document.RootElement;
            if (!HasExactProperties(root, "schemaVersion", "installationId", "revision", "accounts")
                || !TryReadInt64(root.GetProperty("schemaVersion"), out long version) || version != Version
                || !TryReadString(root.GetProperty("installationId"), out string? installationId)
                || !string.Equals(expectedInstallationId, installationId, StringComparison.Ordinal)
                || !TryReadInt64(root.GetProperty("revision"), out long revision))
                return null;
            JsonElement rows = root.GetProperty("accounts");
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > CorporateHumanAccountRegistry.MaximumAccounts)
                return null;

            var accounts = new List<CorporateHumanAccount?>(rows.GetArrayLength());
            foreach (JsonElement row in rows.EnumerateArray())
            {
                if (!HasExactProperties(row, "id", "displayName", "role", "enabled", "sessionGeneration")
                    || !TryReadString(row.GetProperty("id"), out string? id)
                    || !TryReadString(row.GetProperty("displayName"), out string? displayName)
                    || !TryReadString(row.GetProperty("role"), out string? role)
                    || row.GetProperty("enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    || !TryReadInt64(row.GetProperty("sessionGeneration"), out long generation))
                    return null;
                CorporateHumanRole? admittedRole = role switch
                {
                    "viewer" => CorporateHumanRole.Viewer,
                    "operator" => CorporateHumanRole.Operator,
                    _ => null
                };
                if (admittedRole is null) return null;
                accounts.Add(new(id!, displayName!, admittedRole.Value, row.GetProperty("enabled").GetBoolean(), generation));
            }
            return CorporateHumanAccountRegistry.TryCreate(installationId, revision, accounts);
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; } // Includes ill-formed escaped Unicode.
    }

    private static bool HasExactProperties(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var remaining = new HashSet<string>(names, StringComparer.Ordinal);
        return element.EnumerateObject().All(property => remaining.Remove(property.Name)) && remaining.Count == 0;
    }

    private static bool TryReadInt64(JsonElement element, out long value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value);
    }

    private static bool TryReadString(JsonElement element, out string? value)
    {
        value = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        return value is not null;
    }
}
